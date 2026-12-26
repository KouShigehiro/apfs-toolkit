using System.Buffers.Binary;
using System.Text.Json;
using Apfs.Core.IO;

namespace Apfs.Core.Safety;

/// <summary>日志文件清单（用于崩溃后发现未完成事务）。</summary>
public sealed class JournalManifest
{
    public string ContainerUuid { get; set; } = string.Empty;
    public string DevicePath { get; set; } = string.Empty;
    public uint BlockSize { get; set; }
    public ulong Xid { get; set; }
    public string StartedUtc { get; set; } = string.Empty;
    public string Status { get; set; } = "open";
    public long RecordCount { get; set; }
    public string? Description { get; set; }

    /// <summary>
    /// 容器在底层设备上的起始偏移（分区视图场景）。
    /// 日志记录的块号是容器内相对块号，回滚写回整盘时必须加上该偏移；
    /// 旧清单无此字段时反序列化为 0，保持向后兼容。
    /// </summary>
    public long BaseOffset { get; set; }

    public bool IsPending => string.Equals(Status, "open", StringComparison.OrdinalIgnoreCase);
}

/// <summary>一个可回滚的事务日志文件。</summary>
public sealed class JournalInfo
{
    public required string JournalPath { get; init; }
    public required string ManifestPath { get; init; }
    public required JournalManifest Manifest { get; init; }
}

/// <summary>
/// 块级撤销日志（Undo Journal）。
///
/// 为什么不用「整盘镜像备份」：一个 1TB 的 APFS 容器做全量镜像既慢又占空间，
/// 而实际一次文件覆盖写只会碰几十到几千个块。撤销日志只记录**即将被覆盖的原始块**，
/// 写入量等于修改量，回滚代价与修改量成正比，这是数据库 WAL 的标准做法。
///
/// 崩溃一致性：
/// - 每条记录自带 Fletcher64 校验，截断/半写的尾部记录会被识别并丢弃；
/// - 清单 status=open 表示事务未提交，下次启动即可自动/手动回滚；
/// - 所有记录 fsync 后才允许真正写盘，保证「先备份、后修改」的因果顺序。
/// </summary>
public sealed class UndoJournal : IDisposable
{
    private const uint RecordMagic = 0x314A5541; // "AUJ1"
    private const int RecordHeaderSize = 24;

    private readonly FileStream _stream;
    private readonly HashSet<ulong> _journaledBlocks = new();
    private readonly object _gate = new();
    private bool _disposed;

    private UndoJournal(string journalPath, string manifestPath, JournalManifest manifest, FileStream stream)
    {
        JournalPath = journalPath;
        ManifestPath = manifestPath;
        Manifest = manifest;
        _stream = stream;
    }

    public string JournalPath { get; }

    public string ManifestPath { get; }

    public JournalManifest Manifest { get; }

    public int RecordCount
    {
        get
        {
            lock (_gate)
            {
                return _journaledBlocks.Count;
            }
        }
    }

