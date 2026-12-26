using System.Text;
using System.Text.Json;

namespace Apfs.Core.Safety;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error,
}

/// <summary>一条操作日志。</summary>
public sealed record LogEntry(DateTime TimestampUtc, LogLevel Level, string Category, string Message, string? Data)
{
    public override string ToString()
    {
        string level = Level switch
        {
            LogLevel.Debug => "DEBUG",
            LogLevel.Info => "INFO",
            LogLevel.Warn => "WARN",
            LogLevel.Error => "ERROR",
            _ => "INFO",
        };

        string suffix = string.IsNullOrEmpty(Data) ? string.Empty : $" | {Data}";
        return $"{TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} [{level}] [{Category}] {Message}{suffix}";
    }
}

/// <summary>
/// 操作日志：每次写操作前先落盘，再执行动作，最后追加结果。
///
/// 为什么用 JSONL 而不是单个 JSON 数组：追加写只需 O(1) 且崩溃时最后一行
/// 截断不影响前面所有记录的可解析性，取证价值最高。
/// </summary>
public sealed class OperationLog : IDisposable
{
    private readonly FileStream _stream;
    private readonly StreamWriter _writer;
    private readonly object _gate = new();
    private bool _disposed;

    public OperationLog(string directory, string sessionName)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("日志目录不能为空", nameof(directory));
        }

        Directory.CreateDirectory(directory);
        FilePath = Path.Combine(directory, $"apfs_{sessionName}_{DateTime.Now:yyyyMMdd_HHmmss}.jsonl");
        _stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(_stream, new UTF8Encoding(false));

        Info("Session", "日志会话开始", new { sessionName, path = FilePath });
    }

    public string FilePath { get; }

    public event Action<LogEntry>? EntryWritten;

    public void Debug(string category, string message, object? data = null) => Write(LogLevel.Debug, category, message, data);

    public void Info(string category, string message, object? data = null) => Write(LogLevel.Info, category, message, data);

    public void Warn(string category, string message, object? data = null) => Write(LogLevel.Warn, category, message, data);

    public void Error(string category, string message, object? data = null) => Write(LogLevel.Error, category, message, data);

    public void Write(LogLevel level, string category, string message, object? data = null)
    {
        string? dataJson = null;
        if (data is not null)
        {
            try
            {
                dataJson = JsonSerializer.Serialize(data);
            }
            catch (NotSupportedException)
            {
                dataJson = data.ToString();
            }
        }

        LogEntry entry = new(DateTime.UtcNow, level, category, message, dataJson);

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                string json = JsonSerializer.Serialize(new
                {
                    ts = entry.TimestampUtc.ToString("O"),
                    level = entry.Level.ToString(),
                    cat = entry.Category,
                    msg = entry.Message,
                    data = entry.Data,
                });

                // 先落盘再返回：写操作日志必须能在断电后恢复现场。
                _writer.WriteLine(json);
                _writer.Flush();
                _stream.Flush(flushToDisk: true);
            }
            catch (IOException)
            {
                // 日志失败不能阻断正常业务流程，否则用户会误以为磁盘损坏。
            }
        }

        try
        {
            EntryWritten?.Invoke(entry);
        }
        catch
        {
            // 界面订阅者异常不影响日志主流程。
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
            try
            {
                _writer.WriteLine(JsonSerializer.Serialize(new
                {
                    ts = DateTime.UtcNow.ToString("O"),
                    level = "Info",
                    cat = "Session",
                    msg = "日志会话结束",
                    data = (string?)null,
                }));
                _writer.Flush();
            }
            finally
            {
                _writer.Dispose();
            }
        }
    }
}
