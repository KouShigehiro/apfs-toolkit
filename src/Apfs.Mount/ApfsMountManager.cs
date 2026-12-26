using System.IO;
using Apfs.Core;
using Apfs.Core.IO;
using Apfs.Core.Safety;
using Apfs.Core.Write;
using DokanNet;
using DokanNet.Logging;

namespace Apfs.Mount;

/// <summary>挂载结果分类，用于界面/命令行给出明确错误提示。</summary>
public enum ApfsMountStatus
{
    Mounted,
    ReadOnlyMounted,
    DriverMissing,
    PermissionDenied,
    EncryptedLocked,
    UnsupportedFeature,
    CorruptOrInvalid,
    NotApfs,
    NoFreeDriveLetter,
    DriveLetterInUse,
    Failed,
}

/// <summary>挂载选项。</summary>
public sealed class ApfsMountOptions
{
    /// <summary>以只读方式挂载（快照始终只读）。</summary>
    public bool ReadOnly { get; init; }

    /// <summary>指定盘符（如 'Z'）；为空时自动分配 D..Z 中第一个可用盘符。</summary>
    public char? DriveLetter { get; init; }

    /// <summary>是否把卷中的快照额外挂载为只读盘符（默认开启）。</summary>
    public bool MountSnapshots { get; init; } = true;

    /// <summary>卷内多卷时是否挂载全部卷（默认开启）。</summary>
    public bool MountAllVolumes { get; init; } = true;

    /// <summary>撤销日志目录；为空时使用 %LOCALAPPDATA%\ApfsToolkit\backups。</summary>
    public string? BackupDirectory { get; init; }

    /// <summary>操作日志目录；为空时使用 %LOCALAPPDATA%\ApfsToolkit\logs。</summary>
    public string? LogDirectory { get; init; }

    /// <summary>完整性校验（可关闭以加快大容量真实盘挂载）。</summary>
    public bool VerifyIntegrity { get; init; } = true;

    public WriteOptions BuildWriteOptions()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ApfsToolkit");
        return new WriteOptions
        {
            BackupDirectory = BackupDirectory ?? Path.Combine(root, "backups"),
            LogDirectory = LogDirectory ?? Path.Combine(root, "logs"),
            RunIntegrityCheck = VerifyIntegrity,
            DeepIntegrityCheck = false,
            BaseOffset = 0,
        };
    }
}

/// <summary>挂载结果。</summary>
public sealed class ApfsMountResult
{
    public required ApfsMountStatus Status { get; init; }
    public required string Message { get; init; }
    public bool Success => Status is ApfsMountStatus.Mounted or ApfsMountStatus.ReadOnlyMounted;
    public string? Label { get; init; }
    public char? DriveLetter { get; init; }
    public bool IsReadOnly { get; init; }
    public ApfsMountGroup? Group { get; init; }

    public static ApfsMountResult Fail(ApfsMountStatus status, string message) =>
        new() { Status = status, Message = message };
}

/// <summary>一个已挂载盘符的会话。</summary>
public sealed class ApfsMountedVolume : IDisposable
{
    private readonly DokanInstance _dokanInstance;
    private readonly ApfsDokanFileSystem _operations;
    private readonly IApfsFileSystem _fs;
    private readonly Timer? _commitTimer;
    private ApfsMountGroup? _group;
    private bool _disposed;

    internal ApfsMountedVolume(
        char driveLetter,
        string label,
        bool isReadOnly,
        bool isSnapshot,
        string? snapshotName,
        string source,
        DokanInstance dokanInstance,
        ApfsDokanFileSystem operations,
        IApfsFileSystem fs)
    {
        DriveLetter = driveLetter;
        Label = label;
        IsReadOnly = isReadOnly;
        IsSnapshot = isSnapshot;
        SnapshotName = snapshotName;
        Source = source;
        _dokanInstance = dokanInstance;
        _operations = operations;
        _fs = fs;

        if (!isReadOnly)
        {
            _commitTimer = new Timer(_ =>
            {
                try
                {
                    _operations.CommitFromHost();
                }
                catch
                {
                    // 后台提交失败保留脏状态，等下一次 Flush/Unmount 重试。
                }
            }, null, TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(1500));
        }
    }

