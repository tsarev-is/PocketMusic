namespace PocketMusic.Core.Playback;

/// <summary>
/// Provides playback metadata, track visibility and access to local media.
/// </summary>
public interface IPlaybackCatalogue
{
    bool CanReadFiles { get; }
    IReadOnlySet<long> ExcludedTracks();
    IReadOnlyDictionary<long, PlaybackTrack> GetTracks(IReadOnlyList<long> trackIds);
    bool FileExists(string path);
    Task RescanAsync();
}
