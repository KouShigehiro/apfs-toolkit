using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Core.IO;

/// <summary>
/// Windows 原始设备访问（\\.\PhysicalDriveN 或 \\.\HarddiskN\PartitionM）。
///
/// 关键工程约束：
/// 1) 物理设备只能按扇区对齐读写，未对齐访问会被驱动直接拒绝（ERROR_INVALID_PARAMETER）；
///    因此这里统一做「对齐放大 + 回拷」，把对齐问题收敛在 IO 层。
/// 2) 设备句柄不支持 GetFileSize，长度必须通过 IOCTL_DISK_GET_LENGTH_INFO 获取。
/// 3) 写入需要管理员权限；未提权时 CreateFile 会返回 ERROR_ACCESS_DENIED。
/// </summary>
public sealed class RawDevice : IBlockDevice
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagNoBufferingNotUsed = 0;

    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlStorageEjectMedia = 0x002D4808;
    private const uint IoctlStorageMediaRemoval = 0x002D4804;

    private readonly SafeFileHandle _handle;
    private readonly object _gate = new();
    private bool _disposed;

    public RawDevice(string devicePath, bool writable)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            throw new ArgumentException("设备路径不能为空", nameof(devicePath));
        }

        DevicePath = devicePath;
        DisplayName = devicePath;

        uint access = GenericRead | (writable ? GenericWrite : 0);
        _handle = CreateFileW(
            devicePath,
            access,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagNoBufferingNotUsed,
            IntPtr.Zero);

        if (_handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            string hint = error == 5
                ? "（需要以管理员身份运行本程序）"
                : string.Empty;
            throw new BlockDeviceException(
                $"打开设备 {devicePath} 失败：{new Win32Exception(error).Message}{hint}",
                new Win32Exception(error));
        }

        Length = QueryLength();
        SectorSize = QuerySectorSize();
        IsReadOnly = !writable;
        IsRemovable = QueryRemovable();
    }

    public long Length { get; }

    public int SectorSize { get; }

    public string DisplayName { get; private set; }

    public string DevicePath { get; }

    public bool IsReadOnly { get; }

    public bool IsRemovable { get; }

    /// <summary>设置显示名（由扫描器填入例如「磁盘 0 分区 2」）。</summary>
    internal void SetDisplayName(string name)
    {
        DisplayName = name;
    }

    public void Read(long offset, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0)
        {
            return;
        }

        ValidateRange(offset, buffer.Length);

        int sector = SectorSize;
        long alignedStart = offset - (offset % sector);
        long alignedEnd = AlignUp(offset + buffer.Length, sector);
        int alignedLength = checked((int)(alignedEnd - alignedStart));

        byte[] rented = ArrayPool<byte>.Shared.Rent(alignedLength);
        try
        {
            ReadAligned(alignedStart, rented, alignedLength);
            new ReadOnlySpan<byte>(rented, (int)(offset - alignedStart), buffer.Length).CopyTo(buffer);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public void Write(long offset, ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsReadOnly)
        {
            throw new UnauthorizedAccessException($"设备 {DevicePath} 以只读方式打开");
        }

        if (buffer.Length == 0)
        {
            return;
        }

        ValidateRange(offset, buffer.Length);

        int sector = SectorSize;
        long alignedStart = offset - (offset % sector);
        long alignedEnd = AlignUp(offset + buffer.Length, sector);
        int alignedLength = checked((int)(alignedEnd - alignedStart));

        if (alignedStart == offset && alignedLength == buffer.Length)
        {
            WriteAligned(offset, buffer.ToArray(), buffer.Length);
            return;
        }

        // 非对齐写：先读-改-写，保证不破坏同一扇区内的相邻数据。
        byte[] rented = ArrayPool<byte>.Shared.Rent(alignedLength);
        try
        {
            ReadAligned(alignedStart, rented, alignedLength);
            buffer.CopyTo(new Span<byte>(rented, (int)(offset - alignedStart), buffer.Length));
            WriteAligned(alignedStart, rented, alignedLength);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public void Flush()
    {
        if (_disposed || IsReadOnly)
        {
            return;
        }

        lock (_gate)
        {
            if (!FlushFileBuffers(_handle))
            {
                throw new BlockDeviceException(
                    $"刷新设备缓存失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }
        }
    }

    public void Eject()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 解除媒体锁定后再弹出，否则部分 U 盘会返回 ERROR_NOT_READY。
        byte[] removal = new byte[1];
        DeviceIoControlSafe(_handle, IoctlStorageMediaRemoval, removal, removal.Length, null, 0);

        if (!DeviceIoControlSafe(_handle, IoctlStorageEjectMedia, null, 0, null, 0))
        {
            throw new BlockDeviceException(
                $"弹出设备失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }
    }

    private void ValidateRange(long offset, int length)
    {
        if (offset < 0 || offset + length > Length)
        {
            throw new BlockDeviceException(
                $"访问越界：请求 [{offset}, {offset + length})，设备长度 {Length}");
        }
    }

    private static long AlignUp(long value, int alignment)
    {
        long rem = value % alignment;
        return rem == 0 ? value : value + (alignment - rem);
    }

    private void ReadAligned(long offset, byte[] buffer, int length)
    {
        lock (_gate)
        {
            if (!SetFilePointerEx(_handle, offset, IntPtr.Zero, 0))
            {
                throw new BlockDeviceException(
                    $"定位设备偏移 {offset} 失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }

            int total = 0;
            while (total < length)
            {
                int chunk = length - total;

                if (total == 0)
                {
                    // 首次读取直接落在调用方缓冲区，避免额外拷贝。
                    if (!ReadFile(_handle, buffer, (uint)chunk, out uint read, IntPtr.Zero))
                    {
                        throw new BlockDeviceException(
                            $"读取设备失败（偏移 {offset}）：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                    }

                    if (read == 0)
                    {
                        throw new BlockDeviceException(
                            $"设备返回 0 字节（偏移 {offset}），介质可能已拔出");
                    }

                    total += (int)read;
                    continue;
                }

                // 短读发生在介质末尾或驱动分片返回时，用临时缓冲区补齐剩余部分。
                byte[] temp = ArrayPool<byte>.Shared.Rent(chunk);
                try
                {
                    if (!ReadFile(_handle, temp, (uint)chunk, out uint read, IntPtr.Zero))
                    {
                        throw new BlockDeviceException(
                            $"读取设备失败（偏移 {offset + total}）：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                    }

                    if (read == 0)
                    {
                        throw new BlockDeviceException(
                            $"设备读取不完整（偏移 {offset + total}），介质可能已拔出");
                    }

                    Buffer.BlockCopy(temp, 0, buffer, total, (int)read);
                    total += (int)read;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(temp);
                }
            }
        }
    }

    private void WriteAligned(long offset, byte[] buffer, int length)
    {
        lock (_gate)
        {
            if (!SetFilePointerEx(_handle, offset, IntPtr.Zero, 0))
            {
                throw new BlockDeviceException(
                    $"定位设备偏移 {offset} 失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }

            if (!WriteFile(_handle, buffer, (uint)length, out uint written, IntPtr.Zero) || written != length)
            {
                throw new BlockDeviceException(
                    $"写入设备失败（偏移 {offset}，已写 {written}/{length}）：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }
        }
    }

    private long QueryLength()
    {
        byte[] outBuffer = new byte[8];
        if (!DeviceIoControlSafe(_handle, IoctlDiskGetLengthInfo, null, 0, outBuffer, outBuffer.Length))
        {
            throw new BlockDeviceException(
                $"获取设备长度失败：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }

        return BitConverter.ToInt64(outBuffer, 0);
    }

    private int QuerySectorSize()
    {
        byte[] outBuffer = new byte[256];
        if (!DeviceIoControlSafe(_handle, IoctlDiskGetDriveGeometryEx, null, 0, outBuffer, outBuffer.Length))
        {
            // 部分虚拟磁盘不支持该 IOCTL，退回 512 字节扇区，属于安全降级。
            return 512;
        }

        uint bytesPerSector = BitConverter.ToUInt32(outBuffer, 20);
        return bytesPerSector is >= 512 and <= 65536 ? (int)bytesPerSector : 512;
    }

    private bool QueryRemovable()
    {
        byte[] query = new byte[12];
        BitConverter.GetBytes(0u).CopyTo(query, 0);   // PropertyId = StorageDeviceProperty
        BitConverter.GetBytes(1u).CopyTo(query, 4);   // QueryType = PropertyStandardQuery

        byte[] outBuffer = new byte[1024];
        if (!DeviceIoControlSafe(_handle, IoctlStorageQueryProperty, query, query.Length, outBuffer, outBuffer.Length))
        {
            return false;
        }

        // STORAGE_DEVICE_DESCRIPTOR.RemovableMedia 位于偏移 10
        return outBuffer[10] != 0;
    }

    private static bool DeviceIoControlSafe(
        SafeFileHandle handle,
        uint controlCode,
        byte[]? inBuffer,
        int inLength,
        byte[]? outBuffer,
        int outLength)
    {
        return DeviceIoControl(
            handle,
            controlCode,
            inBuffer,
            (uint)inLength,
            outBuffer,
            (uint)outLength,
            out uint _,
            IntPtr.Zero);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _handle.Dispose();
    }

    // ------------------------------------------------------------------
    // P/Invoke
    // ------------------------------------------------------------------
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        SafeFileHandle hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(
        SafeFileHandle hFile,
        long liDistanceToMove,
        IntPtr lpNewFilePointer,
        uint dwMoveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        uint nInBufferSize,
        byte[]? lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);
}