    public char DriveLetter { get; }

    public string MountPoint => $"{DriveLetter}:";

    public string Label { get; }

    public bool IsReadOnly { get; }

    public bool IsSnapshot { get; }

    public string? SnapshotName { get; }

    public string Source { get; }

    public bool IsAlive => !_disposed && _dokanInstance.IsFileSystemRunning();

    internal void AttachGroup(ApfsMountGroup group) => _group = group;

    internal void DisposeInstanceOnly()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _commitTimer?.Dispose();
        try
        {
            _dokanInstance.Dispose();
        }
        catch
        {
        }

        try
        {
            _fs.Flush();
            if (!IsReadOnly)
            {
                _fs.Sync();
            }
        }
        catch
        {
        }

        _fs.Dispose();
    }

    public void Dispose()
    {
        if (_group is not null)
        {
            _group.Dispose();
            return;
        }

        DisposeInstanceOnly();
    }

    public override string ToString() =>
        $"{MountPoint} {Label}{(IsSnapshot ? $"（快照：{SnapshotName}）" : string.Empty)} [{(IsReadOnly ? "只读" : "读写")}]";
}

/// <summary>同一次挂载产生的所有盘符（主卷 + 快照只读视图 + 同容器其它卷）。</summary>
public sealed class ApfsMountGroup : IDisposable
{
    private readonly List<ApfsMountedVolume> _volumes = new();
    private readonly ApfsContainer _container;
    private bool _disposed;

    internal ApfsMountGroup(ApfsContainer container)
    {
        _container = container;
    }

    public IReadOnlyList<ApfsMountedVolume> Volumes => _volumes;

    /// <summary>只移除组内某个盘符；当组内所有盘符都被移除时释放容器。</summary>
    public bool Unmount(char driveLetter)
    {
        ApfsMountedVolume? target = _volumes.FirstOrDefault(v => v.DriveLetter == driveLetter);
        if (target is null)
        {
            return false;
        }

        target.DisposeInstanceOnly();
        _volumes.Remove(target);
        if (_volumes.Count == 0)
        {
            Dispose();
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (ApfsMountedVolume volume in _volumes.ToList())
        {
            volume.DisposeInstanceOnly();
        }

        _volumes.Clear();
        _container.Dispose();
    }

    internal void Add(ApfsMountedVolume volume)
    {
        volume.AttachGroup(this);
        _volumes.Add(volume);
    }
}

/// <summary>挂载/卸载 APFS 卷的统一入口。</summary>
public static class ApfsMountManager
{
    public static bool IsDriverInstalled => DokanDriver.IsInstalled;

    public static ApfsMountResult MountImage(string imagePath, ApfsMountOptions? options = null)
    {
        options ??= new ApfsMountOptions();

        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return ApfsMountResult.Fail(ApfsMountStatus.NotApfs, $"找不到镜像文件：{imagePath}");
        }

        if (!DokanDriver.IsInstalled)
        {
            return DriverMissingResult();
        }

        IBlockDevice? device = null;
        ApfsContainer? container = null;
        try
        {
            device = new ImageFileDevice(imagePath, writable: !options.ReadOnly);
            container = ApfsContainer.Open(device);
            return MountContainer(container, options, $"镜像 {Path.GetFileName(imagePath)}", ownsDevice: true);
        }
        catch (Exception ex)
        {
            container?.Dispose();
            if (container is null)
            {
                device?.Dispose();
            }

            return FromException(ex, imagePath);
        }
    }

