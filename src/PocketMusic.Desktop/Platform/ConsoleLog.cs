using Microsoft.Extensions.Logging;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Writes the log to the console, for whoever started the app with <c>--verbose</c>.
/// </summary>
internal sealed class ConsoleLog : ILoggerProvider
{
    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new Category(categoryName[(categoryName.LastIndexOf('.') + 1)..]);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class Category(string name) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {logLevel.ToString()[..4]} {name}: {formatter(state, exception)}{(exception is null ? "" : Environment.NewLine + exception)}");
    }
}
