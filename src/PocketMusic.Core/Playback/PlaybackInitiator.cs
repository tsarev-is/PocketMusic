namespace PocketMusic.Core.Playback;

/// <summary>
/// Whether a queue entry was chosen specifically by the owner or queued automatically from its context.
/// </summary>
public enum PlaybackInitiator
{
    /// <summary>
    /// Automatically queued as part of a context or advance.
    /// </summary>
    Auto,

    /// <summary>
    /// Explicitly chosen by the owner (tap, Play Next, Add to End, JumpTo, Continue).
    /// </summary>
    User,
}

/// <summary>
/// Database conversions for <see cref="PlaybackInitiator"/>.
/// </summary>
public static class PlaybackInitiatorCodes
{
    /// <summary>
    /// Converts <paramref name="initiator"/> to its database string.
    /// </summary>
    /// <param name="initiator">
    /// Initiator value.
    /// </param>
    /// <returns>
    /// <c>user</c> or <c>auto</c>.
    /// </returns>
    public static string ToCode(this PlaybackInitiator initiator) => initiator switch
    {
        PlaybackInitiator.User => "user",
        PlaybackInitiator.Auto => "auto",
        _ => throw new ArgumentOutOfRangeException(nameof(initiator)),
    };

    /// <summary>
    /// Parses a database initiator string.
    /// </summary>
    /// <param name="code">
    /// Database value.
    /// </param>
    /// <returns>
    /// Parsed initiator.
    /// </returns>
    public static PlaybackInitiator Parse(string? code) => code switch
    {
        "user" => PlaybackInitiator.User,
        _ => PlaybackInitiator.Auto,
    };
}