    public static ApfsMountResult MountPhysicalDisk(int diskNumber, ApfsMountOptions? options = null)
    {
        options ??= new ApfsMountOptions();

        if (!DokanDriver.IsInstalled)
        {
            return DriverMissingResult();
        }

        if (!IsAdministrator())
        {
            return ApfsMountResult.Fail(
                ApfsMountStatus.PermissionDenied,
                "挂载物理磁盘需要管理员权限：请右键程序选择「以管理员身份运行」后重试（仅挂载镜像文件不需要管理员）");
        }

        RawDevice? raw = null;
        IBlockDevice? view = null;
        ApfsContainer? container = null;
        try
        {
            IReadOnlyList<ApfsDeviceInfo> parts = ApfsDeviceScanner.ScanSingleDisk(diskNumber);
            ApfsDeviceInfo? target = parts.FirstOrDefault(p => p.IsApfs && p.ProbeSucceeded);
            if (target is null)
            {
                string detail = parts.Count > 0
                    ? "磁盘存在但未发现 APFS 分区（可能是 MBR/未分区或分区类型非 Apple APFS）"
                    : "无法访问该磁盘或磁盘编号不存在";
                return ApfsMountResult.Fail(ApfsMountStatus.NotApfs, $"磁盘 {diskNumber} 未找到可用 APFS 分区：{detail}");
            }

            raw = new RawDevice(target.DevicePath, writable: !options.ReadOnly);
            view = new SubrangeDevice(
                raw,
                target.Offset,
                target.Length,
                allowWrite: !options.ReadOnly,
                ownsInner: true);
            raw = null; // 所有权已交给 SubrangeDevice -> ApfsContainer
            container = ApfsContainer.Open(view);
            view = null; // 所有权已交给 ApfsContainer
            return MountContainer(container, options, $"磁盘 {diskNumber} {target.DisplayName}", ownsDevice: true);
        }
        catch (Exception ex)
        {
            container?.Dispose();
            view?.Dispose();
            raw?.Dispose();
            return FromException(ex, $"物理磁盘 {diskNumber}");
        }
    }

