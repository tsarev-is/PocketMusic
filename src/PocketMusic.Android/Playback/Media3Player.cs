using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using Com.Pocketmusic.Playback;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Playback;
using Uri = Android.Net.Uri;

namespace PocketMusic.Android.Playback;

internal sealed class Media3Player(IExoPlayer player, ReplayGainAudioProcessor gain,
    ThumbnailCache artwork, Uri placeholder, Func<string, Uri> mediaUri, IStreamPolicy previews) : IPlaybackPlayer, IPreviewPlayer
{
    private readonly Dictionary<string, (Uri? Uri, long RetryAt)> _artworkUris = new(StringComparer.Ordinal);

    private long _artworkGeneration = artwork.Generation;

    public void InvalidateArtwork() => _artworkUris.Clear();

    public int CurrentIndex => player.MediaItemCount == 0 ? -1 : player.CurrentMediaItemIndex;
    public long PositionMs => player.CurrentPosition;
    public long? DurationMs => player.Duration >= 0 ? player.Duration : null;
    public bool IsPlaying => player.IsPlaying;
    public bool WantsPlayback => player.PlayWhenReady;
    public bool LoudnessAvailable => gain.IsAvailable;

    public void SetWindow(PlaybackWindow window, long positionMs)
    {
        if (window.Items.IsEmpty)
        {
            player.ClearMediaItems();
            return;
        }

        PlaybackMediaItems.Replace(player, Items(window.Items), window.CurrentIndex, positionMs);
        player.Prepare();
    }

    public void AddItems(int index, IReadOnlyList<WindowItem> items) => PlaybackMediaItems.Insert(player, index, Items(items));
    public void RemoveItems(int start, int end) => player.RemoveMediaItems(start, end);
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
    public void SetVolume(float volume) => player.Volume = volume;

    public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains)
    {
        var entries = gains.Where(pair => pair.Value.GainDb != 0).ToArray();
        gain.SetGains(entries.Select(pair => pair.Key).ToArray(),
            entries.Select(pair => pair.Value.GainDb).ToArray(), entries.Select(pair => pair.Value.RequiresLimiter).ToArray());
    }

    public void PlayPreview(PreviewItem item, long positionMs)
    {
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
        if (PreviewStreamPolicy.IsBandcamp(item.StreamUrl))
        {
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
        player.Play();
    }

    public MediaItem[] Items(IEnumerable<WindowItem> items) => items.Select(Item).ToArray();

    public MediaItem Item(WindowItem item)
    {
        var track = item.Track;
        using var extras = new Bundle();
        extras.PutLong(ReplayGainAudioProcessor.Entry, item.Entry.EntryId);
        using var metadata = new MediaMetadata.Builder()
            .SetTitle(track.Title)!
            .SetArtist(track.Artist)!
            .SetAlbumTitle(track.Album)!
            .SetArtworkUri(ArtworkUri(track.ArtworkHash))!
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

    private Uri ArtworkUri(string? hash)
    {
        if (hash is null)
            return placeholder;
        var generation = artwork.Generation;
        if (_artworkGeneration != generation)
        {
            _artworkGeneration = generation;
            InvalidateArtwork();
        }
        var now = SystemClock.ElapsedRealtime();
        if (_artworkUris.TryGetValue(hash, out var cached) && (cached.Uri is not null || now < cached.RetryAt))
            return cached.Uri ?? placeholder;

        var path = artwork.GetPath(hash, ThumbnailSizes.Small);
        if (!File.Exists(path))
        {
            // A thumbnail may still be rendering. Share the placeholder across the batch and retry later.
            _artworkUris[hash] = (null, now + 1000);
            return placeholder;
        }

        using var file = new Java.IO.File(path);
        var uri = Uri.FromFile(file)!;
        _artworkUris[hash] = (uri, 0);
        return uri;
    }
}
