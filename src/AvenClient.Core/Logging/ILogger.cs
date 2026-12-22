namespace AvenClient.Core.Logging;

public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
    Critical
}

public sealed class LogEntry
{
    public DateTimeOffset Timestamp { get; init; }
    public LogLevel Level { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? Source { get; init; }
    public string? InstanceId { get; init; }
    public Exception? Exception { get; init; }

    public override string ToString() =>
        $"[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{Level}] {(Source != null ? $"[{Source}] " : string.Empty)}{Message}";
}

public interface ILogger
{
    void Log(LogLevel level, string message, string? source = null, string? instanceId = null, Exception? exception = null);
    void Debug(string message, string? source = null, string? instanceId = null);
    void Info(string message, string? source = null, string? instanceId = null);
    void Warning(string message, string? source = null, string? instanceId = null);
    void Error(string message, string? source = null, string? instanceId = null, Exception? exception = null);
    void Critical(string message, string? source = null, string? instanceId = null, Exception? exception = null);
}

public interface ILogBroker : ILogger
{
    IReadOnlyList<LogEntry> GetRecentEntries(int count = 100);
    IReadOnlyList<LogEntry> GetEntriesSince(DateTimeOffset since);
    event Action<LogEntry>? EntryAdded;
}
