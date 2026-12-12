using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using Com.Pocketmusic.Playback;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using Uri = Android.Net.Uri;

namespace PocketMusic.Android.Playback;

internal sealed class Media3Player(IExoPlayer player, ReplayGainAudioProcessor gain, MediaSessionArtwork artwork, Uri placeholder,
    Func<PlaceholderArt, Uri> placeholderUri, Func<string, Uri> mediaUri, IStreamPolicy previews) : IPlaybackPlayer, IPreviewPlayer
{
    public void InvalidateArtwork() => artwork.Invalidate();

    public int CurrentIndex => player.MediaItemCount == 0 ? -1 : player.CurrentMediaItemIndex;
    public long PositionMs => player.CurrentPosition;
    public long? DurationMs => player.Duration >= 0 ? player.Duration : null;
    public bool IsPlaying => player.IsPlaying;
    public bool WantsPlayback => player.PlayWhenReady;
    public bool LoudnessAvailable => gain.IsAvailable;
    private const string LyricsOffset = "pocketmusic.lyrics_offset_ms";
    private int _lyricsIndex = -2;
    private long? _lyricsOffset;
    private float _volume = 1;
    private float _transition = 1;

    public long? CurrentLyricsOffsetMs
    {
        get
        {
            var index = CurrentIndex;
            if (index == _lyricsIndex) return _lyricsOffset;
            using var item = index < 0 ? null : player.CurrentMediaItem;
            using var metadata = item?.MediaMetadata;
            using var extras = metadata?.Extras;
            _lyricsOffset = extras?.GetLong(LyricsOffset);
            _lyricsIndex = index;
            return _lyricsOffset;
        }
    }

    internal void InvalidateLyricsOffset() => _lyricsIndex = -2;

    public void SetWindow(PlaybackWindow window, long positionMs)
    {
        InvalidateLyricsOffset();
        if (window.Items.IsEmpty)
        {
            player.ClearMediaItems();
            return;
        }

        PlaybackMediaItems.Replace(player, Items(window.Items), window.CurrentIndex, positionMs);
        player.Prepare();
    }

    public void AddItems(int index, IReadOnlyList<WindowItem> items)
    {
        InvalidateLyricsOffset();
        PlaybackMediaItems.Insert(player, index, Items(items));
    }

    // The same media ID and URI: Media3 swaps the metadata of the item and keeps its stream and position.
    public void UpdateMetadata(int index, WindowItem item)
    {
        if (index >= 0 && index < player.MediaItemCount)
            player.ReplaceMediaItem(index, Item(item));
    }

    public void RemoveItems(int start, int end)
    {
        InvalidateLyricsOffset();
        player.RemoveMediaItems(start, end);
    }
    public void Seek(int index, long positionMs) => player.SeekTo(index, positionMs);

    public void Play()
    {
        if (player.PlaybackState == BasePlayer.InterfaceConsts.StateIdle && player.MediaItemCount > 0)
            player.Prepare();
        player.Play();
    }

    public void Pause() => player.Pause();
    public void SetRepeatOne(bool enabled) => player.RepeatMode = enabled
        ? BasePlayer.InterfaceConsts.RepeatModeOne : BasePlayer.InterfaceConsts.RepeatModeOff;

    public void SetPauseAtEnd(bool enabled) => player.PauseAtEndOfMediaItems = enabled;
    public void SetVolume(float volume)
    {
        _volume = volume;
        player.Volume = _volume * _transition;
    }

    /// <summary>
    /// Fades the output for a switch of the equalizer: the volume of the coordinator times this gain.
    /// </summary>
    /// <param name="gain">
    /// 0 for silence, 1 for the volume of the coordinator.
    /// </param>
    internal void SetTransitionGain(float gain)
    {
        _transition = Math.Clamp(gain, 0, 1);
        player.Volume = _volume * _transition;
    }

    public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains)
    {
        var entries = gains.Where(pair => pair.Value.GainDb != 0).ToArray();
        gain.SetGains(entries.Select(pair => pair.Key).ToArray(),
            entries.Select(pair => pair.Value.GainDb).ToArray(), entries.Select(pair => pair.Value.RequiresLimiter).ToArray());
    }

    public void PlayPreview(PreviewItem item, long positionMs, bool play)
    {
        InvalidateLyricsOffset();
        using var metadata = new MediaMetadata.Builder()
            .SetTitle(item.Title)!
            .SetArtist(item.Artist)!
            .SetArtworkUri(placeholder)!
            .SetIsPlayable(Java.Lang.Boolean.True)!
            .SetIsBrowsable(Java.Lang.Boolean.False)!
            .Build()!;
        using var mediaItem = new MediaItem.Builder()
            .SetMediaId("preview:" + item.Ref)!
            .SetUri(item.StreamUrl)!
            .SetMediaMetadata(metadata)!
            .Build()!;
        player.RepeatMode = BasePlayer.InterfaceConsts.RepeatModeOff;
        if (PreviewStreamPolicy.IsBandcamp(item.StreamUrl) || item.StreamUrl.StartsWith("file:", StringComparison.Ordinal))
        {
            // A copy in staging («Послушать новую» of «Нужна проверка») is a local file the default source reads.
            // Bandcamp: the reader of its client behind the outbound boundary, through the default source of the player.
            player.SetMediaItem(mediaItem, positionMs);
        }
        else
        {
            // The stream is played from the network and never kept: a source of its own, with the headers that the address needs, no cache.
            // Every request it sends (the playlist, its child playlists and segments, each redirect) is checked by the policy first.
            var factory = PreviewSources.Create(previews, item.Headers.ToDictionary(h => h.Key, h => h.Value))!;
            if (item.Hls)
            {
                // SoundCloud gives its streams as HLS playlists: the HLS source of Media3 reads the playlist and its segments.
                using var hls = new AndroidX.Media3.ExoPlayer.Hls.HlsMediaSource.Factory(factory);
                player.SetMediaSource(hls.CreateMediaSource(mediaItem)!, positionMs);
            }
            else
            {
                using var sourceFactory = new ProgressiveMediaSource.Factory(factory);
                player.SetMediaSource(sourceFactory.CreateMediaSource(mediaItem)!, positionMs);
            }
        }
        player.Prepare();
        if (play)
            player.Play();
    }

    public MediaItem[] Items(IEnumerable<WindowItem> items) => items.Select(Item).ToArray();

    public MediaItem Item(WindowItem item)
    {
        var track = item.Track;
        using var extras = new Bundle();
        extras.PutLong(ReplayGainAudioProcessor.Entry, item.Entry.EntryId);
        extras.PutLong(LyricsOffset, track.LyricsOffsetMs);
        using var metadata = new MediaMetadata.Builder()
            .SetTitle(track.Title)!
            .SetArtist(track.Artist)!
            .SetAlbumTitle(track.Album)!
            .SetArtworkUri(ArtworkUri(track))!
            .SetIsPlayable(Java.Lang.Boolean.True)!
            .SetIsBrowsable(Java.Lang.Boolean.False)!
            .SetExtras(extras)!
            .Build()!;
        return new MediaItem.Builder()
            .SetMediaId(track.TrackId.ToString(System.Globalization.CultureInfo.InvariantCulture))!
            .SetUri(mediaUri(track.Path!))!
            .SetMediaMetadata(metadata)!
            .Build()!;
    }

    // The cover thumbnail, or the placeholder picture of the album while there is none (the lock screen never shows an empty cover).
    private Uri ArtworkUri(PlaybackTrack track)
    {
        var choice = artwork.For(track);
        if (choice.ThumbnailPath is not { } path)
            return placeholderUri(choice.Placeholder);
        using var file = new Java.IO.File(path);
        return Uri.FromFile(file)!;
    }
}
