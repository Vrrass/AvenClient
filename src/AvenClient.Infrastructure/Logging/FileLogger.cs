using System.IO;
using System.IO.Pipes;
using SD = System.IO.Directory;
using AvenClient.Core.Logging;
using AvenClient.Core.Common;

namespace AvenClient.Infrastructure.Logging;

public sealed class FileLogger : ILogBroker, IDisposable
{
    private readonly object _lock = new();
    private readonly List<LogEntry> _entries = new();
    private readonly int _maxEntries;
    private readonly string? _logFilePath;
    private readonly List<NamedPipeServerStream> _connectedClients = new();
    private Task? _pipeListenerTask;
    private bool _disposed;

    public event Action<LogEntry>? EntryAdded;

    public FileLogger(int maxEntries = 10000, string? logFilePath = null)
    {
        _maxEntries = maxEntries;
        _logFilePath = logFilePath;
        if (!string.IsNullOrEmpty(_logFilePath))
        {
            var dir = Path.GetDirectoryName(_logFilePath);
            if (!string.IsNullOrEmpty(dir)) SD.CreateDirectory(dir);
        }
        StartPipeListener();
    }

    public void Log(LogLevel level, string message, string? source = null, string? instanceId = null, Exception? exception = null)
    {
        var entry = new LogEntry
        {
            Timestamp = DateTimeOffset.Now,
            Level = level,
            Message = message,
            Source = source,
            InstanceId = instanceId,
            Exception = exception
        };

        lock (_lock)
        {
            _entries.Add(entry);
            if (_entries.Count > _maxEntries)
                _entries.RemoveRange(0, _entries.Count - _maxEntries);
        }

        AppendToFile(entry);
        EntryAdded?.Invoke(entry);
        BroadcastToPipe(entry);
    }

    public void Debug(string message, string? source = null, string? instanceId = null) =>
        Log(LogLevel.Debug, message, source, instanceId);
    public void Info(string message, string? source = null, string? instanceId = null) =>
        Log(LogLevel.Info, message, source, instanceId);
    public void Warning(string message, string? source = null, string? instanceId = null) =>
        Log(LogLevel.Warning, message, source, instanceId);
    public void Error(string message, string? source = null, string? instanceId = null, Exception? exception = null) =>
        Log(LogLevel.Error, message, source, instanceId, exception);
    public void Critical(string message, string? source = null, string? instanceId = null, Exception? exception = null) =>
        Log(LogLevel.Critical, message, source, instanceId, exception);

    public IReadOnlyList<LogEntry> GetRecentEntries(int count = 100)
    {
        lock (_lock)
        {
            var take = Math.Min(count, _entries.Count);
            return _entries.Skip(_entries.Count - take).ToList();
        }
    }

    public IReadOnlyList<LogEntry> GetEntriesSince(DateTimeOffset since)
    {
        lock (_lock)
        {
            return _entries.Where(e => e.Timestamp >= since).ToList();
        }
    }

    private void AppendToFile(LogEntry entry)
    {
        if (string.IsNullOrEmpty(_logFilePath)) return;
        try
        {
            var line = $"{entry.Timestamp:yyyy-MM-ddTHH:mm:ss.fff}\t{entry.Level}\t{entry.Source ?? "-"}\t{entry.InstanceId ?? "-"}\t{entry.Message}";
            if (entry.Exception != null) line += $"\tException: {entry.Exception}";
            File.AppendAllText(_logFilePath, line + Environment.NewLine);
        }
        catch
        {
            // Logging must never throw
        }
    }

    private void StartPipeListener()
    {
        try
        {
            _pipeListenerTask = Task.Run(async () =>
            {
                while (!_disposed)
                {
                    try
                    {
                        var pipeServer = new NamedPipeServerStream("AvenClientLogPipe", PipeDirection.Out, -1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                        await pipeServer.WaitForConnectionAsync();

                        lock (_lock)
                        {
                            _connectedClients.Add(pipeServer);
                        }

                        _ = Task.Run(() => PumpPipe(pipeServer));
                    }
                    catch (Exception)
                    {
                        await Task.Delay(500);
                    }
                }
            });
        }
        catch
        {
            // Named pipes may not be available; file logging still works
        }
    }

    private CancellationTokenSource _cts = new();
    private CancellationToken ctsToken => _cts.Token;

    private async Task PumpPipe(NamedPipeServerStream pipe)
    {
        try
        {
            using (pipe)
            {
                var writer = new StreamWriter(pipe) { AutoFlush = true };

                var recent = GetRecentEntries(50);
                foreach (var entry in recent)
                {
                    try { await writer.WriteLineAsync(entry.ToString()); } catch { break; }
                }

                while (pipe.IsConnected && !_disposed)
                {
                    await Task.Delay(500);
                    if (ctsToken.IsCancellationRequested) break;
                }
            }
        }
        catch
        {
            // Pipe client disconnected
        }
        finally
        {
            lock (_lock)
            {
                _connectedClients.Remove(pipe);
            }
        }
    }

    private void BroadcastToPipe(LogEntry entry)
    {
        var line = entry.ToString();
        List<NamedPipeServerStream> clientsToRemove = null;

        lock (_lock)
        {
            foreach (var client in _connectedClients)
            {
                try
                {
                    var writer = new StreamWriter(client) { AutoFlush = true };
                    writer.WriteLine(line);
                }
                catch
                {
                    if (clientsToRemove == null) clientsToRemove = new List<NamedPipeServerStream>();
                    clientsToRemove.Add(client);
                }
            }
            if (clientsToRemove != null)
            {
                foreach (var c in clientsToRemove)
                    _connectedClients.Remove(c);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _cts.Dispose(); } catch { }
        List<NamedPipeServerStream> clients;
        lock (_lock)
        {
            clients = _connectedClients.ToList();
            _connectedClients.Clear();
        }
        foreach (var c in clients)
        {
            try { c.Dispose(); } catch { }
        }
        try { _pipeListenerTask?.Wait(2000); } catch { }
    }
}

public sealed class LogViewerClient : IDisposable
{
    private readonly NamedPipeClientStream? _pipe;
    private readonly StreamReader? _reader;
    private bool _disposed;

    public LogViewerClient(string pipeName = "AvenClientLogPipe")
    {
        try
        {
            _pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous);
            _pipe.Connect(2000);
            _reader = new StreamReader(_pipe);
        }
        catch
        {
            _pipe = null;
            _reader = null;
        }
    }

    public bool IsConnected => _pipe != null && _pipe.IsConnected;

    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        if (_reader == null) return null;
        return await _reader.ReadLineAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _reader?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
    }
}
