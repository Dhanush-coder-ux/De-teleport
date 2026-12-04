using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemoteX.Infrastructure.Storage;

namespace RemoteX.Infrastructure.Logging;

/// <summary>
/// Lightweight structured JSONL file logger writing daily diagnostic logs under <c>DataDirectory/logs</c>.
/// </summary>
public sealed class StructuredFileLoggerProvider : ILoggerProvider
{
    private readonly string _logDirectory;
    private readonly Lock _writeLock = new();
    private StreamWriter? _writer;
    private DateOnly _currentLogDate;
    private bool _disposed;

    public StructuredFileLoggerProvider(IOptions<StorageOptions> options)
    {
        string baseDir = string.IsNullOrWhiteSpace(options.Value.DataDirectory)
            ? StorageOptions.GetDefaultDataDirectory()
            : options.Value.DataDirectory;

        _logDirectory = Path.Combine(baseDir, "logs");
        Directory.CreateDirectory(_logDirectory);
    }

    public ILogger CreateLogger(string categoryName) => new StructuredFileLogger(categoryName, this);

    internal void WriteEntry(LogLevel level, string category, EventId eventId, string message, Exception? exception)
    {
        if (_disposed)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var payload = new
        {
            timestampUtc = now.ToString("O"),
            level = level.ToString(),
            category,
            eventId = eventId.Id,
            message,
            exception = exception?.ToString()
        };

        string line = JsonSerializer.Serialize(payload);

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureWriterForDate(DateOnly.FromDateTime(now.UtcDateTime));
                _writer?.WriteLine(line);
                _writer?.Flush();
            }
            catch
            {
                // Avoid recursive logging failures crashing application workflows
            }
        }
    }

    private void EnsureWriterForDate(DateOnly date)
    {
        if (_writer is not null && _currentLogDate == date)
        {
            return;
        }

        _writer?.Dispose();
        _currentLogDate = date;
        string path = Path.Combine(_logDirectory, $"remotex-{date:yyyyMMdd}.jsonl");
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream);
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }

    private sealed class StructuredFileLogger(string category, StructuredFileLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string message = formatter(state, exception);
            provider.WriteEntry(logLevel, category, eventId, message, exception);
        }
    }
}