    /// <summary>创建一个新事务日志。</summary>
    public static UndoJournal Create(
        string backupDirectory,
        Guid containerUuid,
        uint blockSize,
        ulong xid,
        string devicePath,
        string description,
        long baseOffset = 0)
    {
        Directory.CreateDirectory(backupDirectory);

        string suffix = Guid.NewGuid().ToString("N")[..8];
        string baseName = $"undo_{containerUuid:N}_{DateTime.Now:yyyyMMdd_HHmmss}_{suffix}";
        string journalPath = Path.Combine(backupDirectory, baseName + ".jrnl");
        string manifestPath = Path.Combine(backupDirectory, baseName + ".json");

        JournalManifest manifest = new()
        {
            ContainerUuid = containerUuid.ToString(),
            DevicePath = devicePath,
            BlockSize = blockSize,
            Xid = xid,
            StartedUtc = DateTime.UtcNow.ToString("O"),
            Status = "open",
            RecordCount = 0,
            Description = description,
            BaseOffset = baseOffset,
        };

        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

        FileStream stream = new(journalPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        return new UndoJournal(journalPath, manifestPath, manifest, stream);
    }

    /// <summary>
    /// 备份一个块。同一块在一次事务内只备份一次（因为原始内容不变）。
    /// 记录先写入并 fsync，返回后调用方才被允许覆盖该块。
    /// </summary>
    public void BackupBlock(ulong paddr, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_journaledBlocks.Add(paddr))
            {
                return;
            }

            byte[] header = new byte[RecordHeaderSize];
            BinaryPrimitives.WriteUInt32LittleEndian(header, RecordMagic);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(4), paddr);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)data.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(16), Fletcher64.Compute(data));

            _stream.Write(header);
            _stream.Write(data);
            _stream.Flush(flushToDisk: true);
        }
    }

    /// <summary>把日志缓冲刷到磁盘（回滚前必须调用，确保读取方能看见全部记录）。</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _stream.Flush(flushToDisk: true);
        }
    }

    /// <summary>标记事务已成功提交，日志转为可归档状态。</summary>
    public void MarkCommitted()
    {
        lock (_gate)
        {
            Manifest.Status = "committed";
            Manifest.RecordCount = _journaledBlocks.Count;
        }

        SaveManifest();
    }

    /// <summary>标记事务已回滚。</summary>
    public void MarkRolledBack()
    {
        lock (_gate)
        {
            Manifest.Status = "rolledback";
            Manifest.RecordCount = _journaledBlocks.Count;
        }

        SaveManifest();
    }

    /// <summary>放弃日志但保留文件（审计用途）。</summary>
    public void MarkAborted()
    {
        lock (_gate)
        {
            Manifest.Status = "aborted";
            Manifest.RecordCount = _journaledBlocks.Count;
        }

        SaveManifest();
    }

    private void SaveManifest()
    {
        try
        {
            File.WriteAllText(ManifestPath, JsonSerializer.Serialize(Manifest, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException)
        {
            // 清单写失败不影响日志本身的可用性。
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stream.Flush(flushToDisk: true);
            _stream.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // 恢复
    // ------------------------------------------------------------------

    /// <summary>扫描备份目录，返回所有未完成事务。</summary>
    public static IReadOnlyList<JournalInfo> FindPending(string backupDirectory)
    {
        List<JournalInfo> result = new();

        if (!Directory.Exists(backupDirectory))
        {
            return result;
        }

        foreach (string manifestPath in Directory.EnumerateFiles(backupDirectory, "undo_*.json"))
        {
            try
            {
                JournalManifest? manifest = JsonSerializer.Deserialize<JournalManifest>(File.ReadAllText(manifestPath));
                if (manifest is null || !manifest.IsPending)
                {
                    continue;
                }

                string journalPath = Path.ChangeExtension(manifestPath, ".jrnl");
                if (!File.Exists(journalPath))
                {
                    continue;
                }

                result.Add(new JournalInfo
                {
                    JournalPath = journalPath,
                    ManifestPath = manifestPath,
                    Manifest = manifest,
                });
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // 损坏的清单直接忽略，不影响其它事务的恢复。
            }
        }

        return result;
    }

    /// <summary>
    /// 按倒序回放日志，把原始块写回设备。
    /// </summary>
    /// <param name="info">待回滚事务。</param>
    /// <param name="device">目标设备（必须以可写方式打开）。</param>
    /// <param name="progress">已完成块数回调。</param>
    /// <param name="token">取消令牌。</param>
    /// <returns>成功回滚的块数。</returns>
    public static int Restore(JournalInfo info, IBlockDevice device, Action<int>? progress, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(device);

        List<(long Offset, ulong Paddr, int Length, ulong Checksum)> records = new();

        using (FileStream reader = new(info.JournalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            byte[] header = new byte[RecordHeaderSize];
            long position = 0;

            while (position + RecordHeaderSize <= reader.Length)
            {
                reader.Position = position;
                if (reader.Read(header, 0, RecordHeaderSize) != RecordHeaderSize)
                {
                    break;
                }

                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
                if (magic != RecordMagic)
                {
                    break;
                }

                ulong paddr = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(4));
                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
                ulong checksum = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16));

                if (length <= 0 || position + RecordHeaderSize + length > reader.Length)
                {
                    // 尾部记录被截断（掉电导致），丢弃。
                    break;
                }

                records.Add((position + RecordHeaderSize, paddr, length, checksum));
                position += RecordHeaderSize + length;
            }

            // 倒序回放：后写的块先恢复，保证同一块多次修改时回到最初状态。
            for (int i = records.Count - 1; i >= 0; i--)
            {
                token.ThrowIfCancellationRequested();
                var record = records[i];

                reader.Position = record.Offset;
                byte[] data = new byte[record.Length];
                if (reader.Read(data, 0, record.Length) != record.Length)
                {
                    throw new InvalidDataException($"日志记录被截断：块 {record.Paddr}");
                }

                if (Fletcher64.Compute(data) != record.Checksum)
                {
                    // 校验和不匹配说明日志自身损坏，此时继续回放会造成二次破坏。
                    throw new InvalidDataException($"日志记录校验失败：块 {record.Paddr}，已停止回滚");
                }

                // 块号是容器内相对块号，必须加回容器在底层设备上的起始偏移（分区视图），
                // 否则会把数据写到整盘的错误位置，属于灾难性错误。
                if (info.Manifest.BlockSize == 0 || record.Length != info.Manifest.BlockSize)
                {
                    throw new InvalidDataException(
                        $"日志块大小与清单不一致（清单 {info.Manifest.BlockSize}，记录 {record.Length}）");
                }

                long byteOffset = info.Manifest.BaseOffset + ((long)record.Paddr * info.Manifest.BlockSize);
                device.Write(byteOffset, data);
                progress?.Invoke(records.Count - i);
            }
        }

        device.Flush();
        MarkManifestStatus(info.ManifestPath, "restored");
        return records.Count;
    }

    /// <summary>只读统计日志中的块数，用于回滚前评估影响范围。</summary>
    public static int CountRecords(JournalInfo info)
    {
        try
        {
            using FileStream reader = new(info.JournalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] header = new byte[RecordHeaderSize];
            long position = 0;
            int count = 0;

            while (position + RecordHeaderSize <= reader.Length)
            {
                reader.Position = position;
                if (reader.Read(header, 0, RecordHeaderSize) != RecordHeaderSize)
                {
                    break;
                }

                if (BinaryPrimitives.ReadUInt32LittleEndian(header) != RecordMagic)
                {
                    break;
                }

                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
                if (length <= 0 || position + RecordHeaderSize + length > reader.Length)
                {
                    break;
                }

                count++;
                position += RecordHeaderSize + length;
            }

            return count;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static void MarkManifestStatus(string manifestPath, string status)
    {
        try
        {
            JournalManifest? manifest = JsonSerializer.Deserialize<JournalManifest>(File.ReadAllText(manifestPath));
            if (manifest is null)
            {
                return;
            }

            manifest.Status = status;
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
        }
    }
}