    private static ApfsMountResult MountContainer(
        ApfsContainer container,
        ApfsMountOptions options,
        string source,
        bool ownsDevice)
    {
        if (container.Volumes.Count == 0)
        {
            container.Dispose();
            return ApfsMountResult.Fail(
                ApfsMountStatus.CorruptOrInvalid,
                "APFS 容器中没有可识别的卷（卷超级块缺失或已损坏）");
        }

        if (options.ReadOnly && container.IsDegraded)
        {
            // 只读挂载允许降级容器（回退到块 0 超级块），但要在消息中提示。
        }

        ApfsMountGroup group = new(container);
        List<string> warnings = new();
        bool mountedAny = false;
        ApfsMountedVolume? primary = null;

        try
        {
            List<ApfsVolume> volumes = options.MountAllVolumes
                ? container.Volumes.Where(v => v.IsReadable).ToList()
                : new List<ApfsVolume> { container.Volumes[0] };

            if (volumes.Count == 0)
            {
                ApfsVolume first = container.Volumes[0];
                string reason = first.IsEncrypted
                    ? $"卷「{first.Name}」已加密（FileVault），需要密钥解锁后才能挂载"
                    : $"卷「{first.Name}」不可读取：{first.UnsupportedReason ?? "元数据损坏"}";
                ApfsMountStatus status = first.IsEncrypted
                    ? ApfsMountStatus.EncryptedLocked
                    : ApfsMountStatus.CorruptOrInvalid;
                DisposeGroupQuietly(group, container);
                return ApfsMountResult.Fail(status, reason);
            }

            foreach (ApfsVolume volume in volumes)
            {
                if (volume.IsEncrypted)
                {
                    warnings.Add($"卷「{volume.Name}」已加密，已跳过（EncryptedLocked）");
                    continue;
                }

                if (!volume.IsReadable)
                {
                    warnings.Add($"卷「{volume.Name}」不可读取，已跳过：{volume.UnsupportedReason}");
                    continue;
                }

                if (options.VerifyIntegrity && !options.ReadOnly)
                {
                    IntegrityReport report = IntegrityChecker.Verify(container, deep: false, null, CancellationToken.None);
                    if (!report.Passed)
                    {
                        throw new ApfsCorruptionException(
                            $"完整性校验未通过，拒绝以读写方式挂载以防数据损坏：{string.Join("；", report.Issues.Take(3))}");
                    }
                }

                char? letter = options.DriveLetter;
                if (letter is null)
                {
                    letter = FindFreeDriveLetter(group.Volumes.Select(v => v.DriveLetter));
                    if (letter is null)
                    {
                        DisposeGroupQuietly(group, container);
                        return ApfsMountResult.Fail(ApfsMountStatus.NoFreeDriveLetter, "没有可用的盘符（D–Z 均被占用）");
                    }
                }
                else
                {
                    if (group.Volumes.Any(v => v.DriveLetter == letter.Value) || IsDriveLetterUsed(letter.Value))
                    {
                        DisposeGroupQuietly(group, container);
                        return ApfsMountResult.Fail(ApfsMountStatus.DriveLetterInUse, $"盘符 {letter.Value}: 已被占用，请选择其它盘符");
                    }
                }

                IApfsFileSystem fs;
                bool readOnly = options.ReadOnly;
                if (readOnly)
                {
                    fs = new ApfsReadOnlyVolume(container, volume);
                }
                else
                {
                    try
                    {
                        fs = ApfsWritableVolume.Open(container, volume, options.BuildWriteOptions());
                    }
                    catch (ApfsVolumeLockedException)
                    {
                        throw;
                    }
                    catch (ApfsUnsupportedFeatureException)
                    {
                        throw;
                    }
                    catch (ApfsPermissionException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or BlockDeviceException or UnauthorizedAccessException)
                    {
                        // 通常是物理设备写保护/权限不足：给出明确提示而不是静默降级。
                        throw new ApfsPermissionException($"无法以读写方式打开卷「{volume.Name}」：{ex.Message}", ex);
                    }
                }

                ApfsMountedVolume mounted = StartDokan(
                    fs,
                    letter.Value,
                    readOnly,
                    volume.Name,
                    isSnapshot: false,
                    snapshotName: null,
                    source,
                    container.BlockSize);
                group.Add(mounted);
                mountedAny = true;
                primary ??= mounted;

                // 仅第一个卷使用用户指定盘符；后续卷自动分配。
                options = WithAutoLetter(options);

                if (options.MountSnapshots && volume.ListSnapshots().Count > 0)
                {
                    foreach (SnapshotRecord snapshot in volume.ListSnapshots())
                    {
                        try
                        {
                            ApfsVolume snapView = volume.OpenSnapshot(snapshot);
                            if (!snapView.IsReadable)
                            {
                                warnings.Add($"快照「{snapshot.Name}」不可读取：{snapView.UnsupportedReason}");
                                continue;
                            }

                            char? snapLetter = FindFreeDriveLetter(group.Volumes.Select(v => v.DriveLetter));
                            if (snapLetter is null)
                            {
                                warnings.Add($"快照「{snapshot.Name}」未挂载：没有可用盘符");
                                continue;
                            }

                            ApfsReadOnlyVolume snapFs = new(container, snapView);
                            ApfsMountedVolume snapMounted = StartDokan(
                                snapFs,
                                snapLetter.Value,
                                readOnly: true,
                                label: $"{volume.Name} ({snapshot.Name})",
                                isSnapshot: true,
                                snapshotName: snapshot.Name,
                                source,
                                container.BlockSize);
                            group.Add(snapMounted);
                        }
                        catch (Exception ex) when (ex is ApfsCorruptionException or IOException or NotSupportedException or BlockDeviceException)
                        {
                            warnings.Add($"快照「{snapshot.Name}」挂载失败：{ex.Message}");
                        }
                    }
                }
            }

            if (!mountedAny)
            {
                DisposeGroupQuietly(group, container);
                string detail = warnings.Count > 0 ? string.Join("；", warnings) : "所有卷均不可读或已加密";
                return ApfsMountResult.Fail(ApfsMountStatus.CorruptOrInvalid, detail);
            }

            string message = primary!.IsReadOnly
                ? $"已只读挂载到 {primary.MountPoint}（{primary.Label}）"
                : $"已挂载到 {primary.MountPoint}（{primary.Label}），打开「此电脑」即可读写";
            if (group.Volumes.Count > 1)
            {
                message += $"；共挂载 {group.Volumes.Count} 个盘符：" +
                           string.Join("、", group.Volumes.Select(v => $"{v.MountPoint} {v.Label}{(v.IsSnapshot ? "(快照只读)" : string.Empty)}"));
            }

            if (warnings.Count > 0)
            {
                message += "；提示：" + string.Join("；", warnings);
            }

            return new ApfsMountResult
            {
                Status = primary.IsReadOnly ? ApfsMountStatus.ReadOnlyMounted : ApfsMountStatus.Mounted,
                Message = message,
                Label = primary.Label,
                DriveLetter = primary.DriveLetter,
                IsReadOnly = primary.IsReadOnly,
                Group = group,
            };
        }
        catch (Exception ex)
        {
            DisposeGroupQuietly(group, container);
            return FromException(ex, source);
        }
    }

