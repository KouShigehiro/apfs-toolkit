using System.Buffers.Binary;
using Apfs.Core.IO;

namespace Apfs.Core.IO;

/// <summary>扫描到的 APFS 候选设备（物理磁盘分区或整盘）。</summary>
public sealed class ApfsDeviceInfo
{
    public required string DevicePath { get; init; }
    public required string DisplayName { get; init; }
    public int DiskNumber { get; init; }
    public int PartitionNumber { get; init; }
    public long Offset { get; init; }
    public long Length { get; init; }
    public bool IsRemovable { get; init; }
    public bool IsApfs { get; init; }
    public bool ProbeSucceeded { get; init; }
    public string? ProbeError { get; init; }
    public string? FileSystemHint { get; init; }

    public override string ToString() => DisplayName;
}

/// <summary>
/// Windows 设备扫描器：定位所有可能承载 APFS 的块设备。
///
/// 设计取舍：Windows 内核不认识 APFS 分区类型，因此不会给这类分区分配盘符，
/// 也无法通过 Win32_Volume 枚举到。要访问它只能按 <c>\\.\HarddiskN\PartitionM</c>
/// 打开裸分区。所以这里直接解析 GPT 分区表，用 Apple APFS 分区类型 GUID 定位，
/// 再读取首块校验 NXSB 魔数，避免把 GPT 类型标错的分区当成 APFS。
/// </summary>
public static class ApfsDeviceScanner
{
    private static readonly byte[] ApfsPartitionTypeGuid =
    {
        0xEF, 0x57, 0x34, 0x7C, 0x00, 0x00, 0xAA, 0x11,
        0xAA, 0x11, 0x00, 0x30, 0x65, 0x43, 0xEC, 0xAC,
    };

    private static readonly byte[] HfsPartitionTypeGuid =
    {
        0x00, 0x53, 0x46, 0x48, 0x00, 0x00, 0xAA, 0x11,
        0xAA, 0x11, 0x00, 0x30, 0x65, 0x43, 0xEC, 0xAC,
    };

    /// <summary>枚举 0..31 号物理磁盘，返回其中的 APFS 分区与可识别分区。</summary>
    public static IReadOnlyList<ApfsDeviceInfo> ScanPhysicalDisks(int maxDisks = 32)
    {
        List<ApfsDeviceInfo> result = new();

        for (int disk = 0; disk < maxDisks; disk++)
        {
            result.AddRange(ScanSingleDisk(disk));
        }

        return result;
    }

    /// <summary>
    /// 扫描单个物理磁盘。磁盘号不存在或无权访问时返回空列表（不抛异常），
    /// 便于上层针对指定磁盘做定向探测（如 UAC 提权后的单盘验证）。
    /// </summary>
    public static IReadOnlyList<ApfsDeviceInfo> ScanSingleDisk(int diskNumber)
    {
        List<ApfsDeviceInfo> result = new();
        string diskPath = $@"\\.\PhysicalDrive{diskNumber}";
        RawDevice? raw = null;
        try
        {
            raw = new RawDevice(diskPath, writable: false);
        }
        catch (BlockDeviceException)
        {
            // 磁盘号不存在或无权访问。
            return result;
        }

        try
        {
            long deviceLength = raw.Length;
            bool removable = raw.IsRemovable;
            int sector = raw.SectorSize;

            // 先看整盘头部是否为 APFS 容器（少见，但镜像写入 U 盘时会出现）。
            if (ProbeMagic(raw))
            {
                result.Add(new ApfsDeviceInfo
                {
                    DevicePath = diskPath,
                    DisplayName = $"磁盘 {diskNumber}（整盘 APFS 容器）",
                    DiskNumber = diskNumber,
                    PartitionNumber = 0,
                    Offset = 0,
                    Length = deviceLength,
                    IsRemovable = removable,
                    IsApfs = true,
                    ProbeSucceeded = true,
                    FileSystemHint = "APFS",
                });
            }

            foreach (var part in ReadGptPartitions(raw, diskNumber, sector))
            {
                result.Add(part);
            }
        }
        catch (Exception ex) when (ex is BlockDeviceException or IOException or UnauthorizedAccessException)
        {
            result.Add(new ApfsDeviceInfo
            {
                DevicePath = diskPath,
                DisplayName = $"磁盘 {diskNumber}（分区表读取失败）",
                DiskNumber = diskNumber,
                PartitionNumber = -1,
                Length = 0,
                IsRemovable = false,
                IsApfs = false,
                ProbeSucceeded = false,
                ProbeError = ex.Message,
            });
        }
        finally
        {
            raw.Dispose();
        }

        return result;
    }

