using Apfs.Core.IO;

namespace Apfs.Core.Safety;

/// <summary>写保护/门禁拒绝异常。所有「不安全就不写」的判定都抛这个类型。</summary>
public sealed class WriteGuardException : Exception
{
    public WriteGuardException(string message) : base(message)
    {
    }

    public WriteGuardException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>写会话参数。</summary>
public sealed class WriteOptions
{
    /// <summary>撤销日志目录（必须可写，建议放在系统盘而非目标盘）。</summary>
    public required string BackupDirectory { get; init; }

    /// <summary>操作日志目录。</summary>
    public required string LogDirectory { get; init; }

    /// <summary>是否在写入前执行快速完整性校验（强烈建议保持开启）。</summary>
    public bool RunIntegrityCheck { get; init; } = true;

    /// <summary>是否执行深度完整性校验（大容量卷上耗时较长）。</summary>
    public bool DeepIntegrityCheck { get; init; }

    /// <summary>备份目录最小剩余空间。不足则拒绝开启写会话。</summary>
    public long MinimumFreeBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>是否允许在降级容器（无有效检查点）上写入。默认禁止。</summary>
    public bool AllowDegradedContainer { get; init; }

    /// <summary>
    /// 容器在底层物理设备上的起始偏移（分区视图场景）。
    /// 写操作经由分区视图设备执行时无需此值；它仅用于撤销日志回滚时
    /// 把容器内块号换算为整盘绝对偏移。必须与打开设备时使用的分区偏移一致。
    /// </summary>
    public long BaseOffset { get; init; }
}

/// <summary>
/// 写会话：所有磁盘修改的唯一入口。
///
/// 事务语义（顺序不可交换）：
/// 1. 门禁：只读设备 / 加密卷 / 降级容器 / Fusion / 空间不足 / 完整性失败 一律拒绝；
/// 2. 备份：每个块在被覆盖前，先把原始内容写入撤销日志并 fsync；
/// 3. 写入：只写数据块（不触碰元数据），写后立即让块缓存失效；
/// 4. 提交：flush 设备 → 回读校验由调用方完成 → 标记日志 committed；
/// 5. 失败/异常：按倒序回放撤销日志，恢复到事务开始前的状态。
///
/// 为什么只允许写数据块：APFS 元数据变更需要同时更新 B 树、omap、spaceman 与检查点，
/// 任何一步不完整都会导致卷无法挂载。本版本把「元数据不变」作为硬性前提，
/// 因此写入操作在结构上不可能破坏卷的可挂载性。
/// </summary>
public sealed class WriteSession : IDisposable
{
    private readonly UndoJournal _journal;
    private readonly List<string> _writtenReasons = new();
    private bool _committed;
    private bool _rolledBack;
    private bool _disposed;
    private long _dataBytesWritten;

    private WriteSession(
        ApfsContainer container,
        ApfsVolume volume,
        WriteOptions options,
        UndoJournal journal,
        OperationLog log,
        IntegrityReport? report)
    {
        Container = container;
        Volume = volume;
        Options = options;
        _journal = journal;
        Log = log;
        IntegrityReport = report;
    }

    public ApfsContainer Container { get; }

    public ApfsVolume Volume { get; }

    public WriteOptions Options { get; }

    public OperationLog Log { get; }

    public IntegrityReport? IntegrityReport { get; }

    public string JournalPath => _journal.JournalPath;

    public int BlocksJournaled => _journal.RecordCount;

    public long DataBytesWritten => _dataBytesWritten;

    public bool IsCommitted => _committed;

    /// <summary>最近一次回滚失败的原因（null 表示未发生或已成功）。</summary>
    public string? LastRollbackError { get; private set; }

    /// <summary>是否发生过回滚失败（数据可能处于不一致状态，需要在界面强提示）。</summary>
    public bool HasRollbackFailure => LastRollbackError is not null;

    public IReadOnlyList<string> WriteReasons => _writtenReasons;

    /// <summary>
    /// 开启写会话。任何门禁不通过都会抛 <see cref="WriteGuardException"/>。
    /// </summary>
    public static WriteSession Begin(ApfsContainer container, ApfsVolume volume, WriteOptions options)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(options);

        if (container.Device.IsReadOnly)
        {
            throw new WriteGuardException("设备以只读方式打开，无法写入。请重新以可写方式打开设备");
        }

        if (volume.IsEncrypted)
        {
            throw new WriteGuardException("加密卷（FileVault）在任何情况下都不允许写入：本版本不支持加密元数据事务");
        }

        if (!volume.IsReadable)
        {
            throw new WriteGuardException(
                $"卷「{volume.Name}」不可读，禁止写入：{volume.UnsupportedReason ?? "文件系统树不可用"}");
        }

        if (container.Superblock.IsFusion)
        {
            throw new WriteGuardException("Fusion 融合容器涉及跨盘块映射，本版本禁止写入");
        }

        if (container.IsDegraded && !options.AllowDegradedContainer)
        {
            throw new WriteGuardException(
                "容器未找到有效检查点（降级状态），此时写入可能覆盖新数据。已拒绝，可显式允许后重试");
        }

        EnsureFreeSpace(options);

        OperationLog log = new(options.LogDirectory, "write");

        log.Info("Write", "写会话开始", new
        {
            device = container.Device.DevicePath,
            volume = volume.Name,
            volumeUuid = volume.Uuid,
            blockSize = container.BlockSize,
            mountXid = container.MountXid,
        });

