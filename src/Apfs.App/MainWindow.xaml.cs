using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Apfs.Core;
using Apfs.Core.IO;
using Apfs.Core.Safety;
using Apfs.Core.Write;
using Apfs.Mount;
using Microsoft.Win32;

namespace Apfs.App;

public partial class MainWindow : Window
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;

    private readonly List<(ulong Inode, string Name)> _path = new();
    private readonly string _backupDir;
    private readonly string _logDir;
    private readonly string _tempDir;

    private IBlockDevice? _device;
    private ApfsContainer? _container;
    private ApfsVolume? _volume;
    private DeviceEntry? _currentEntry;
    private bool _writeMode;
    private bool _suppressSelection;
    private bool _busy;
    private int _hotplugToken;
    private Point _dragStart;
    private FsItem? _dragCandidate;
    private readonly List<ApfsMountGroup> _mountGroups = new();
    private ApfsAutoMountManager? _autoMount;
    private bool _suppressAutoMount;

    public MainWindow()
    {
        InitializeComponent();

        // 小分辨率屏幕自适应：窗口尺寸不超过工作区，避免底部控件被裁剪。
        Rect workArea = SystemParameters.WorkArea;
        if (Width > workArea.Width)
        {
            Width = Math.Max(MinWidth, workArea.Width);
        }

        if (Height > workArea.Height)
        {
            Height = Math.Max(MinHeight, workArea.Height);
        }

        string root = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ApfsToolkit");

        _backupDir = System.IO.Path.Combine(root, "backup");
        _logDir = System.IO.Path.Combine(root, "logs");
        _tempDir = System.IO.Path.Combine(root, "tmp");

        Directory.CreateDirectory(_backupDir);
        Directory.CreateDirectory(_logDir);
        Directory.CreateDirectory(_tempDir);

        TxtAdmin.Text = IsAdministrator()
            ? "权限：管理员（可写物理磁盘）"
            : "权限：未提权（物理磁盘只读，镜像可写）";
        TxtAdmin.Foreground = IsAdministrator()
            ? (System.Windows.Media.Brush)FindResource("SuccessBrush")
            : (System.Windows.Media.Brush)FindResource("WarningBrush");
        TxtLogPath.Text = "日志目录：" + _logDir;

        UpdateOverview();
        InitializeAutoMount();
        AddLog("启动完成。日志目录：" + _logDir);
        Loaded += async (_, _) =>
        {
            await CheckPendingJournalsAsync();
            await RefreshDevicesAsync();
        };
    }

    // ==================================================================
    // 视图切换与概览（对应 Apple 设备左侧导航 + 右侧分组信息）
    // ==================================================================

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        // XAML 解析阶段 NavGeneral 的 IsChecked="True" 会提前触发 Checked，此时后续控件尚未创建，必须空保护。
        if (sender is not RadioButton radio || radio.IsChecked != true ||
            PanelGeneral is null || PanelFiles is null || PanelLogs is null)
        {
            return;
        }

        bool general = ReferenceEquals(radio, NavGeneral);
        bool files = ReferenceEquals(radio, NavFiles);
        bool logs = ReferenceEquals(radio, NavLogs);

        PanelGeneral.Visibility = general ? Visibility.Visible : Visibility.Collapsed;
        PanelFiles.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        PanelLogs.Visibility = logs ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHeader()
    {
        if (_container is not null && _volume is not null)
        {
            ApfsSuperblock s = _volume.Superblock;
            ulong blockSize = _container.BlockSize;
            ulong total = (ulong)_container.ContainerBytes;
            ulong used = Math.Min(total, s.TotalBlocksAllocated * blockSize);
            ulong free = total > used ? total - used : 0;

            TxtHeaderTitle.Text = _volume.Name;
            TxtHeaderSubtitle.Text =
                $"APFS 卷 · {ApfsDeviceScanner.FormatSize((long)total)} · {ApfsDeviceScanner.FormatSize((long)free)} 可用" +
                (_volume.IsEncrypted ? " · 已加密（仅元数据）" : string.Empty);
        }
        else if (_container is not null)
        {
            TxtHeaderTitle.Text = _currentEntry?.Title ?? "APFS 容器";
            TxtHeaderSubtitle.Text =
                $"APFS 容器 · {ApfsDeviceScanner.FormatSize(_container.ContainerBytes)} · {_container.Volumes.Count} 个卷";
        }
        else
        {
            TxtHeaderTitle.Text = "未连接设备";
            TxtHeaderSubtitle.Text = "请选择左侧设备，或打开 APFS 镜像文件";
        }
    }

    private void UpdateOverview()
    {
        const double BarWidth = 340;

        if (_container is null)
        {
            TxtOverviewStorage.Text = "尚未打开容器。";
            TxtOverviewVolume.Text = "未选择卷。";
            TxtOverviewContainer.Text = "未打开容器。";
            UsageUsedBar.Width = 0;
            UsageFreeBar.Width = 0;
            TxtUsageLegend.Text = "未打开容器";
            UpdateHeader();
            return;
        }

        ApfsContainer c = _container;
        NxSuperblock nx = c.Superblock;
        ulong blockSize = c.BlockSize;
        ulong totalBytes = (ulong)c.ContainerBytes;
        ulong usedBytes = _volume is not null
            ? Math.Min(totalBytes, _volume.Superblock.TotalBlocksAllocated * blockSize)
            : 0;
        ulong freeBytes = totalBytes > usedBytes ? totalBytes - usedBytes : 0;

        StringBuilder storage = new();
        storage.AppendLine($"容器总容量：{ApfsDeviceScanner.FormatSize((long)totalBytes)}");
        storage.AppendLine($"已用：{ApfsDeviceScanner.FormatSize((long)usedBytes)}    可用：{ApfsDeviceScanner.FormatSize((long)freeBytes)}");
        if (_volume is not null && _volume.IsEncrypted)
        {
            storage.AppendLine("该卷已加密：当前仅支持查看元数据，禁止读写。");
        }

        TxtOverviewStorage.Text = storage.ToString();

        double fraction = totalBytes == 0 ? 0 : (double)usedBytes / totalBytes;
        double usedWidth = Math.Round(BarWidth * fraction, 1);
        UsageUsedBar.Width = usedWidth;
        UsageFreeBar.Width = Math.Max(0, BarWidth - usedWidth);
        TxtUsageLegend.Text = _volume is null
            ? $"容器 {ApfsDeviceScanner.FormatSize((long)totalBytes)}"
            : $"已用 {ApfsDeviceScanner.FormatSize((long)usedBytes)} · 可用 {ApfsDeviceScanner.FormatSize((long)freeBytes)}";

        if (_volume is not null)
        {
            ApfsVolume v = _volume;
            ApfsSuperblock s = v.Superblock;
            StringBuilder volume = new();
            volume.AppendLine($"名称：{v.Name}");
            volume.AppendLine($"UUID：{v.Uuid}");
            volume.AppendLine($"角色：{VolumeRole.ToName(s.Role)}    大小写不敏感：{(s.IsCaseInsensitive ? "是" : "否")}");
            volume.AppendLine($"文件：{v.FileCount}    目录：{v.DirectoryCount}    快照：{s.NumSnapshots}");
            volume.AppendLine("加密：" + (v.IsEncrypted ? "是（仅元数据，拒绝读写）" : "否") +
                              (v.IsReadable ? string.Empty : $"    状态：不可读（{v.UnsupportedReason}）"));
            TxtOverviewVolume.Text = volume.ToString();
        }
        else
        {
            TxtOverviewVolume.Text = "容器中没有可用的卷。";
        }

        StringBuilder container = new();
        container.AppendLine($"容器 UUID：{nx.Uuid}");
        container.AppendLine($"检查点 xid：{c.MountXid}（块 0 副本 xid={c.BaseSuperblock.Header.Xid}）");
        container.AppendLine($"几何：{c.BlockCount} 块 × {c.BlockSize} 字节    降级状态：{(c.IsDegraded ? "是（仅只读浏览）" : "否")}");
        container.AppendLine($"设备：{c.Device.DevicePath}");
        if (c.Warnings.Count > 0)
        {
            container.AppendLine("告警：" + string.Join("；", c.Warnings.Take(5)));
        }

        TxtOverviewContainer.Text = container.ToString();

        UpdateHeader();
    }

    // ==================================================================
    // 设备发现
    // ==================================================================

    private async Task RefreshDevicesAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        TxtStatus.Text = "正在扫描设备…";

        try
        {
            IReadOnlyList<ApfsDeviceInfo> scanned = await Task.Run(() => ApfsDeviceScanner.ScanPhysicalDisks());

            List<DeviceEntry> entries = new();
            foreach (ApfsDeviceInfo info in scanned.Where(i => i.IsApfs))
            {
                entries.Add(new DeviceEntry
                {
                    Title = info.DisplayName,
                    Subtitle = info.ProbeSucceeded
                        ? $"{(info.IsRemovable ? "移动介质" : "内置磁盘")} · {ApfsDeviceScanner.FormatSize(info.Length)}"
                        : $"探测失败：{info.ProbeError}",
                    Info = info,
                });
            }

            _suppressSelection = true;
            DeviceList.ItemsSource = entries;
            TxtDeviceHeader.Text = $"设备（{entries.Count} 个 APFS 分区）";
            _suppressSelection = false;

            AddLog($"扫描完成：发现 {entries.Count} 个 APFS 分区 / 容器");

            if (entries.Count == 0)
            {
                TxtStatus.Text = "未发现 APFS 分区。可点击「打开镜像…」载入 .img/.dmg 文件，或以管理员身份重启后再扫描";
                return;
            }

            DeviceList.SelectedIndex = 0;
            TxtStatus.Text = "就绪";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = "扫描失败：" + ex.Message;
            AddLog("扫描失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnRefreshDevices(object sender, RoutedEventArgs e)
    {
        CloseContainer();
        await RefreshDevicesAsync();
    }

    private async void OnDeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection || DeviceList.SelectedItem is not DeviceEntry entry)
        {
            return;
        }

        await OpenEntryAsync(entry);
    }

    private async Task OpenEntryAsync(DeviceEntry entry)
    {
        try
        {
            TxtStatus.Text = "正在打开容器…";
            CloseContainer();

            IBlockDevice device;
            if (entry.IsImage)
            {
                device = new ImageFileDevice(entry.ImagePath!, _writeMode);
            }
            else
            {
                ApfsDeviceInfo info = entry.Info!;
                // 现代 Windows 不再暴露 \\.\HarddiskN\PartitionM，必须打开整盘后
                // 用分区视图把 [Offset, Offset+Length) 映射为逻辑设备（偏移 0 即分区起始）。
                RawDevice disk = new(info.DevicePath, _writeMode);
                device = info.PartitionNumber == 0
                    ? new SubrangeDevice(disk, 0, disk.Length, allowWrite: _writeMode, ownsInner: true)
                    : new SubrangeDevice(disk, info.Offset, info.Length, allowWrite: _writeMode, ownsInner: true);
            }

            ApfsContainer container = await Task.Run(() => ApfsContainer.Open(device));

            _device = device;
            _container = container;
            _currentEntry = entry;

            foreach (string warning in container.Warnings)
            {
                AddLog("容器告警：" + warning);
            }

            List<VolumeEntry> volumes = container.Volumes.Select(v => new VolumeEntry
            {
                Title = (v.IsEncrypted ? "🔒 " : string.Empty) + v.Name,
                Subtitle = $"{VolumeRole.ToName(v.Superblock.Role)} · {v.FileCount} 文件 · {v.Uuid.ToString()[..8]}",
                Volume = v,
            }).ToList();

            _suppressSelection = true;
            VolumeList.ItemsSource = volumes;
            _suppressSelection = false;

            BtnVerify.IsEnabled = true;
            BtnEject.IsEnabled = device.IsRemovable;

            AddLog($"已打开容器 {container.Superblock.Uuid}（xid={container.MountXid}，" +
                   $"{container.BlockCount} 块 × {container.BlockSize} 字节，" +
                   $"{ApfsDeviceScanner.FormatSize(container.ContainerBytes)}），挂载 {volumes.Count} 个卷");

            if (volumes.Count > 0)
            {
                VolumeList.SelectedIndex = 0;
            }

            TxtVerifyResult.Text = "完整性校验：尚未执行";
            UpdateOverview();
            TxtStatus.Text = "就绪";
        }
        catch (Exception ex)
        {
            AddLog("打开容器失败：" + ex.Message);
            TxtStatus.Text = "打开失败";
            MessageBox.Show(
                $"无法打开该设备：\n{ex.Message}\n\n" +
                "常见原因：\n" +
                "· 未以管理员身份运行（访问物理磁盘需要提权）\n" +
                "· 该分区不是有效的 APFS 容器\n" +
                "· 磁盘被其它程序独占",
                "打开失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnVolumeSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection || VolumeList.SelectedItem is not VolumeEntry entry)
        {
            return;
        }

        _volume = entry.Volume;

        if (!_volume.IsReadable)
        {
            TxtVolumeWarning.Visibility = Visibility.Visible;
            TxtVolumeWarning.Text = "该卷不可读写：" + (_volume.UnsupportedReason ?? "未知原因");
            FileList.ItemsSource = null;
            TxtPath.Text = _volume.Name + "（不可读）";
            BtnImport.IsEnabled = false;
            BtnExport.IsEnabled = false;
            UpdateOverview();
            return;
        }

        TxtVolumeWarning.Visibility = Visibility.Collapsed;
        _path.Clear();
        _path.Add((ApfsConstants.RootDirInode, _volume.Name));
        LoadDirectory(ApfsConstants.RootDirInode);
        UpdateOverview();
    }

    // ==================================================================
    // 目录浏览
    // ==================================================================

    private void LoadDirectory(ulong inode)
    {
        if (_volume is null || !_volume.IsReadable)
        {
            return;
        }

        try
        {
            IReadOnlyList<FsItem> items = _volume.ListItems(inode);
            FileList.ItemsSource = items;

            TxtPath.Text = BuildPathText();
            BtnUp.IsEnabled = _path.Count > 1;
            TxtItemCount.Text = $"{items.Count} 项";
            TxtPreviewHint.Visibility = Visibility.Visible;
            PreviewTextBox.Visibility = Visibility.Collapsed;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewImage.Source = null;
            BtnExport.IsEnabled = false;
            BtnImport.IsEnabled = false;
        }
        catch (Exception ex)
        {
            AddLog("读取目录失败：" + ex.Message);
            TxtStatus.Text = "目录读取失败";
        }
    }

    private string BuildPathText() => "/" + string.Join("/", _path.Skip(1).Select(p => p.Name));

    private void OnNavigateUp(object sender, RoutedEventArgs e)
    {
        if (_path.Count <= 1)
        {
            return;
        }

        _path.RemoveAt(_path.Count - 1);
        LoadDirectory(_path[^1].Inode);
    }

    private async void OnFileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileList.SelectedItem is not FsItem item)
        {
            return;
        }

        if (item.IsDirectory)
        {
            _path.Add((item.Inode, item.Name));
            LoadDirectory(item.Inode);
            return;
        }

        await PreviewAsync(item);
    }

    private void OnFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is not FsItem item)
        {
            BtnExport.IsEnabled = false;
            BtnImport.IsEnabled = false;
            return;
        }

        BtnExport.IsEnabled = !item.IsDirectory && _volume is { IsReadable: true };
        BtnImport.IsEnabled = BtnExport.IsEnabled && _writeMode;
        UpdateInfo(item);
    }

    private void UpdateInfo(FsItem item)
    {
        if (_volume is null)
        {
            return;
        }

        StringBuilder builder = new();
        builder.AppendLine($"名称：{item.Name}");
        builder.AppendLine($"inode：{item.Inode}（父 {item.ParentInode}）");
        builder.AppendLine($"类型：{(item.IsDirectory ? "目录" : item.IsSymlink ? "符号链接" : "普通文件")}");
        builder.AppendLine($"逻辑大小：{item.SizeText}    占用：{item.AllocatedText}");
        builder.AppendLine($"修改时间：{item.ModifiedTime.ToLocalTime():yyyy-MM-dd HH:mm:ss}（UTC 存储）");
        builder.AppendLine($"权限：{item.Mode}    UID：{item.Owner}    GID：{item.Group}");

        if (item.IsSparse)
        {
            builder.AppendLine("特性：稀疏文件（存在空洞，读取时补零）");
        }

        if (item.IsSymlink)
        {
            try
            {
                string? target = _volume.TryReadSymlinkTarget(item.Inode);
                builder.AppendLine($"链接目标：{target ?? "(读取失败)"}");
            }
            catch (Exception ex)
            {
                builder.AppendLine($"链接目标读取失败：{ex.Message}");
            }
        }

        try
        {
            if (_volume.IsCompressed(item.Inode))
            {
                builder.AppendLine("特性：decmpfs 透明压缩（当前版本不支持解压预览/导出）");
            }

            IReadOnlyList<XattrRecord> attrs = _volume.ListXattrs(item.Inode);
            if (attrs.Count > 0)
            {
                builder.AppendLine($"扩展属性（{attrs.Count}）：");
                foreach (XattrRecord attr in attrs.Take(12))
                {
                    builder.AppendLine($"  · {attr.Name}（{attr.Value.Length} 字节）");
                }
            }

            IReadOnlyList<FileExtent> extents = _volume.GetExtents(item.Inode);
            if (extents.Count > 0)
            {
                builder.AppendLine($"数据块映射（{extents.Count} 段，最多显示 8 段）：");
                foreach (FileExtent extent in extents.Take(8))
                {
                    builder.AppendLine(
                        $"  逻辑 {extent.LogicalOffset} → 物理块 {(extent.IsHole ? "空洞" : extent.PhysicalBlock.ToString())}，{extent.Length} 字节");
                }
            }
        }
        catch (Exception ex)
        {
            builder.AppendLine("属性读取部分失败：" + ex.Message);
        }

        TxtInfo.Text = builder.ToString();
    }

    private async Task PreviewAsync(FsItem item)
    {
        if (_volume is null)
        {
            return;
        }

        TxtPreviewHint.Visibility = Visibility.Collapsed;
        PreviewTextBox.Visibility = Visibility.Collapsed;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
        TxtPreviewTitle.Text = "预览：" + item.Name;
        PreviewTextBox.Text = "正在加载…";
        PreviewTextBox.Visibility = Visibility.Visible;

        try
        {
            if (_volume.IsCompressed(item.Inode))
            {
                PreviewTextBox.Text = "该文件使用 decmpfs 透明压缩，本版本不支持解压预览。";
                return;
            }

            const int MaxBytes = 512 * 1024;
            int want = (int)Math.Min(item.Size, MaxBytes);
            byte[] buffer = new byte[want];

            using (ApfsFileStream stream = _volume.OpenFile(item.Inode))
            {
                int total = 0;
                while (total < want)
                {
                    int read = stream.Read(buffer, total, want - total);
                    if (read <= 0)
                    {
                        break;
                    }

                    total += read;
                }

                if (total < want)
                {
                    Array.Resize(ref buffer, total);
                }
            }

            string extension = System.IO.Path.GetExtension(item.Name).ToLowerInvariant();
            if (extension is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp")
            {
                BitmapImage bitmap = new();
                using (MemoryStream ms = new(buffer))
                {
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = ms;
                    bitmap.EndInit();
                }

                PreviewImage.Source = bitmap;
                PreviewTextBox.Visibility = Visibility.Collapsed;
                PreviewImage.Visibility = Visibility.Visible;
                return;
            }

            if (LooksLikeText(buffer))
            {
                PreviewTextBox.Text = Encoding.UTF8.GetString(buffer);
            }
            else
            {
                PreviewTextBox.Text = HexDump(buffer, 8192);
            }

            string suffix = item.Size > MaxBytes
                ? $"\n\n—— 已截断，仅显示前 {MaxBytes / 1024} KB（文件共 {item.SizeText}）——"
                : string.Empty;
            PreviewTextBox.Text += suffix;
        }
        catch (Exception ex)
        {
            PreviewTextBox.Text = "预览失败：" + ex.Message;
        }
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            return true;
        }

        int control = 0;
        int sample = Math.Min(data.Length, 8192);
        for (int i = 0; i < sample; i++)
        {
            byte b = data[i];
            if (b == 0)
            {
                return false;
            }

            if (b < 0x09 || (b > 0x0D && b < 0x20))
            {
                control++;
            }
        }

        return control * 100 / sample < 5;
    }

    private static string HexDump(ReadOnlySpan<byte> data, int maxBytes)
    {
        int length = Math.Min(data.Length, maxBytes);
        StringBuilder builder = new(length * 5);
        for (int offset = 0; offset < length; offset += 16)
        {
            builder.Append(offset.ToString("X8")).Append("  ");

            int lineEnd = Math.Min(offset + 16, length);
            for (int i = offset; i < offset + 16; i++)
            {
                builder.Append(i < lineEnd ? data[i].ToString("X2") : "  ").Append(' ');
            }

            builder.Append(" ");
            for (int i = offset; i < lineEnd; i++)
            {
                byte b = data[i];
                builder.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }

            builder.AppendLine();
        }

        return builder.ToString();
    }

    // ==================================================================
    // 导出 / 写入
    // ==================================================================

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_volume is null || FileList.SelectedItem is not FsItem item || item.IsDirectory)
        {
            return;
        }

        SaveFileDialog dialog = new()
        {
            FileName = item.Name,
            Filter = "所有文件|*.*",
            Title = "导出文件",
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        string destination = dialog.FileName;
        TxtStatus.Text = "正在导出…";

        try
        {
            await Task.Run(() => ApfsVolumeWriter.ExportFile(
                _volume, item.Inode, destination, null, CancellationToken.None));

            AddLog($"已导出 {item.Name} → {destination}");
            TxtStatus.Text = "导出完成";
        }
        catch (Exception ex)
        {
            AddLog("导出失败：" + ex.Message);
            TxtStatus.Text = "导出失败";
            MessageBox.Show("导出失败：\n" + ex.Message, "导出", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnImportOverwrite(object sender, RoutedEventArgs e)
    {
        if (!_writeMode)
        {
            MessageBox.Show("请先开启写模式。", "写模式未开启", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_volume is null || FileList.SelectedItem is not FsItem item || item.IsDirectory)
        {
            return;
        }

        OpenFileDialog dialog = new()
        {
            Filter = "所有文件|*.*",
            Title = "选择要写入的数据文件（必须与原文件等长）",
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        FileInfo source = new(dialog.FileName);
        if ((ulong)source.Length != item.Size)
        {
            MessageBox.Show(
                $"当前仅支持等长覆盖写。\n\n目标文件：{item.SizeText}（{item.Size} 字节）\n" +
                $"所选文件：{source.Length} 字节\n\n更改为不同长度需要修改 APFS B 树元数据，本版本不支持。",
                "长度不一致",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!ApfsVolumeWriter.CanOverwrite(_volume, item.Inode, out string reason))
        {
            MessageBox.Show("该文件不可原位写入：\n" + reason, "无法写入", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            $"即将覆盖写入：\n{item.Name}\n\n" +
            $"写入前会自动执行：\n" +
            $"1) 磁盘完整性校验（失败则拒绝写入）\n" +
            $"2) 块级撤销日志备份（可回滚）\n" +
            $"3) 写入后 SHA-256 回读校验（不一致自动回滚）\n\n" +
            $"撤销日志目录：{_backupDir}\n\n确认继续？",
            "确认写入",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        TxtStatus.Text = "正在写入…";

        try
        {
            WriteOptions options = new()
            {
                BackupDirectory = _backupDir,
                LogDirectory = _logDir,
                RunIntegrityCheck = true,
                BaseOffset = _currentEntry?.Info?.Offset ?? 0,
            };

            WriteResult result = await Task.Run(() =>
            {
                using FileStream input = File.OpenRead(dialog.FileName);
                using WriteSession session = WriteSession.Begin(_container!, _volume, options);
                WriteResult written = ApfsVolumeWriter.OverwriteFile(
                    _volume, item.Inode, input, session, null, CancellationToken.None);
                session.Commit();
                return written;
            });

            AddLog($"写入成功：{item.Name}，{result.BytesWritten} 字节，{result.BlocksWritten} 块，SHA-256={result.Sha256[..16]}…");
            TxtStatus.Text = "写入完成并通过回读校验";

            LoadDirectory(_path[^1].Inode);
            MessageBox.Show(
                $"写入完成并通过 SHA-256 回读校验。\n\n字节数：{result.BytesWritten}\n块数：{result.BlocksWritten}\n" +
                $"撤销日志已归档（可用于审计）。",
                "写入成功",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (WriteGuardException ex)
        {
            AddLog("写入被拒绝或已回滚：" + ex.Message);
            TxtStatus.Text = "写入已回滚";
            MessageBox.Show(ex.Message, "写入未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            AddLog("写入失败：" + ex.Message);
            TxtStatus.Text = "写入失败";
            MessageBox.Show("写入失败：\n" + ex.Message, "写入失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ==================================================================
    // 完整性校验 / 弹出 / 日志 / 提权
    // ==================================================================

    private async void OnVerify(object sender, RoutedEventArgs e)
    {
        if (_container is null)
        {
            return;
        }

        MessageBoxResult choice = MessageBox.Show(
            "是否执行深度校验？\n\n是：遍历全部 B 树叶子节点（更彻底，大卷耗时较长）\n否：仅校验结构入口（超级块、omap、各树根节点）",
            "完整性校验",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (choice == MessageBoxResult.Cancel)
        {
            return;
        }

        bool deep = choice == MessageBoxResult.Yes;
        TxtStatus.Text = deep ? "正在深度校验…" : "正在快速校验…";

        try
        {
            IntegrityReport report = await Task.Run(() =>
                IntegrityChecker.Verify(_container, deep, null, CancellationToken.None));

            AddLog("完整性校验：" + report.Summary);

            StringBuilder builder = new();
            builder.AppendLine(report.Summary);
            builder.AppendLine();

            if (report.Warnings.Count > 0)
            {
                builder.AppendLine("提示：");
                foreach (string warning in report.Warnings.Take(10))
                {
                    builder.AppendLine("  · " + warning);
                }

                builder.AppendLine();
            }

            if (report.Issues.Count > 0)
            {
                builder.AppendLine("问题：");
                foreach (string issue in report.Issues.Take(20))
                {
                    builder.AppendLine("  · " + issue);
                }
            }

            builder.AppendLine();
            builder.AppendLine(report.Passed
                ? "结论：结构完整，可以安全写入。"
                : "结论：存在元数据损坏，已禁止一切写操作。建议先用 macOS 磁盘工具修复，或仅做只读导出。");

            MessageBox.Show(builder.ToString(), "完整性校验结果", MessageBoxButton.OK,
                report.Passed ? MessageBoxImage.Information : MessageBoxImage.Warning);

            TxtVerifyResult.Text = "完整性校验：" + report.Summary +
                                   (report.Issues.Count > 0 ? "\n首个问题：" + report.Issues[0] : string.Empty);
            TxtStatus.Text = report.Passed ? "校验通过" : "校验发现问题";
        }
        catch (Exception ex)
        {
            AddLog("校验失败：" + ex.Message);
            TxtStatus.Text = "校验异常";
            MessageBox.Show(ex.Message, "校验异常", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnEject(object sender, RoutedEventArgs e)
    {
        if (_device is null)
        {
            return;
        }

        if (MessageBox.Show("确认安全弹出该设备？\n请确保没有其它程序正在访问它。", "安全弹出",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            CloseContainer();
            AddLog("设备已安全弹出");
            TxtStatus.Text = "已安全弹出";
            _ = RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            AddLog("弹出失败：" + ex.Message);
            MessageBox.Show("弹出失败：\n" + ex.Message, "弹出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = _logDir,
            UseShellExecute = true,
        });
    }

    private void OnElevate(object sender, RoutedEventArgs e)
    {
        try
        {
            string? executable = Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable))
            {
                MessageBox.Show("无法定位当前可执行文件。", "提权重启", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            CloseContainer();
            Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = true,
                Verb = "runas",
            });

            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            AddLog("提权重启失败：" + ex.Message);
        }
    }

    // ==================================================================
    // 热插拔与拖拽
    // ==================================================================

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource? source = PresentationSource.FromVisual(this) as HwndSource;

        // 深色标题栏（Windows 10 2004+ / Windows 11），与「Apple 设备」风格保持一致。
        if (source is not null)
        {
            try
            {
                int enabled = 1;
                DwmSetWindowAttribute(source.Handle, 20, ref enabled, sizeof(int));
                DwmSetWindowAttribute(source.Handle, 19, ref enabled, sizeof(int));
            }
            catch (Exception)
            {
                // 旧版 Windows 不支持该属性，忽略即可。
            }

            source.AddHook(WndProc);
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDeviceChange)
        {
            int eventType = wParam.ToInt32();
            if (eventType is DbtDeviceArrival or DbtDeviceRemoveComplete)
            {
                // 设备事件会短时间连发多次，做 1.2 秒去抖，避免反复重扫。
                int token = ++_hotplugToken;
                AddLog(eventType == DbtDeviceArrival ? "检测到设备插入，准备重新扫描…" : "检测到设备移除，准备重新扫描…");

                _ = Task.Run(async () =>
                {
                    await Task.Delay(1200);
                    if (token != _hotplugToken)
                    {
                        return;
                    }

                    await Dispatcher.InvokeAsync(async () =>
                    {
                        CloseContainer();
                        await RefreshDevicesAsync();
                    });
                });
            }
        }

        return IntPtr.Zero;
    }

    private void OnFileListMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragCandidate = null;
            return;
        }

        Point current = e.GetPosition(FileList);
        if (_dragCandidate is null)
        {
            _dragCandidate = FileList.SelectedItem as FsItem;
            _dragStart = current;
            return;
        }

        if (Math.Abs(current.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        FsItem item = _dragCandidate;
        _dragCandidate = null;

        if (item.IsDirectory || _volume is null)
        {
            return;
        }

        if (item.Size > 512UL * 1024 * 1024)
        {
            AddLog("拖拽导出已跳过：文件超过 512 MB，请改用「导出选中文件…」");
            return;
        }

        try
        {
            string tempPath = System.IO.Path.Combine(_tempDir, item.Name);
            ApfsVolumeWriter.ExportFile(_volume, item.Inode, tempPath, null, CancellationToken.None);
            AddLog($"拖拽导出临时副本：{tempPath}（拖出的是副本，修改不会回写磁盘）");
            DragDrop.DoDragDrop(FileList, new DataObject(DataFormats.FileDrop, new[] { tempPath }), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            AddLog("拖拽导出失败：" + ex.Message);
        }
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        string[] files = (string[])e.Data.GetData(DataFormats.FileDrop)!;
        if (files.Length == 0)
        {
            return;
        }

        string dropped = files[0];

        // 拖入 APFS 镜像时直接打开。
        if (File.Exists(dropped) && IsLikelyImage(dropped))
        {
            await OpenImageAsync(dropped);
            return;
        }

        if (FileList.SelectedItem is not FsItem item || item.IsDirectory)
        {
            AddLog("拖入文件需要先选中一个目标文件（用于等长覆盖写）");
            return;
        }

        if (!_writeMode)
        {
            AddLog("拖入覆盖被忽略：写模式未开启");
            return;
        }

        long length = new FileInfo(dropped).Length;
        if ((ulong)length != item.Size)
        {
            AddLog($"拖入覆盖被忽略：长度不一致（目标 {item.Size}，来源 {length}）");
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            $"将用「{System.IO.Path.GetFileName(dropped)}」覆盖写入「{item.Name}」？\n" +
            "该操作会先做完整性校验、块级备份，并在写入后做 SHA-256 回读校验。",
            "确认写入",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            TxtStatus.Text = "正在写入…";
            WriteOptions options = new()
            {
                BackupDirectory = _backupDir,
                LogDirectory = _logDir,
                BaseOffset = _currentEntry?.Info?.Offset ?? 0,
            };

            WriteResult result = await Task.Run(() =>
            {
                using FileStream input = File.OpenRead(dropped);
                using WriteSession session = WriteSession.Begin(_container!, _volume!, options);
                WriteResult written = ApfsVolumeWriter.OverwriteFile(
                    _volume!, item.Inode, input, session, null, CancellationToken.None);
                session.Commit();
                return written;
            });

            AddLog($"拖入覆盖写入成功：{item.Name}（{result.BytesWritten} 字节）");
            TxtStatus.Text = "写入完成";
            LoadDirectory(_path[^1].Inode);
        }
        catch (Exception ex)
        {
            AddLog("拖入覆盖写入失败：" + ex.Message);
            TxtStatus.Text = "写入失败";
            MessageBox.Show(ex.Message, "写入失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ==================================================================
    // 镜像打开
    // ==================================================================

    private async void OnOpenImage(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Filter = "磁盘镜像 (*.img;*.dmg;*.raw;*.bin)|*.img;*.dmg;*.raw;*.bin|所有文件|*.*",
            Title = "打开 APFS 镜像文件",
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await OpenImageAsync(dialog.FileName);
    }

    private async Task OpenImageAsync(string path)
    {
        try
        {
            CloseContainer();

            DeviceEntry entry = new()
            {
                Title = "镜像：" + System.IO.Path.GetFileName(path),
                Subtitle = ApfsDeviceScanner.FormatSize(new FileInfo(path).Length),
                IsImage = true,
                ImagePath = path,
            };

            if (!ApfsDeviceScanner.ProbeMagic(new ImageFileDevice(path)))
            {
                AddLog($"镜像 {path} 首块不是 NXSB，仍尝试打开（可能是带分区表的整盘镜像）");
            }

            await OpenEntryAsync(entry);
        }
        catch (Exception ex)
        {
            AddLog("打开镜像失败：" + ex.Message);
        }
    }

    private static bool IsLikelyImage(string path)
    {
        string extension = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return extension is ".img" or ".dmg" or ".raw" or ".bin" or ".apfs";
    }

    // ==================================================================
    // 写模式 / 崩溃恢复
    // ==================================================================

    private async void OnToggleWriteMode(object sender, RoutedEventArgs e)
    {
        if (ToggleWriteMode.IsChecked == true)
        {
            MessageBoxResult confirm = MessageBox.Show(
                "写模式说明：\n\n" +
                "· 仅允许「等长覆盖写」，不会修改 APFS 元数据，因此卷结构不会被破坏\n" +
                "· 每次写入前强制完整性校验 + 块级撤销日志备份\n" +
                "· 写入后 SHA-256 回读校验，不一致自动回滚\n" +
                "· 加密卷、Fusion 容器、克隆/快照共享块一律拒绝写入\n\n" +
                "仍然开启写模式？",
                "开启写模式",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                ToggleWriteMode.IsChecked = false;
                return;
            }

            _writeMode = true;
            ToggleWriteMode.Content = "写模式：开启";
            AddLog("写模式已开启，撤销日志目录：" + _backupDir);

            if (!IsAdministrator())
            {
                AddLog("当前未提权：物理磁盘将以只读方式打开，仅镜像文件可写");
            }

            BtnImport.IsEnabled = FileList.SelectedItem is FsItem { IsDirectory: false } && _volume is { IsReadable: true };
        }
        else
        {
            _writeMode = false;
            ToggleWriteMode.Content = "写模式：关闭";
            BtnImport.IsEnabled = false;
            AddLog("写模式已关闭");
        }

        // 重新打开当前设备以切换只读/可写句柄。
        if (_currentEntry is not null)
        {
            await OpenEntryAsync(_currentEntry);
        }
    }

    private async Task CheckPendingJournalsAsync()
    {
        IReadOnlyList<JournalInfo> pending = UndoJournal.FindPending(_backupDir);
        if (pending.Count == 0)
        {
            return;
        }

        AddLog($"发现 {pending.Count} 个未完成的写事务（上次可能异常中断）");

        foreach (JournalInfo info in pending)
        {
            int records = UndoJournal.CountRecords(info);
            MessageBoxResult choice = MessageBox.Show(
                $"检测到未完成的写事务：\n\n时间：{info.Manifest.StartedUtc}\n设备：{info.Manifest.DevicePath}\n" +
                $"日志：{System.IO.Path.GetFileName(info.JournalPath)}\n待恢复块数：{records}\n\n" +
                "是否立即回滚到写入前的状态？\n（选择「否」将保留日志，稍后可手动恢复）",
                "异常中断恢复",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (choice != MessageBoxResult.Yes)
            {
                continue;
            }

            try
            {
                await Task.Run(() =>
                {
                    using IBlockDevice device = info.Manifest.DevicePath.StartsWith(@"\\.\", StringComparison.Ordinal)
                        ? new RawDevice(info.Manifest.DevicePath, writable: true)
                        : new ImageFileDevice(info.Manifest.DevicePath, writable: true);

                    UndoJournal.Restore(info, device, null, CancellationToken.None);
                });

                AddLog("已回滚事务：" + System.IO.Path.GetFileName(info.JournalPath));
            }
            catch (Exception ex)
            {
                AddLog("回滚失败：" + ex.Message);
                MessageBox.Show(
                    $"回滚失败：{ex.Message}\n\n日志文件仍然保留：\n{info.JournalPath}",
                    "回滚失败",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }

    // ==================================================================
    // 挂载到 Windows 文件资源管理器（Dokan 盘符）
    // ==================================================================

    private void UpdateMountInfo()
    {
        List<ApfsMountedVolume> all = _mountGroups.SelectMany(g => g.Volumes).ToList();
        if (all.Count == 0)
        {
            TxtMountInfo.Text = "未挂载到资源管理器";
        }
        else
        {
            TxtMountInfo.Text = string.Join("\n", all.Select(v => v.ToString()));
        }

        BtnUnmount.IsEnabled = all.Count > 0;
    }

    private async void OnMountToExplorer(object sender, RoutedEventArgs e)
    {
        if (_currentEntry is null || _container is null)
        {
            MessageBox.Show(
                "请先在左侧选择并打开一个 APFS 分区，或通过「打开镜像…」载入镜像文件，然后再挂载到「此电脑」。",
                "挂载到资源管理器",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        DeviceEntry entry = _currentEntry;
        bool readOnly = !_writeMode;
        bool wasAdmin = IsAdministrator();
        if (!readOnly && !entry.IsImage && !wasAdmin)
        {
            MessageBox.Show(
                "以读写方式挂载物理磁盘需要管理员权限。\n请点击左侧「以管理员重启」，或关闭「写入模式」以只读方式挂载。",
                "权限不足",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // 先释放本程序对镜像/磁盘的占用，挂载会话需要独立打开设备。
        CloseContainer();
        TxtStatus.Text = "正在挂载到文件资源管理器…";
        AddLog($"准备挂载：{entry.Title}（{ (readOnly ? "只读" : "读写") }）");

        ApfsMountOptions options = new()
        {
            ReadOnly = readOnly,
            MountSnapshots = true,
            MountAllVolumes = true,
            BackupDirectory = _backupDir,
            LogDirectory = _logDir,
        };

        ApfsMountResult result = await Task.Run(() => entry.IsImage
            ? ApfsMountManager.MountImage(entry.ImagePath!, options)
            : ApfsMountManager.MountPhysicalDisk(entry.Info!.DiskNumber, options));

        if (result.Status == ApfsMountStatus.DriverMissing)
        {
            MessageBoxResult choice = MessageBox.Show(
                result.Message + "\n\n是否立即安装随附的 Dokan 挂载驱动？（会弹出 UAC 管理员确认）",
                "需要安装挂载驱动",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (choice != MessageBoxResult.Yes)
            {
                AddLog("挂载取消：缺少 Dokan 驱动");
                TxtStatus.Text = "缺少挂载驱动";
                return;
            }

            string installMessage = "驱动安装未完成";
            bool installed = await Task.Run(() => DokanDriver.TryInstall(null, out installMessage));
            MessageBox.Show(installMessage, installed ? "驱动安装成功" : "驱动安装失败",
                MessageBoxButton.OK, installed ? MessageBoxImage.Information : MessageBoxImage.Warning);
            if (!installed)
            {
                AddLog(installMessage);
                return;
            }

            result = await Task.Run(() => entry.IsImage
                ? ApfsMountManager.MountImage(entry.ImagePath!, options)
                : ApfsMountManager.MountPhysicalDisk(entry.Info!.DiskNumber, options));
        }

        if (result.Success && result.Group is not null)
        {
            _mountGroups.Add(result.Group);
            UpdateMountInfo();
            AddLog(result.Message);
            TxtStatus.Text = $"已挂载到 {result.DriveLetter}:";
            if (result.IsReadOnly && !readOnly)
            {
                // 防御：请求读写但只读返回。
                AddLog("提示：该卷以只读方式挂载");
            }

            if (readOnly)
            {
                AddLog("提示：写入模式关闭，当前为只读挂载；打开「写入模式」后可读写挂载");
            }

            return;
        }

        AddLog("挂载失败：" + result.Message);
        TxtStatus.Text = "挂载失败";
        string title = result.Status switch
        {
            ApfsMountStatus.EncryptedLocked => "加密 APFS 卷无法挂载",
            ApfsMountStatus.PermissionDenied => "权限不足",
            ApfsMountStatus.UnsupportedFeature => "不兼容的 APFS 特性",
            ApfsMountStatus.CorruptOrInvalid or ApfsMountStatus.NotApfs => "APFS 分区损坏或无效",
            ApfsMountStatus.DriveLetterInUse or ApfsMountStatus.NoFreeDriveLetter => "盘符不可用",
            _ => "挂载失败",
        };
        MessageBox.Show(result.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void OnUnmountAll(object sender, RoutedEventArgs e)
    {
        if (_mountGroups.Count == 0)
        {
            return;
        }

        List<ApfsMountGroup> groups = _mountGroups.ToList();
        _mountGroups.Clear();
        TxtStatus.Text = "正在卸载挂载盘符并提交写入…";
        List<string> errors = new();
        await Task.Run(() =>
        {
            foreach (ApfsMountGroup group in groups)
            {
                try
                {
                    group.Dispose();
                }
                catch (Exception ex)
                {
                    errors.Add(ex.Message);
                }
            }
        });

        UpdateMountInfo();
        foreach (string error in errors)
        {
            AddLog("卸载时出现异常：" + error);
        }

        AddLog("已卸载全部挂载盘符（未提交的写入已尝试提交）");
        TxtStatus.Text = "已卸载挂载盘符";
    }

    private async void OnInstallDriver(object sender, RoutedEventArgs e)
    {
        if (DokanDriver.IsInstalled)
        {
            MessageBox.Show("Dokan 挂载驱动已安装，可直接使用「挂载到『此电脑』」。",
                "挂载驱动", MessageBoxButton.OK, MessageBoxImage.Information);
            BtnInstallDriver.Content = "挂载驱动：已安装";
            return;
        }

        TxtStatus.Text = "正在安装 Dokan 挂载驱动…";
        string message = "驱动安装未完成";
        bool ok = await Task.Run(() => DokanDriver.TryInstall(null, out message));
        AddLog(message);
        MessageBox.Show(message, ok ? "驱动安装成功" : "驱动安装失败",
            MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        BtnInstallDriver.Content = DokanDriver.IsInstalled ? "挂载驱动：已安装" : "安装/修复挂载驱动";
        TxtStatus.Text = ok ? "驱动安装成功" : "驱动安装失败";
    }

    private void InitializeAutoMount()
    {
        bool driverInstalled = DokanDriver.IsInstalled;
        BtnInstallDriver.Content = driverInstalled ? "挂载驱动：已安装" : "安装/修复挂载驱动";

        bool enabled = false;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\APFS Toolkit");
            object? value = key?.GetValue("AutoMount");
            enabled = value is int i ? i != 0 : value is string s && s == "1";
        }
        catch
        {
        }

        _suppressAutoMount = true;
        ChkAutoMount.IsChecked = enabled;
        _suppressAutoMount = false;

        if (enabled)
        {
            StartAutoMount();
        }
    }

    private void OnAutoMountChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoMount || !IsLoaded)
        {
            return;
        }

        bool enabled = ChkAutoMount.IsChecked == true;
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\APFS Toolkit");
            key.SetValue("AutoMount", enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            AddLog("保存自动挂载设置失败：" + ex.Message);
        }

        if (enabled)
        {
            StartAutoMount();
            if (IsAdministrator())
            {
                Task.Run(() =>
                {
                    bool ok = AutoMountInstaller.TryInstall(out string message);
                    Dispatcher.BeginInvoke(() => AddLog(message));
                });
            }
            else
            {
                AddLog("提示：开机后台自动挂载需要管理员权限，请以管理员身份运行本程序后重新勾选");
            }
        }
        else
        {
            StopAutoMount();
            if (IsAdministrator())
            {
                Task.Run(() =>
                {
                    AutoMountInstaller.TryRemove(out _);
                });
            }
        }
    }

    private void StartAutoMount()
    {
        if (_autoMount is not null)
        {
            return;
        }

        _autoMount = new ApfsAutoMountManager(new ApfsMountOptions
        {
            ReadOnly = false,
            MountSnapshots = true,
            MountAllVolumes = true,
            BackupDirectory = _backupDir,
            LogDirectory = _logDir,
        });
        _autoMount.VolumeMounted += result =>
        {
            if (result.Success && result.Group is not null)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!_mountGroups.Contains(result.Group))
                    {
                        _mountGroups.Add(result.Group);
                        UpdateMountInfo();
                    }
                });
            }
        };
        _autoMount.StatusChanged += message =>
        {
            Dispatcher.BeginInvoke(() => AddLog("自动挂载：" + message));
        };
        _autoMount.Start();
        AddLog("磁盘接入自动挂载已启用（后台每 3 秒扫描一次新接入的 APFS 分区）");
    }

    private void StopAutoMount()
    {
        if (_autoMount is null)
        {
            return;
        }

        _autoMount.Dispose();
        _autoMount = null;
        AddLog("磁盘接入自动挂载已关闭");
    }

    // ==================================================================
    // 基础设施
    // ==================================================================

    private void CloseContainer()
    {
        try
        {
            if (_container is not null)
            {
                _container.Dispose();
                _container = null;
                _device = null;
            }
            else
            {
                _device?.Dispose();
                _device = null;
            }
        }
        catch (Exception ex)
        {
            AddLog("关闭容器时出现异常：" + ex.Message);
        }

        _volume = null;

        _suppressSelection = true;
        VolumeList.ItemsSource = null;
        DeviceList.SelectedItem = null;
        FileList.ItemsSource = null;
        _suppressSelection = false;

        _path.Clear();
        BtnVerify.IsEnabled = false;
        BtnEject.IsEnabled = false;
        BtnUp.IsEnabled = false;
        BtnExport.IsEnabled = false;
        BtnImport.IsEnabled = false;
        TxtPath.Text = "未打开卷";
        TxtItemCount.Text = string.Empty;
        TxtVolumeWarning.Visibility = Visibility.Collapsed;
        UpdateOverview();
    }

    private void AddLog(string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss}  {message}";
        LogList.Items.Add(line);
        if (LogList.Items.Count > 500)
        {
            LogList.Items.RemoveAt(0);
        }

        LogList.ScrollIntoView(line);
        TxtStatus.Text = message.Length > 100 ? message[..100] + "…" : message;
    }

    private static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        StopAutoMount();
        foreach (ApfsMountGroup group in _mountGroups.ToList())
        {
            try
            {
                group.Dispose();
            }
            catch (Exception ex)
            {
                AddLog("关闭时卸载挂载失败：" + ex.Message);
            }
        }

        _mountGroups.Clear();
        CloseContainer();
        base.OnClosed(e);
    }

    public sealed class DeviceEntry
    {
        public string Title { get; init; } = string.Empty;
        public string Subtitle { get; init; } = string.Empty;
        public ApfsDeviceInfo? Info { get; init; }
        public bool IsImage { get; init; }
        public string? ImagePath { get; init; }
    }

    public sealed class VolumeEntry
    {
        public string Title { get; init; } = string.Empty;
        public string Subtitle { get; init; } = string.Empty;
        public required ApfsVolume Volume { get; init; }
    }
}
