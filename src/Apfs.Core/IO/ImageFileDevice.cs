namespace Apfs.Core.IO;

/// <summary>
/// 以镜像文件（.img / .dmg / .raw）作为块设备。用于无 macOS 环境下的开发自测，
/// 以及对离线镜像进行只读分析。写操作走同一套事务/日志机制，因此镜像可在
/// macOS 上直接挂载验证。
/// </summary>
public sealed class ImageFileDevice : IBlockDevice
{
    private readonly FileStream _stream;
    private readonly object _gate = new();
    private bool _disposed;

    public ImageFileDevice(string path, bool writable = false, int sectorSize = 512)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("镜像路径不能为空", nameof(path));
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException("镜像文件不存在", path);
        }

        DevicePath = System.IO.Path.GetFullPath(path);
        DisplayName = $"镜像：{System.IO.Path.GetFileName(path)}";
        SectorSize = sectorSize > 0 ? sectorSize : 512;
        IsReadOnly = !writable;
        IsRemovable = false;

        _stream = new FileStream(
            DevicePath,
            FileMode.Open,
            writable ? FileAccess.ReadWrite : FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.RandomAccess);
    }

    public long Length => _stream.Length;

    public int SectorSize { get; }

    public string DisplayName { get; }

    public string DevicePath { get; }

    public bool IsReadOnly { get; }

    public bool IsRemovable { get; }

    public void Read(long offset, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0 || buffer.Length == 0)
        {
            return;
        }

        if (offset + buffer.Length > Length)
        {
            throw new BlockDeviceException(
                $"读取越界：请求 [{offset}, {offset + buffer.Length})，镜像长度 {Length}");
        }

        lock (_gate)
        {
            _stream.Position = offset;
            int total = 0;
            while (total < buffer.Length)
            {
                int read = _stream.Read(buffer.Slice(total));
                if (read <= 0)
                {
                    throw new BlockDeviceException($"镜像读取中断于偏移 {offset + total}");
                }

                total += read;
            }
        }
    }

    public void Write(long offset, ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsReadOnly)
        {
            throw new UnauthorizedAccessException("镜像以只读方式打开");
        }

        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (offset + buffer.Length > Length)
        {
            throw new BlockDeviceException(
                $"写入越界：请求 [{offset}, {offset + buffer.Length})，镜像长度 {Length}");
        }

        lock (_gate)
        {
            _stream.Position = offset;
            _stream.Write(buffer);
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
            _stream.Flush(flushToDisk: true);
        }
    }

    public void Eject()
    {
        // 镜像文件无需弹出，仅关闭句柄由 Dispose 完成。
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
    }
}