        IntegrityReport? report = null;
        if (options.RunIntegrityCheck)
        {
            log.Info("Write", "执行写入前完整性校验");
            report = IntegrityChecker.Verify(container, options.DeepIntegrityCheck, null, CancellationToken.None);
            log.Info("Write", "完整性校验结果", new
            {
                passed = report.Passed,
                summary = report.Summary,
                issues = report.Issues.Take(20).ToArray(),
            });

            if (!report.Passed)
            {
                log.Error("Write", "完整性校验未通过，拒绝写入");
                log.Dispose();
                throw new WriteGuardException(
                    $"写入前完整性校验未通过（{report.ObjectsFailed} 处异常），已拒绝写入。" +
                    $"首个问题：{report.Issues.FirstOrDefault() ?? "未知"}");
            }
        }

        UndoJournal journal = UndoJournal.Create(
            options.BackupDirectory,
            container.Superblock.Uuid,
            container.BlockSize,
            container.MountXid,
            container.Device.DevicePath,
            $"写入卷「{volume.Name}」",
            options.BaseOffset);

        log.Info("Write", "撤销日志已创建", new { journal = journal.JournalPath });

        return new WriteSession(container, volume, options, journal, log, report);
    }

    private static void EnsureFreeSpace(WriteOptions options)
    {
        try
        {
            Directory.CreateDirectory(options.BackupDirectory);
            string root = Path.GetPathRoot(Path.GetFullPath(options.BackupDirectory)) ?? "C:\\";
            DriveInfo drive = new(root);

            if (drive.AvailableFreeSpace < options.MinimumFreeBytes)
            {
                throw new WriteGuardException(
                    $"备份目录所在盘剩余空间不足：{ApfsDeviceScanner.FormatSize(drive.AvailableFreeSpace)} " +
                    $"< 要求的 {ApfsDeviceScanner.FormatSize(options.MinimumFreeBytes)}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new WriteGuardException($"备份目录不可用：{options.BackupDirectory}（{ex.Message}）", ex);
        }
    }

    /// <summary>
    /// 写入一个完整块（长度必须等于容器块大小）。
    /// 该方法只允许写文件数据块，调用方必须保证 paddr 不属于任何元数据对象。
    /// </summary>
    public void WriteBlock(ulong paddr, ReadOnlySpan<byte> data, string reason)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_committed || _rolledBack)
        {
            throw new InvalidOperationException("写会话已结束，不能再写入");
        }

        int blockSize = (int)Container.BlockSize;
        if (data.Length != blockSize)
        {
            throw new ArgumentException(
                $"写入块长度必须为 {blockSize} 字节，实际 {data.Length}", nameof(data));
        }

        if (paddr >= Container.BlockCount)
        {
            throw new WriteGuardException($"目标块 {paddr} 超出容器范围 {Container.BlockCount}");
        }

        // 先备份：读取原始内容并落盘，之后才允许覆盖。
        byte[] original = Container.ReadBlockCopy(paddr);
        _journal.BackupBlock(paddr, original);

        Container.Device.Write((long)paddr * blockSize, data);
        Container.Cache.Invalidate((long)paddr);

        _dataBytesWritten += data.Length;
        if (_writtenReasons.Count < 32 && !_writtenReasons.Contains(reason))
        {
            _writtenReasons.Add(reason);
        }
    }

    /// <summary>把设备缓存刷到介质（提交前与回读校验前调用）。</summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Container.Device.Flush();
        Container.Cache.Clear();
    }

    /// <summary>提交事务。提交后不可回滚（日志保留用于审计）。</summary>
    public void Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_committed)
        {
            return;
        }

        Flush();
        _journal.MarkCommitted();
        _committed = true;

        Log.Info("Write", "写事务已提交", new
        {
            blocksJournaled = _journal.RecordCount,
            bytesWritten = _dataBytesWritten,
            reasons = _writtenReasons.ToArray(),
        });
    }

    /// <summary>回滚事务：按倒序把原始块写回设备。</summary>
    public void Rollback()
    {
        if (_disposed || _rolledBack || _committed)
        {
            return;
        }

        Log.Warn("Write", "开始回滚写事务");

        try
        {
            // 必须先 flush：日志流仍在写入位置，未落盘的记录读到的是旧长度。
            _journal.Flush();

            JournalInfo info = new()
            {
                JournalPath = _journal.JournalPath,
                ManifestPath = _journal.ManifestPath,
                Manifest = _journal.Manifest,
            };

            int restored = UndoJournal.Restore(info, Container.Device, null, CancellationToken.None);
            Container.Cache.Clear();
            _rolledBack = true;

            Log.Warn("Write", "回滚完成", new { restoredBlocks = restored });
        }
        catch (Exception ex)
        {
            // 回滚失败是最严重的情况：必须把日志路径明确告知用户，供人工恢复。
            LastRollbackError = ex.Message;

            Log.Error("Write", "回滚失败，请使用日志文件人工恢复", new
            {
                journal = _journal.JournalPath,
                error = ex.Message,
            });

            throw new WriteGuardException(
                $"回滚失败：{ex.Message}。原始数据仍保存在撤销日志中：{_journal.JournalPath}", ex);
        }

        _journal.MarkRolledBack();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            // 未提交即销毁 → 视为异常路径，自动回滚，避免留下半完成状态。
            if (!_committed && !_rolledBack)
            {
                try
                {
                    Rollback();
                }
                catch (WriteGuardException)
                {
                    // 已记录日志，此处不再抛出以免掩盖原始异常。
                }
            }
        }
        finally
        {
            _disposed = true;
            _journal.Dispose();
            Log.Dispose();
        }
    }
}
