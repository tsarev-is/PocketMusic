using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Library;

/// <summary>
/// Receives files that appeared in <c>Inbox/</c>; the publication takes them from here.
/// </summary>
public interface IInboxSink
{
    /// <summary>
    /// Reports a file written or moved into <c>Inbox/</c>.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    void OnInboxFile(string path);
}

/// <summary>
/// Default until data safety provides the Inbox stability tracker: the file is logged and waits in <c>Inbox/</c>.
/// </summary>
public sealed class LoggingInboxSink : IInboxSink
{
    private readonly ILogger<LoggingInboxSink> _logger;

    public LoggingInboxSink(ILogger<LoggingInboxSink> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public void OnInboxFile(string path)
    {
        _logger.LogInformation("{Code} Inbox file waits for the publication: {Path}", LibraryCodes.InboxWaiting, path);
    }
}
