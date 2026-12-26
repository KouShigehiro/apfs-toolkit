using System.IO;
using System.Windows;
using Apfs.Mount;

namespace Apfs.App;

public partial class App : Application
{
    private ApfsAutoMountManager? _daemonAutoMount;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 全局兜底：未处理异常不静默退出，避免用户误以为磁盘操作已完成。
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"发生未处理的异常：\n{args.Exception.Message}\n\n程序将保持在当前状态，请记录日志后重试。",
                "APFS Toolkit",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        if (e.Args.Any(a => string.Equals(a, "--automount", StringComparison.OrdinalIgnoreCase)))
        {
            // 无界面自动挂载守护：由计划任务/开机启动在后台运行，监听新接入的 APFS 磁盘。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ApfsToolkit");
            _daemonAutoMount = new ApfsAutoMountManager(new ApfsMountOptions
            {
                ReadOnly = false,
                MountSnapshots = true,
                BackupDirectory = Path.Combine(root, "backup"),
                LogDirectory = Path.Combine(root, "logs"),
            });
            _daemonAutoMount.Start();
            Exit += (_, _) =>
            {
                try
                {
                    _daemonAutoMount?.Dispose();
                }
                catch
                {
                }
            };
            return;
        }

        MainWindow window = new();
        MainWindow = window;
        window.Show();
    }
}
