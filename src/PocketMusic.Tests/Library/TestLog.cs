using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Tests.Library;

/// <summary>
/// One captured log entry.
/// </summary>
/// <param name="Level">
/// Log level.
/// </param>
/// <param name="Message">
/// Formatted message.
/// </param>
/// <param name="Code">
/// Value of the structured property <c>Code</c>, if any.
/// </param>
/// <param name="Path">
/// Value of the structured property <c>Path</c>, if any.
/// </param>
internal sealed record LogEntry(LogLevel Level, string Message, string? Code, string? Path);

/// <summary>
/// Logger factory that keeps every entry for assertions.
/// </summary>
internal sealed class TestLog : ILoggerFactory
{
    public ConcurrentQueue<LogEntry> Entries { get; } = new();

    public ILogger<T> For<T>()
    {
        return new Logger<T>(this);
    }

    public IEnumerable<LogEntry> WithCode(string code)
    {
        return Entries.Where(e => e.Code == code);
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new Capturing(this);
    }

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class Capturing : ILogger
    {
        private readonly TestLog _log;

        public Capturing(TestLog log)
        {
            _log = log;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string? code = null;
            string? path = null;
            if (state is IEnumerable<KeyValuePair<string, object?>> properties)
            {
                foreach (var (key, value) in properties)
                {
                    if (key == "Code")
                    {
                        code = value?.ToString();
                    }
                    else if (key == "Path")
                    {
                        path = value?.ToString();
                    }
                }
            }

            _log.Entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), code, path));
        }
    }
}