    private static IEnumerable<ApfsDeviceInfo> ReadGptPartitions(RawDevice disk, int diskNumber, int sectorSize)
    {
        // GPT 头固定在第 1 个逻辑扇区，签名 "EFI PART"。
        byte[] header = new byte[512];
        try
        {
            disk.Read(sectorSize, header);
        }
        catch (BlockDeviceException)
        {
            yield break;
        }

        if (header[0] != (byte)'E' || header[1] != (byte)'F' || header[2] != (byte)'I' || header[3] != (byte)' ')
        {
            // 非 GPT（MBR 或裸盘），APFS 仅使用 GPT，直接返回。
            yield break;
        }

        ulong entryLba = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(0x48, 8));
        uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x50, 4));
        uint entrySize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x54, 4));

        if (entryCount is 0 or > 1024 || entrySize is < 128 or > 1024)
        {
            yield break;
        }

        long entriesBytes = (long)entryCount * entrySize;
        if (entriesBytes > 4 * 1024 * 1024)
        {
            entriesBytes = 4 * 1024 * 1024;
        }

        byte[] entries = new byte[entriesBytes];
        try
        {
            disk.Read((long)entryLba * sectorSize, entries);
        }
        catch (BlockDeviceException)
        {
            yield break;
        }

        for (uint i = 0; i < entryCount; i++)
        {
            int offset = checked((int)(i * entrySize));
            if (offset + 128 > entries.Length)
            {
                break;
            }

            ReadOnlySpan<byte> entry = entries.AsSpan(offset, 128);
            if (entry[..16].IndexOfAnyExcept((byte)0) < 0)
            {
                // 类型 GUID 全 0 表示未使用条目。
                continue;
            }

            bool isApfs = entry[..16].SequenceEqual(ApfsPartitionTypeGuid);
            bool isHfs = entry[..16].SequenceEqual(HfsPartitionTypeGuid);
            ulong firstLba = BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(32, 8));
            ulong lastLba = BinaryPrimitives.ReadUInt64LittleEndian(entry.Slice(40, 8));

            if (lastLba < firstLba)
            {
                continue;
            }

            long offsetBytes = (long)firstLba * sectorSize;
            long lengthBytes = (long)(lastLba - firstLba + 1) * sectorSize;
            int partNumber = (int)i + 1;

            // 说明：\\.\HarddiskN\PartitionM 自 Windows 10 1703 起不再对用户态开放，
            // 这里保留该路径仅作为标识用途；实际访问必须用整盘句柄 + 分区偏移
            // （见 SubrangeDevice），由调用方组装。
            string path = $@"\\.\PhysicalDrive{diskNumber}";

            bool probed = false;
            string? probeError = null;
            if (isApfs)
            {
                try
                {
                    probed = ProbeMagic(disk, offsetBytes);
                    if (!probed)
                    {
                        probeError = "分区头部未找到 NXSB 魔数，可能为已损坏或不完整的 APFS 容器";
                    }
                }
                catch (Exception ex)
                {
                    probeError = ex.Message;
                }
            }

            yield return new ApfsDeviceInfo
            {
                DevicePath = path,
                DisplayName = $"磁盘 {diskNumber} 分区 {partNumber}（{(isApfs ? "APFS" : isHfs ? "HFS+" : "未知")}，{FormatSize(lengthBytes)}）",
                DiskNumber = diskNumber,
                PartitionNumber = partNumber,
                Offset = offsetBytes,
                Length = lengthBytes,
                IsRemovable = disk.IsRemovable,
                IsApfs = isApfs,
                ProbeSucceeded = probed,
                ProbeError = probeError,
                FileSystemHint = isApfs ? "APFS" : isHfs ? "HFS+" : null,
            };
        }
    }

    /// <summary>探测块设备首个 4K 是否为合法 NXSB 容器超级块。</summary>
    public static bool ProbeMagic(IBlockDevice device)
    {
        return ProbeMagic(device, 0);
    }

    /// <summary>探测设备指定偏移处的首个 4K 是否为合法 NXSB 容器超级块。</summary>
    public static bool ProbeMagic(IBlockDevice device, long offset)
    {
        try
        {
            byte[] buffer = new byte[ApfsConstants.DefaultBlockSize];
            device.Read(offset, buffer);
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(32, 4));
            return magic == ApfsConstants.NxMagic;
        }
        catch
        {
            return false;
        }
    }

    public static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }
}