    private static ApfsMountOptions WithAutoLetter(ApfsMountOptions options) => new()
    {
        ReadOnly = options.ReadOnly,
        DriveLetter = null,
        MountSnapshots = options.MountSnapshots,
        MountAllVolumes = options.MountAllVolumes,
        BackupDirectory = options.BackupDirectory,
        LogDirectory = options.LogDirectory,
        VerifyIntegrity = options.VerifyIntegrity,
    };

    private static void DisposeGroupQuietly(ApfsMountGroup group, ApfsContainer container)
    {
        try
        {
            group.Dispose();
        }
        catch
        {
            try
            {
                container.Dispose();
            }
            catch
            {
            }
        }
    }

    private static ApfsMountedVolume StartDokan(
        IApfsFileSystem fs,
        char driveLetter,
        bool readOnly,
        string label,
        bool isSnapshot,
        string? snapshotName,
        string source,
        uint blockSize)
    {
        NullLogger logger = new();
        Dokan dokan = new(logger);
        ApfsDokanFileSystem operations = new(fs, readOnly);
        try
        {
            DokanInstanceBuilder builder = new DokanInstanceBuilder(dokan)
                .ConfigureLogger(() => logger)
                .ConfigureOptions(options =>
                {
                    options.Version = DokanInstanceBuilder.DOKAN_VERSION;
                    options.MountPoint = $"{driveLetter}:";
                    options.Options = DokanOptions.FixedDrive |
                                      (readOnly ? DokanOptions.WriteProtection : (DokanOptions)0);
                    options.AllocationUnitSize = (int)Math.Clamp(blockSize, 512u, 65536u);
                    options.SectorSize = 512;
                    options.TimeOut = TimeSpan.FromSeconds(60);
                });

            DokanInstance instance = builder.Build(operations);
            return new ApfsMountedVolume(
                driveLetter,
                label,
                readOnly,
                isSnapshot,
                snapshotName,
                source,
                instance,
                operations,
                fs);
        }
        catch
        {
            dokan.Dispose();
            throw;
        }
    }

    private static ApfsMountResult DriverMissingResult()
    {
        string? installer = DokanDriver.FindInstaller();
        string hint = installer is not null
            ? $"请运行随附的驱动安装包（{installer}）或以管理员身份在程序中点击「安装挂载驱动」"
            : $"请从 https://github.com/dokan-dev/dokany/releases 下载并安装 Dokan 2.x 驱动（{DokanDriver.InstallerFileName}）";
        return ApfsMountResult.Fail(
            ApfsMountStatus.DriverMissing,
            $"未检测到 Dokan 文件系统驱动，无法把 APFS 卷映射为 Windows 盘符。{hint}");
    }

