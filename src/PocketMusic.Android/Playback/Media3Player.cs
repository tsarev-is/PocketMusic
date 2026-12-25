using Android.OS;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using Com.Pocketmusic.Playback;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Texts;
using Uri = Android.Net.Uri;

namespace PocketMusic.Android.Playback;

internal sealed class Media3Player(CrossfadePlayer decks, IReadOnlyList<ReplayGainAudioProcessor> processors, MediaSessionArtwork artwork, Uri placeholder,
    Func<PlaceholderArt, Uri> placeholderUri, Func<string, Uri> mediaUri, IStreamPolicy previews, Func<IRadioStreamPolicy> radio, EpisodeStream episodes,
    Action<string>? previewReceived = null)
    : IPlaybackPlayer, IPreviewPlayer, IRadioPlayer, IEpisodePlayer
{
    private readonly Crossfader _crossfader = new(decks.Deck, FadeCurve.StartLatencyMs);

    public void InvalidateArtwork() => artwork.Invalidate();

    private IExoPlayer Lead => decks.Lead;

    /// <summary>
    /// Carries out the crossfades of the queue; the service steps it on the main thread.
    /// </summary>
    internal Crossfader Crossfader => _crossfader;

    /// <summary>
    /// Raised when the plan of the next transition changes, so the service steps the crossfader again.
    /// </summary>
    internal event Action? TransitionChanged;

    public int CurrentIndex => Lead.MediaItemCount == 0 ? -1 : Lead.CurrentMediaItemIndex;
    public long PositionMs => Lead.CurrentPosition;
    public long? DurationMs => Lead.Duration >= 0 ? Lead.Duration : null;
    public bool IsPlaying => Lead.IsPlaying;
    public bool WantsPlayback => Lead.PlayWhenReady;
    public bool LoudnessAvailable => processors.All(processor => processor.IsAvailable);
    public bool IsCrossfading => _crossfader.IsMixing;
    private const string LyricsOffset = "pocketmusic.lyrics_offset_ms";
    private int _lyricsIndex = -2;
    private long? _lyricsOffset;
    private float _volume = 1;
    private float _transition = 1;
    private float _soft = 1;
    private long _radioGeneration;

    public long? CurrentLyricsOffsetMs
    {
        get
        {
            var index = CurrentIndex;
            if (index == _lyricsIndex) return _lyricsOffset;
            using var item = index < 0 ? null : Lead.CurrentMediaItem;
            using var metadata = item?.MediaMetadata;
            using var extras = metadata?.Extras;
            _lyricsOffset = extras?.GetLong(LyricsOffset);
            _lyricsIndex = index;
            return _lyricsOffset;
        }
    }

    internal void InvalidateLyricsOffset() => _lyricsIndex = -2;

    public void SetTransition(TransitionPlan plan)
    {
        _crossfader.Plan = plan;
        TransitionChanged?.Invoke();
    }

    public void SetWindow(PlaybackWindow window, long positionMs)
    {
        _crossfader.Interrupt();
        InvalidateLyricsOffset();
        if (window.Items.IsEmpty)
        {
            Lead.ClearMediaItems();
            KeepNetworkAwake();
            return;
        }

        var items = Items(window.Items);
        PlaybackMediaItems.Replace(Lead, items, window.CurrentIndex, positionMs);
        Release(items);
        KeepNetworkAwake();
        Lead.Prepare();
    }

    public void AddItems(int index, IReadOnlyList<WindowItem> items)
    {
        InvalidateLyricsOffset();
        var added = Items(items);
        PlaybackMediaItems.Insert(Lead, index, added);
        Release(added);
        KeepNetworkAwake();
    }

    // The player keeps the Java items. Their .NET wrappers go at once: left to the collector, they would make the next collection of the
    // .NET heap wait for a collection of the Java heap.
    private static void Release(MediaItem[] items)
    {
        foreach (var item in items) item.Dispose();
    }

    // A stream keeps the Wi-Fi awake while the screen is off, from the moment it stands ahead until it has played.
    private void KeepNetworkAwake()
    {
        var network = false;
        for (var index = Math.Max(0, Lead.CurrentMediaItemIndex); index < Lead.MediaItemCount && !network; index++)
        {
            using var item = Lead.GetMediaItemAt(index);
            network = item?.MediaId?.StartsWith(PocketMusic.Core.NetworkTracks.NetworkTrackIds.MediaPrefix, StringComparison.Ordinal) == true;
        }

        var mode = network ? C.WakeModeNetwork : C.WakeModeLocal;
        foreach (var player in decks.Players)
            player.SetWakeMode(mode);
    }

    // The same media ID and URI: Media3 swaps the metadata of the item and keeps its stream and position.
    public void UpdateMetadata(int index, WindowItem item)
    {
        if (index < 0 || index >= Lead.MediaItemCount)
            return;
        using var updated = Item(item);
        Lead.ReplaceMediaItem(index, updated);
    }

    public void RemoveItems(int start, int end)
    {
        InvalidateLyricsOffset();
        Lead.RemoveMediaItems(start, end);
        KeepNetworkAwake();
    }

    public void Seek(int index, long positionMs)
    {
        // A skip or a seek during a crossfade ends it: the track that faded out stops, the new one plays at full volume.
        _crossfader.Interrupt();
        Lead.SeekTo(index, positionMs);
    }

    public void Play()
    {
        if (Lead.PlaybackState == BasePlayer.InterfaceConsts.StateIdle && Lead.MediaItemCount > 0)
            Lead.Prepare();
        Lead.Play();
    }

    public void Pause()
    {
        _crossfader.Interrupt();
        Lead.Pause();
    }

    public void SetRepeatOne(bool enabled) => Lead.RepeatMode = enabled
        ? BasePlayer.InterfaceConsts.RepeatModeOne : BasePlayer.InterfaceConsts.RepeatModeOff;

    public void SetPauseAtEnd(bool enabled) => Lead.PauseAtEndOfMediaItems = enabled;
    public void SetVolume(float volume)
    {
        _volume = volume;
        ApplyVolume();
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
        ApplyVolume();
    }

    /// <summary>
    /// Sets the gain of «Мягкая пауза и перемотка».
    /// </summary>
    /// <param name="gain">
    /// 0 for silence, 1 for the volume of the coordinator.
    /// </param>
    internal void SetSoftGain(float gain)
    {
        _soft = Math.Clamp(gain, 0, 1);
        ApplyVolume();
    }

    private void ApplyVolume() => decks.Deck.SetVolume(_volume * _transition * _soft);

    public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains)
    {
        var entries = gains.Where(pair => pair.Value.GainDb != 0).ToArray();
        var ids = entries.Select(pair => pair.Key).ToArray();
        var db = entries.Select(pair => pair.Value.GainDb).ToArray();
        var limit = entries.Select(pair => pair.Value.RequiresLimiter).ToArray();
        // Both players know every gain: the track that fades in keeps its gain when its player becomes the lead.
        foreach (var processor in processors)
            processor.SetGains(ids, db, limit);
    }

    public void PlayPreview(PreviewItem item, long positionMs, bool play)
    {
        _crossfader.Interrupt();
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
        Lead.RepeatMode = BasePlayer.InterfaceConsts.RepeatModeOff;

        // A stream keeps the Wi-Fi awake while the screen is off; the queue sets its own mode when it comes back.
        Lead.SetWakeMode(item.StreamUrl.StartsWith("file:", StringComparison.Ordinal) ? C.WakeModeLocal : C.WakeModeNetwork);
        if (PreviewStreamPolicy.IsBandcamp(item.StreamUrl) || item.StreamUrl.StartsWith("file:", StringComparison.Ordinal))
        {
            // A copy in staging («Послушать новую» of «Нужна проверка») is a local file the default source reads.
            // Bandcamp: the reader of its client behind the outbound boundary, through the default source of the Lead.
            Lead.SetMediaItem(mediaItem, positionMs);
        }
        else
        {
            // The stream is played from the network and never kept: a source of its own, with the headers that the address needs, no cache.
            // Every request it sends (the playlist, its child playlists and segments, each redirect) is checked by the policy first.
            // The first bytes of the preview end a stage of the measurement of its start.
            var reference = item.Ref;
            // Not disposed: the source of the player calls it later.
            var received = previewReceived is null ? null : new Java.Lang.Runnable(() => previewReceived(reference));
            var factory = PreviewSources.Create(previews, item.Headers.ToDictionary(h => h.Key, h => h.Value), received)!;
            if (item.Hls)
            {
                // SoundCloud gives its streams as HLS playlists: the HLS source of Media3 reads the playlist and its segments.
                using var hls = new AndroidX.Media3.ExoPlayer.Hls.HlsMediaSource.Factory(factory);
                Lead.SetMediaSource(hls.CreateMediaSource(mediaItem)!, positionMs);
            }
            else
            {
                using var sourceFactory = new ProgressiveMediaSource.Factory(factory);
                Lead.SetMediaSource(sourceFactory.CreateMediaSource(mediaItem)!, positionMs);
            }
        }
        Lead.Prepare();
        if (play)
            Lead.Play();
    }

    /// <summary>
    /// The item of something that is not a track of the library, for a device that plays it itself.
    /// </summary>
    /// <param name="id">
    /// Its ID.
    /// </param>
    /// <param name="title">
    /// Its title.
    /// </param>
    /// <param name="artist">
    /// Its artist or show.
    /// </param>
    /// <returns>
    /// The item.
    /// </returns>
    public MediaItem OtherItem(string id, string title, string? artist)
    {
        using var metadata = new MediaMetadata.Builder().SetTitle(title)!.SetArtist(artist)!.SetArtworkUri(placeholder)!.SetIsPlayable(Java.Lang.Boolean.True)!
            .SetIsBrowsable(Java.Lang.Boolean.False)!.Build()!;
        return new MediaItem.Builder().SetMediaId(id)!.SetMediaMetadata(metadata)!.Build()!;
    }

    private EpisodeStream.Ticket? _ticket;

    public VideoFailure? EpisodeFailure => _ticket?.Failure;

    public bool HasEpisodeChanged => _ticket?.HasChanged == true;

    /// <summary>
    /// Ends the requests of the open episode, also the search of its address the loader waits for: releasing the player does not end that one.
    /// </summary>
    public void EndEpisodeRequests() => _ticket?.Close();

    // A video asks for its address when the player opens it; the episode of a feed has one.
    private sealed class EpisodeRequests(EpisodeStream.Ticket ticket) : Java.Lang.Object, EpisodeSources.IAddresses
    {
        public string[]? Find(string? refused) => ticket.Find(refused);
        public bool Allows(string? url, bool redirect) => ticket.Allows(url, redirect);
        public long Begin(string? url) => ticket.Begin(url);
        public void Opened(long attempt, bool ok) => ticket.Opened(attempt, ok);
    }

    public static MediaItem EpisodeItem(Episode item, string address)
    {
        using var metadata = new MediaMetadata.Builder().SetTitle(item.Title)!.SetArtist(item.Show)!.Build()!;
        return new MediaItem.Builder().SetMediaId(item.MediaId)!.SetUri(address)!.SetMediaMetadata(metadata)!.Build()!;
    }

    public bool OpenEpisode(Episode episode, long position, bool local)
    {
        _crossfader.Interrupt();
        using var item = EpisodeItem(episode, local ? new System.Uri(episode.FilePath!).AbsoluteUri : episode.Audio.AbsoluteUri);
        if (local)
            Lead.SetMediaItem(item, position);
        else
        {
            _ticket = episodes.Open(episode);
            if (_ticket is null)
                return false;
            var requests = new EpisodeRequests(_ticket);
            using var source = new ProgressiveMediaSource.Factory(episode.Video is null ? RadioSources.Create(requests)! : EpisodeSources.Create(requests)!);
            Lead.SetMediaSource(source.CreateMediaSource(item)!, position);
        }
        Lead.SetWakeMode(local ? C.WakeModeLocal : C.WakeModeNetwork);
        Lead.Prepare();
        Lead.Play();
        return true;
    }

    public void SetSpeed(int tenths) => Lead.PlaybackParameters = new PlaybackParameters(tenths / 10f, 1f);

    public void CloseEpisode()
    {
        _ticket?.Close();
        _ticket = null;
        StopRadio();
        SetSpeed(10);
    }

    public void PlayRadio(RadioStation station, long generation)
    {
        InvalidateLyricsOffset();
        _radioGeneration = generation;
        using var mediaItem = RadioItem(station, null);
        // The stream of the chosen station only, never cached; every request and redirect is asked of this stream's ticket first.
        var factory = RadioSources.Create(radio())!;
        // A failed load is not retried by Media3: the coordinator reconnects through the guard.
        var errors = RadioSources.Errors()!;
        Lead.RepeatMode = BasePlayer.InterfaceConsts.RepeatModeOff;
        Lead.PauseAtEndOfMediaItems = false;
        if (station.Hls)
        {
            using var hls = new AndroidX.Media3.ExoPlayer.Hls.HlsMediaSource.Factory(factory);
            hls.SetLoadErrorHandlingPolicy(errors);
            Lead.SetMediaSource(hls.CreateMediaSource(mediaItem)!);
        }
        else
        {
            using var sourceFactory = new ProgressiveMediaSource.Factory(factory);
            sourceFactory.SetLoadErrorHandlingPolicy(errors);
            Lead.SetMediaSource(sourceFactory.CreateMediaSource(mediaItem)!);
        }

        // A stream keeps the Wi-Fi awake while the screen is off.
        Lead.SetWakeMode(C.WakeModeNetwork);
        Lead.Prepare();
        Lead.Play();
    }

    public void StopRadio()
    {
        Lead.Stop();
        Lead.ClearMediaItems();
        Lead.SetWakeMode(C.WakeModeLocal);
    }

    // The same media ID and URI: the session shows the song of the stream, the stream itself goes on.
    public void ShowRadioTitle(RadioStation station, IcyTitle? title)
    {
        if (Lead.MediaItemCount == 0)
            return;
        using var item = RadioItem(station, title);
        Lead.ReplaceMediaItem(0, item);
    }

    // The lock screen and the notification: the station, and under it the song of the stream or «В эфире».
    private MediaItem RadioItem(RadioStation station, IcyTitle? title)
    {
        // The number of the stream travels with the item: a song announced by an older stream is told apart.
        using var extras = new Bundle();
        extras.PutLong(PlaybackObserver.RadioGeneration, _radioGeneration);
        using var metadata = new MediaMetadata.Builder()
            .SetTitle(station.Name)!
            .SetArtist(title?.Display ?? RadioTexts.OnAir)!
            .SetStation(station.Name)!
            .SetExtras(extras)!
            .SetArtworkUri(placeholder)!
            .SetIsPlayable(Java.Lang.Boolean.True)!
            .SetIsBrowsable(Java.Lang.Boolean.False)!
            .Build()!;
        using var live = new MediaItem.LiveConfiguration.Builder().Build()!;
        return new MediaItem.Builder()
            .SetMediaId(station.MediaId)!
            .SetUri(station.StreamUrl)!
            .SetLiveConfiguration(live)!
            .SetMediaMetadata(metadata)!
            .Build()!;
    }

    public MediaItem[] Items(IEnumerable<WindowItem> items) => items.Select(Item).ToArray();

    public MediaItem Item(WindowItem item)
    {
        var track = item.Track;
        using var extras = new Bundle();
        extras.PutLong(ReplayGainAudioProcessor.Entry, item.Entry.EntryId);
        extras.PutLong(LyricsOffset, track.LyricsOffsetMs);
        var choice = artwork.For(track);
        using var thumbnail = choice.ThumbnailPath is { } path ? FileUri(path) : null;
        using var description = new MediaMetadata.Builder();
        // The cover thumbnail, or the placeholder picture of the album while there is none (the lock screen never shows an empty cover).
        using var metadata = description
            .SetTitle(track.Title)!
            .SetArtist(track.Artist)!
            .SetAlbumTitle(track.Album)!
            .SetArtworkUri(thumbnail ?? placeholderUri(choice.Placeholder))!
            .SetIsPlayable(Java.Lang.Boolean.True)!
            .SetIsBrowsable(Java.Lang.Boolean.False)!
            .SetExtras(extras)!
            .Build()!;
        // A track outside the collection has its stable ID and no address: the source of the player finds the stream.
        using var address = track.NetworkId is null ? mediaUri(track.Path!) : Uri.Parse(track.Path);
        using var builder = new MediaItem.Builder();
        return builder
            .SetMediaId(track.NetworkId is { } id ? NetworkTrackIds.MediaPrefix + id : track.TrackId.ToString(System.Globalization.CultureInfo.InvariantCulture))!
            .SetUri(address)!
            .SetMediaMetadata(metadata)!
            .Build()!;
    }

    private static Uri FileUri(string path)
    {
        using var file = new Java.IO.File(path);
        return Uri.FromFile(file)!;
    }
}
