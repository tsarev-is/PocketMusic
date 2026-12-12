namespace PocketMusic.Core.Platform;

/// <summary>
/// The traffic the system counted for the app, its yt-dlp processes and their redirects included.
/// </summary>
public interface ITrafficMeter
{
    /// <summary>
    /// The bytes received and sent since the phone started, or <see langword="null"/> when the system does not count them.
    /// </summary>
    long? TotalBytes { get; }
}