    public static char? FindFreeDriveLetter(IEnumerable<char>? reserved = null)
    {
        HashSet<char> used = DriveInfo.GetDrives()
            .Select(d => char.ToUpperInvariant(d.Name[0]))
            .ToHashSet();
        if (reserved is not null)
        {
            foreach (char letter in reserved)
            {
                used.Add(letter);
            }
        }

        for (char letter = 'D'; letter <= 'Z'; letter++)
        {
            if (!used.Contains(letter) && !Directory.Exists($"{letter}:\\"))
            {
                return letter;
            }
        }

        return null;
    }

    public static bool IsDriveLetterUsed(char driveLetter)
    {
        char upper = char.ToUpperInvariant(driveLetter);
        return DriveInfo.GetDrives().Any(d => char.ToUpperInvariant(d.Name[0]) == upper) ||
               Directory.Exists($"{upper}:\\");
    }

    internal static bool IsAdministrator()
    {
        try
        {
            using System.Security.Principal.WindowsIdentity identity =
                System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static ApfsMountResult FromException(Exception ex, string source)
    {
        if (ex is ApfsVolumeLockedException locked)
        {
            return ApfsMountResult.Fail(ApfsMountStatus.EncryptedLocked, locked.Message);
        }

        if (ex is ApfsUnsupportedFeatureException unsupported)
        {
            return ApfsMountResult.Fail(ApfsMountStatus.UnsupportedFeature, unsupported.Message);
        }

        if (ex is ApfsPermissionException permission)
        {
            return ApfsMountResult.Fail(ApfsMountStatus.PermissionDenied, permission.Message);
        }

        if (ex is UnauthorizedAccessException unauthorized)
        {
            return ApfsMountResult.Fail(ApfsMountStatus.PermissionDenied,
                $"权限不足，无法访问 {source}：{unauthorized.Message}。请以管理员身份运行本程序");
        }

        if (ex is ApfsCorruptionException corruption)
        {
            return ApfsMountResult.Fail(ApfsMountStatus.CorruptOrInvalid,
                $"APFS 分区损坏或不兼容，无法挂载：{corruption.Message}");
        }

        if (ex is BlockDeviceException deviceError)
        {
            string message = deviceError.Message + " " + (deviceError.InnerException?.Message ?? string.Empty);
            if (message.Contains("管理员", StringComparison.Ordinal) ||
                message.Contains("拒绝访问", StringComparison.Ordinal) ||
                message.Contains("Access", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("权限", StringComparison.Ordinal))
            {
                return ApfsMountResult.Fail(ApfsMountStatus.PermissionDenied,
                    $"权限不足，无法打开设备 {source}：{deviceError.Message}。请以管理员身份运行");
            }

            return ApfsMountResult.Fail(ApfsMountStatus.CorruptOrInvalid,
                $"设备访问/解析失败（{source}）：{deviceError.Message}");
        }

        string text = ex.Message;
        if (text.Contains("魔数", StringComparison.Ordinal) ||
            text.Contains("NXSB", StringComparison.Ordinal) ||
            text.Contains("不是 APFS", StringComparison.Ordinal))
        {
            return ApfsMountResult.Fail(ApfsMountStatus.NotApfs,
                $"目标不是有效的 APFS 容器（{source}）：{text}");
        }

        if (text.Contains("Dokan", StringComparison.OrdinalIgnoreCase) &&
            text.Contains("driver", StringComparison.OrdinalIgnoreCase))
        {
            return ApfsMountResult.Fail(ApfsMountStatus.DriverMissing,
                $"Dokan 驱动未就绪，挂载失败：{text}");
        }

        if (text.Contains("空间不足", StringComparison.Ordinal))
        {
            return ApfsMountResult.Fail(ApfsMountStatus.Failed, $"磁盘空间不足：{text}");
        }

        return ApfsMountResult.Fail(ApfsMountStatus.Failed,
            $"挂载 {source} 失败：{ex.GetType().Name}：{ex.Message}");
    }
}

/// <summary>
/// 自动挂载管理器：后台定时扫描接入的物理磁盘，发现 APFS 分区自动分配盘符并挂载。
/// 需要管理员权限（访问物理磁盘）且已安装 Dokan 驱动。
/// </summary>
public sealed class ApfsAutoMountManager : IDisposable
{
    private readonly ApfsMountOptions _options;
    private readonly TimeSpan _interval;
    private readonly Dictionary<string, ApfsMountGroup> _mounted = new();
    private readonly Dictionary<string, DateTime> _failedAttempts = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _disposed;

    public ApfsAutoMountManager(ApfsMountOptions? options = null, TimeSpan? interval = null)
    {
        _options = options ?? new ApfsMountOptions();
        _interval = interval ?? TimeSpan.FromSeconds(3);
    }

    public event Action<ApfsMountResult>? VolumeMounted;

    public event Action<string>? StatusChanged;

    public IReadOnlyCollection<ApfsMountGroup> ActiveGroups
    {
        get
        {
            lock (_mounted)
            {
                return _mounted.Values.ToList();
            }
        }
    }

    public bool IsRunning => _loop is { IsCompleted: false };

    public void Start()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ApfsAutoMountManager));
        }

