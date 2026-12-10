using Microsoft.Extensions.Logging;
using PocketMusic.Core.Diagnostics;

namespace PocketMusic.Android.Logging;

/// <summary>
/// One logger category written to logcat: <c>adb logcat -s PocketMusic</c>.
/// </summary>
internal sealed class LogcatLogger : ILogger
{
    /// <summary>
    /// logcat tag of every message of the app.
    /// </summary>
    public const string Tag = "PocketMusic";

    private readonly string _category;
    private readonly DiagnosticPrivacy _privacy;

    public LogcatLogger(string categoryName, DiagnosticPrivacy privacy)
    {
        _privacy = privacy;
        var lastDot = categoryName.LastIndexOf('.');
        _category = lastDot >= 0 ? categoryName[(lastDot + 1)..] : categoryName;
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
    {
        return null;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return logLevel != LogLevel.None;
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

#if DEBUG
        var message = formatter(state, exception);
        if (exception is not null) message += $"{System.Environment.NewLine}{exception}";
        message = LogRedactor.Capture(state, message, _privacy).Message;
#else
        var message = LogRedactor.ForLogcat(state, formatter(state, exception), exception, _privacy);
#endif
        global::Android.Util.Log.WriteLine(ToPriority(logLevel), Tag, $"[{_category}] {message}");
    }

    private static global::Android.Util.LogPriority ToPriority(LogLevel logLevel)
    {
        return logLevel switch
        {
            LogLevel.Trace => global::Android.Util.LogPriority.Verbose,
            LogLevel.Debug => global::Android.Util.LogPriority.Debug,
            LogLevel.Information => global::Android.Util.LogPriority.Info,
            LogLevel.Warning => global::Android.Util.LogPriority.Warn,
            LogLevel.Error => global::Android.Util.LogPriority.Error,
            _ => global::Android.Util.LogPriority.Assert,
        };
    }
}
