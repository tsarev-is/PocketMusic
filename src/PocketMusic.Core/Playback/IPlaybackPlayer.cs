namespace PocketMusic.Core.Playback;

/// <summary>
/// The platform player controlled by the playback coordinator on its application thread.
/// </summary>
public interface IPlaybackPlayer
{
    int CurrentIndex { get; }
    long PositionMs { get; }
    long? DurationMs { get; }
    bool IsPlaying { get; }
    bool WantsPlayback { get; }
    bool LoudnessAvailable { get; }
    /// <summary>
    /// The lyric offset on the active platform media item, when available.
    /// </summary>
    long? CurrentLyricsOffsetMs => null;
    void SetWindow(PlaybackWindow window, long positionMs);
    void AddItems(int index, IReadOnlyList<WindowItem> items);
    void RemoveItems(int start, int end);
    void Seek(int index, long positionMs);
    void Play();
    void Pause();
    void SetRepeatOne(bool enabled);
    void SetPauseAtEnd(bool enabled);
    void SetVolume(float volume);
    void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains);

    /// <summary>
    /// Replaces the title, artist and artwork shown for an item (lock screen, notification) without touching its stream or position.
    /// </summary>
    /// <param name="index">
    /// Index of the item in the player.
    /// </param>
    /// <param name="item">
    /// The same entry and file with fresh metadata.
    /// </param>
    void UpdateMetadata(int index, WindowItem item)
    {
    }
}
