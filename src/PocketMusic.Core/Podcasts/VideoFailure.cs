using PocketMusic.Core.Acquisition;

namespace PocketMusic.Core.Podcasts;

/// <summary>
/// Why YouTube does not give a channel or the audio of a video.
/// </summary>
public enum VideoFailure
{
    /// <summary>
    /// The video or the channel is no longer there.
    /// </summary>
    Gone,
    Private,
    AgeRestricted,
    RegionRestricted,

    /// <summary>
    /// Only for the paying members of the channel.
    /// </summary>
    MembersOnly,

    /// <summary>
    /// The stream runs, or the premiere is only announced.
    /// </summary>
    NotOver,

    /// <summary>
    /// YouTube does not answer this phone now: too many requests, or it asks to prove that it is no robot.
    /// </summary>
    Refused,

    /// <summary>
    /// The channel has no videos.
    /// </summary>
    NoVideos,

    /// <summary>
    /// The answer was not understood.
    /// </summary>
    Unclear,
}

/// <summary>
/// YouTube answered and does not give what was asked for: asking again at once brings nothing.
/// </summary>
/// <param name="reason">
/// The reason.
/// </param>
public sealed class VideoException(VideoFailure reason) : Exception("YouTube does not give the video: " + reason)
{
    public VideoFailure Reason { get; } = reason;

    /// <summary>
    /// Reads the error line of the extractor.
    /// </summary>
    /// <param name="error">
    /// The line, or <see langword="null"/> when there was none.
    /// </param>
    /// <returns>
    /// The refusal of YouTube; an <see cref="IOException"/> when the network failed.
    /// </returns>
    internal static Exception From(string? error)
    {
        if (error is null)
            return new VideoException(VideoFailure.Unclear);
        if (error.Contains("This channel does not have", StringComparison.OrdinalIgnoreCase) || error.Contains("This channel has no", StringComparison.OrdinalIgnoreCase))
            return new VideoException(VideoFailure.NoVideos);
        var (kind, code) = YtDlpProtocol.Classify(error);
        return kind switch
        {
            EngineError.Transient when code != YtDlpProtocol.RateLimited => new IOException("YouTube did not answer."),
            EngineError.InsufficientStorage => new IOException("No space for the extractor.", 28),
            EngineError.Transient or EngineError.Blocked or EngineError.SignInRequired or EngineError.ExpiredLink => new VideoException(VideoFailure.Refused),
            EngineError.AgeRestricted => new VideoException(VideoFailure.AgeRestricted),
            EngineError.RegionRestricted => new VideoException(VideoFailure.RegionRestricted),
            EngineError.Live => new VideoException(VideoFailure.NotOver),
            EngineError.Protected when code == "members" => new VideoException(VideoFailure.MembersOnly),
            EngineError.Unavailable when error.Contains("Private video", StringComparison.OrdinalIgnoreCase) => new VideoException(VideoFailure.Private),
            EngineError.Unavailable when code != "unknown" => new VideoException(VideoFailure.Gone),
            _ => new VideoException(VideoFailure.Unclear),
        };
    }
}
