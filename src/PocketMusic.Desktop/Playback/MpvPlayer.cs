using System.Diagnostics.CodeAnalysis;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// The player of the queue over two decks: the second one holds the next track during a crossfade. Previews, stations and episodes
/// play on the leading deck.
/// </summary>
internal sealed class MpvPlayer : IPlaybackPlayer, IPreviewPlayer, IRadioPlayer, IEpisodePlayer
{
    private readonly MpvDeck[] _decks;
    private readonly IStreamOpener _streams;
    private float _volume = 1;
    private float _soft = 1;
    private float _owner = 1;

    /// <summary>
    /// Creates the player.
    /// </summary>
    /// <param name="first">
    /// The deck that leads first.
    /// </param>
    /// <param name="second">
    /// The other deck.
    /// </param>
    /// <param name="streams">
    /// Opens the streams of the network under their permissions.
    /// </param>
    public MpvPlayer(MpvDeck first, MpvDeck second, IStreamOpener streams)
    {
        _decks = [first, second];
        _streams = streams;
        Deck = new(first, second);
        Crossfader = new(Deck, FadeCurve.StartLatencyMs);
    }

    /// <summary>
    /// Raised when the plan of the next transition changed.
    /// </summary>
    public event Action? TransitionChanged;

    /// <summary>
    /// The two decks as one.
    /// </summary>
    public CrossfadeDeck Deck { get; }

    /// <summary>
    /// The crossfade between them.
    /// </summary>
    public Crossfader Crossfader { get; }

    /// <summary>
    /// The deck the queue plays on.
    /// </summary>
    public MpvDeck Lead => _decks[Deck.LeadIndex];

    /// <summary>
    /// The decks in their order.
    /// </summary>
    public IReadOnlyList<MpvDeck> Decks => _decks;

    /// <inheritdoc />
    public int CurrentIndex => Lead.ItemCount == 0 ? -1 : Lead.CurrentIndex;

    /// <inheritdoc />
    public long PositionMs => Lead.PositionMs;

    /// <inheritdoc />
    public long? DurationMs => Lead.DurationMs;

    /// <inheritdoc />
    public bool IsPlaying => Lead.IsPlaying;

    /// <inheritdoc />
    public bool WantsPlayback => Lead.PlayWhenReady;

    /// <inheritdoc />
    public bool LoudnessAvailable => true;

    /// <inheritdoc />
    public bool IsCrossfading => Crossfader.IsMixing;

    /// <inheritdoc />
    public long? CurrentLyricsOffsetMs => Lead.Current?.LyricsOffsetMs;

    /// <summary>
    /// The volume the owner chose, from 0 to 1.
    /// </summary>
    public float OwnerVolume
    {
        get => _owner;
        set
        {
            _owner = Math.Clamp(value, 0, 1);
            ApplyVolume();
        }
    }

    /// <inheritdoc />
    public void SetTransition(TransitionPlan plan)
    {
        Crossfader.Plan = plan;
        TransitionChanged?.Invoke();
    }

    /// <inheritdoc />
    public void SetWindow(PlaybackWindow window, long positionMs)
    {
        Crossfader.Interrupt();
        if (window.Items.IsEmpty)
            Lead.StopAndClear();
        else
            Lead.SetItems(window.Items.Select(Item), window.CurrentIndex, positionMs);
    }

    /// <inheritdoc />
    public void AddItems(int index, IReadOnlyList<WindowItem> items) => Lead.Insert(index, [.. items.Select(Item)]);

    /// <inheritdoc />
    public void RemoveItems(int start, int end) => Lead.RemoveItems(start, end);

    /// <inheritdoc />
    public void UpdateMetadata(int index, WindowItem item) => Lead.Update(index, Item(item));

    /// <inheritdoc />
    public void Seek(int index, long positionMs)
    {
        // A skip or a seek during a crossfade ends it: the track that faded out stops, the new one plays at full volume.
        Crossfader.Interrupt();
        Lead.Seek(index, positionMs);
    }

    /// <inheritdoc />
    public void Play()
    {
        Lead.Prepare();
        Lead.Play();
    }

