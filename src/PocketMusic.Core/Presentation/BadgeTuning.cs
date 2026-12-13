namespace PocketMusic.Core.Presentation;

/// <summary>
/// Defines the minimum preferred lossy bitrates in kilobits per second.
/// </summary>
public static class BadgeTuning
{
    /// <summary>
    /// Minimum bitrate at which an MP3 or AAC track omits the format badge.
    /// </summary>
    public const int PreferredMp3AacKbps = 256;

    /// <summary>
    /// Minimum bitrate at which an Opus track omits the format badge.
    /// </summary>
    public const int PreferredOpusKbps = 128;
}
