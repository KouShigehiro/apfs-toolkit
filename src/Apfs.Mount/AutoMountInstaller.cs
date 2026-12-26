using System.Diagnostics;

namespace Apfs.Mount;

/// <summary>通过 Windows 计划任务注册/移除开机后台自动挂载守护进程。</summary>
public static class AutoMountInstaller
{
    public const string TaskName = "APFSToolkitAutoMount";

    public static bool TryInstall(out string message)
    {
        string exe = Environment.ProcessPath ?? string.Empty;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            message = "无法确定当前程序路径，无法注册开机自动挂载任务";
            return false;
        }

        string arguments =
            $"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\" --automount\" /SC ONLOGON /RL HIGHEST /F";
        return RunSchtasks(arguments, out message, $"已注册开机自动挂载任务「{TaskName}」");
    }

    public static bool TryRemove(out string message)
    {
        return RunSchtasks($"/Delete /TN \"{TaskName}\" /F", out message, $"已移除开机自动挂载任务「{TaskName}」");
    }

    private static bool RunSchtasks(string arguments, out string message, string successMessage)
    {
        try
        {
            ProcessStartInfo psi = new()
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using Process? process = Process.Start(psi);
            if (process is null)
            {
                message = "无法启动 schtasks.exe";
                return false;
            }

            process.WaitForExit(15_000);
            if (process.HasExited && process.ExitCode == 0)
            {
                message = successMessage;
                return true;
            }

            string error = process.StandardError.ReadToEnd();
            message = $"计划任务配置失败（退出码 {(process.HasExited ? process.ExitCode : -1)}）：{error.Trim()}";
            return false;
        }
        catch (Exception ex)
        {
            message = $"计划任务配置失败：{ex.Message}";
            return false;
        }
    }
}
