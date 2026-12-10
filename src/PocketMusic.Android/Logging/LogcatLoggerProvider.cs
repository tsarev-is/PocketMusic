using Microsoft.Extensions.Logging;
using PocketMusic.Core.Diagnostics;

namespace PocketMusic.Android.Logging;

/// <summary>
/// Sends <see cref="ILogger"/> output to logcat under the <see cref="LogcatLogger.Tag"/> tag.
/// </summary>
internal sealed class LogcatLoggerProvider(DiagnosticPrivacy privacy) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName)
    {
        return new LogcatLogger(categoryName, privacy);
    }

    public void Dispose()
    {
    }
}