        if (IsRunning)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }

        _cts?.Dispose();
        _cts = null;
        _loop = null;
    }

    /// <summary>立即扫描一次（不等待定时器）。</summary>
    public void ScanNow()
    {
        try
        {
            ScanOnce();
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"自动挂载扫描失败：{ex.Message}");
        }
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (DokanDriver.IsInstalled)
                {
                    ScanOnce();
                }
                else
                {
                    StatusChanged?.Invoke("自动挂载等待 Dokan 驱动安装…");
                }
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"自动挂载扫描异常：{ex.Message}");
            }

            try
            {
                await Task.Delay(_interval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private DateTime _lastPrivilegeNotice = DateTime.MinValue;

    private void ScanOnce()
    {
        if (!ApfsMountManager.IsAdministrator())
        {
            if (DateTime.UtcNow - _lastPrivilegeNotice > TimeSpan.FromSeconds(60))
            {
                _lastPrivilegeNotice = DateTime.UtcNow;
                StatusChanged?.Invoke("自动挂载需要管理员权限（开机计划任务会以最高权限运行），当前未提权，已跳过扫描");
            }

            return;
        }

        IReadOnlyList<ApfsDeviceInfo> devices = ApfsDeviceScanner.ScanPhysicalDisks();
        foreach (ApfsDeviceInfo device in devices)
        {
            if (!device.IsApfs || !device.ProbeSucceeded)
            {
                continue;
            }

            string key = $"{device.DevicePath}|{device.Offset}|{device.Length}";
            lock (_mounted)
            {
                if (_mounted.ContainsKey(key))
                {
                    continue;
                }

                if (_failedAttempts.TryGetValue(key, out DateTime last) &&
                    DateTime.UtcNow - last < TimeSpan.FromSeconds(15))
                {
                    continue;
                }
            }

            ApfsMountResult result = ApfsMountManager.MountPhysicalDisk(device.DiskNumber, _options);
            if (result.Success && result.Group is not null)
            {
                lock (_mounted)
                {
                    _mounted[key] = result.Group;
                    _failedAttempts.Remove(key);
                }

                StatusChanged?.Invoke($"自动挂载成功：{result.Message}");
                VolumeMounted?.Invoke(result);
            }
            else
            {
                lock (_mounted)
                {
                    _failedAttempts[key] = DateTime.UtcNow;
                }

                StatusChanged?.Invoke($"自动挂载跳过：{result.Message}");
            }
        }
    }

    public bool Unmount(char driveLetter)
    {
        lock (_mounted)
        {
            foreach (KeyValuePair<string, ApfsMountGroup> pair in _mounted.ToList())
            {
                if (pair.Value.Unmount(driveLetter))
                {
                    if (pair.Value.Volumes.Count == 0)
                    {
                        _mounted.Remove(pair.Key);
                    }

                    return true;
                }
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
        lock (_mounted)
        {
            foreach (ApfsMountGroup group in _mounted.Values)
            {
                try
                {
                    group.Dispose();
                }
                catch
                {
                }
            }

            _mounted.Clear();
        }
    }
}
