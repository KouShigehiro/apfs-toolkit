using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Apfs.Mount;

/// <summary>Dokan 内核驱动检测与安装辅助。</summary>
public static class DokanDriver
{
    public const string InstallerFileName = "Dokan_x64.msi";

    /// <summary>检测 Dokan 驱动是否已安装（服务注册表项或驱动文件任一存在）。</summary>
    public static bool IsInstalled
    {
        get
        {
            foreach (string service in new[] { "dokan2", "dokan1", "Dokandriver" })
            {
                try
                {
                    using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                        @"SYSTEM\CurrentControlSet\Services\" + service);
                    if (key is not null)
                    {
                        return true;
                    }
                }
                catch
                {
                    // 忽略注册表访问异常，继续检查文件。
                }
            }

            string systemDrivers = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers");
            if (File.Exists(Path.Combine(systemDrivers, "dokan2.sys")) ||
                File.Exists(Path.Combine(systemDrivers, "dokan1.sys")))
            {
                return true;
            }

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (string dir in new[] { "Dokan", "Dokan Library-2.0", "Dokan Library-2.1", "Dokan Library-2.2", "Dokan Library-2.3" })
            {
                string candidate = Path.Combine(programFiles, dir, "dokan2.sys");
                if (File.Exists(candidate))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>查找随安装包/构建输出分发的 Dokan 驱动 MSI。</summary>
    public static string? FindInstaller()
    {
        List<string> candidates = new()
        {
            Path.Combine(AppContext.BaseDirectory, "drivers", InstallerFileName),
            Path.Combine(AppContext.BaseDirectory, InstallerFileName),
            Path.Combine(Environment.CurrentDirectory, "drivers", InstallerFileName),
            Path.Combine(Environment.CurrentDirectory, "installer", "drivers", InstallerFileName),
        };

        // 开发/源码目录向上查找（bin/Debug/net8.0 -> 仓库根）。
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "installer", "drivers", InstallerFileName));
            dir = dir.Parent;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>静默安装 Dokan 驱动（会触发 UAC 提权提示）。</summary>
    public static bool TryInstall(string? installerPath, out string message)
    {
        string? msi = installerPath ?? FindInstaller();
        if (msi is null)
        {
            message = $"未找到驱动安装包 {InstallerFileName}。请手动从 https://github.com/dokan-dev/dokany/releases 下载安装 Dokan 2.x 驱动。";
            return false;
        }

        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "msiexec.exe",
                Arguments = $"/i \"{msi}\" /qn /norestart",
                UseShellExecute = true,
                Verb = "runas",
            };
            using Process? process = Process.Start(psi);
            if (process is null)
            {
                message = "无法启动 msiexec 安装 Dokan 驱动。";
                return false;
            }

            process.WaitForExit(120_000);
            if (process.HasExited && process.ExitCode == 0 && IsInstalled)
            {
                message = "Dokan 驱动安装成功。";
                return true;
            }

            message = process.HasExited
                ? $"Dokan 驱动安装失败（msiexec 退出码 {process.ExitCode}）。"
                : "Dokan 驱动安装超时，请手动安装后重试。";
            return false;
        }
        catch (Exception ex)
        {
            message = $"安装 Dokan 驱动需要管理员权限或安装失败：{ex.Message}";
            return false;
        }
    }
}