    /// <inheritdoc />
    public void Pause()
    {
        Crossfader.Interrupt();
        Lead.Pause();
    }

    /// <inheritdoc />
    public void SetRepeatOne(bool enabled) => Lead.RepeatOne = enabled;

    /// <inheritdoc />
    public void SetPauseAtEnd(bool enabled) => Lead.PauseAtEnd = enabled;

    /// <inheritdoc />
    public void SetVolume(float volume)
    {
        _volume = volume;
        ApplyVolume();
    }

    /// <summary>
    /// Sets the gain of a soft pause, seek or skip.
    /// </summary>
    /// <param name="gain">
    /// The gain from 0 to 1.
    /// </param>
    public void SetSoftGain(float gain)
    {
        _soft = Math.Clamp(gain, 0, 1);
        ApplyVolume();
    }

    /// <inheritdoc />
    public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains)
    {
        // Both decks know every gain: the track that fades in keeps its gain when its deck becomes the lead.
        foreach (var deck in _decks)
            deck.SetGains(gains);
    }

    /// <inheritdoc />
    public void PlayPreview(PreviewItem item, long positionMs, bool play)
    {
        Crossfader.Interrupt();
        Lead.RepeatOne = false;
        // A copy in staging is a file; every other address is read by the app, never by the player itself.
        var address = Uri.TryCreate(item.StreamUrl, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : _streams.Preview(item);
        Lead.SetItems([new(null, address)], 0, positionMs);
        if (play)
            Lead.Play();
    }

    /// <inheritdoc />
    public bool OpenEpisode(Episode episode, long position, bool local)
    {
        Crossfader.Interrupt();
        if ((local ? episode.FilePath : _streams.Episode(episode)) is not { } address)
            return false;
        Lead.RepeatOne = false;
        Lead.SetItems([new(null, address)], 0, position);
        Lead.Play();
        return true;
    }

    /// <inheritdoc />
    public void SetSpeed(int tenths) => Lead.SetSpeed(tenths / 10d);

    /// <inheritdoc />
    public void CloseEpisode()
    {
        StopRadio();
        SetSpeed(10);
    }

    /// <inheritdoc />
    public void PlayRadio(RadioStation station, long generation)
    {
        Lead.RepeatOne = false;
        Lead.PauseAtEnd = false;
        Lead.SetItems([new(null, _streams.Station(station, generation))], 0, 0);
        Lead.Play();
    }

    /// <inheritdoc />
    public void StopRadio()
    {
        Lead.StopAndClear();
        _streams.Close();
    }

    /// <inheritdoc />
    [SuppressMessage("Performance", "CA1822", Justification = "The interface of the player.")]
    public void ShowRadioTitle(RadioStation station, IcyTitle? title)
    {
        // The window and the media controls read the title from the state of the queue.
    }

    private void ApplyVolume() => Deck.SetVolume(_volume * _soft * _owner);

    private static DeckItem Item(WindowItem item) => new(item.Entry.EntryId,
        item.Track.NetworkId is { } id ? NetworkTrackIds.MediaPrefix + id : item.Track.Path!, item.Track.LyricsOffsetMs);
}

/// <summary>
/// Opens the streams of the network for the player. The app sends every request itself, so that each one passes the permissions and
/// the journal; the player only reads the bytes.
/// </summary>
internal interface IStreamOpener
{
    /// <summary>
    /// Prepares the stream of a preview.
    /// </summary>
    /// <param name="item">
    /// The preview.
    /// </param>
    /// <returns>
    /// The address for the player.
    /// </returns>
    string Preview(PreviewItem item);

    /// <summary>
    /// Prepares the stream of an episode.
    /// </summary>
    /// <param name="episode">
    /// The episode.
    /// </param>
    /// <returns>
    /// The address for the player, or <c>null</c> when it is not permitted.
    /// </returns>
    string? Episode(Episode episode);

    /// <summary>
    /// Prepares the stream of a station.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <param name="generation">
    /// The number of the stream.
    /// </param>
    /// <returns>
    /// The address for the player.
    /// </returns>
    string Station(RadioStation station, long generation);

    /// <summary>
    /// Ends the open stream.
    /// </summary>
    void Close();
}
