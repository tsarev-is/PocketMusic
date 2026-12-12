using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using Com.Pocketmusic.Playback;
using PocketMusic.Core.Playback;

namespace PocketMusic.Android.Playback;

/// <summary>
/// The two ExoPlayers of the service behind one media session, with the roles kept by <see cref="CrossfadeDeck"/>. Both share the
/// audio session of the service (the equalizer acts on both) and have a ReplayGain processor each. Used on the main thread.
/// </summary>
internal sealed class CrossfadePlayer
{
    private readonly ExoDeckPlayer[] _players;

    /// <summary>
    /// Creates the deck of two players; the first one leads.
    /// </summary>
    /// <param name="players">
    /// The two players.
    /// </param>
    /// <param name="attributes">
    /// The audio attributes of music playback.
    /// </param>
    /// <param name="captures">
    /// The debug PCM captures of the players, or <see langword="null"/>.
    /// </param>
    public CrossfadePlayer(IReadOnlyList<IExoPlayer> players, AudioAttributes attributes, IReadOnlyList<PcmCapture>? captures)
    {
        _players = [.. players.Select((player, index) => new ExoDeckPlayer(player, attributes, captures?[index]))];
        Deck = new(_players[0], _players[1]);
    }

    /// <summary>
    /// The roles of the players and the crossfade operations.
    /// </summary>
    public CrossfadeDeck Deck { get; }

    /// <summary>
    /// The player of the queue.
    /// </summary>
    public IExoPlayer Lead => _players[Deck.LeadIndex].Player;

    /// <summary>
    /// Both players.
    /// </summary>
    public IEnumerable<IExoPlayer> Players => _players.Select(player => player.Player);

    private sealed class ExoDeckPlayer(IExoPlayer player, AudioAttributes attributes, PcmCapture? capture) : IDeckPlayer
    {
        public IExoPlayer Player => player;
        public int ItemCount => player.MediaItemCount;
        public int CurrentIndex => player.CurrentMediaItemIndex;
        public long PositionMs => player.CurrentPosition;
        public long? DurationMs => player.Duration >= 0 ? player.Duration : null;
        public bool PlayWhenReady => player.PlayWhenReady;

        public DeckPlayerState State => player.PlaybackState switch
        {
            BasePlayer.InterfaceConsts.StateBuffering => DeckPlayerState.Buffering,
            BasePlayer.InterfaceConsts.StateReady => DeckPlayerState.Ready,
            BasePlayer.InterfaceConsts.StateEnded => DeckPlayerState.Ended,
            _ => DeckPlayerState.Idle,
        };

        public bool Suppressed => player.PlaybackSuppressionReason != BasePlayer.InterfaceConsts.PlaybackSuppressionReasonNone;

        public bool RepeatOne
        {
            get => player.RepeatMode == BasePlayer.InterfaceConsts.RepeatModeOne;
            set => player.RepeatMode = value ? BasePlayer.InterfaceConsts.RepeatModeOne : BasePlayer.InterfaceConsts.RepeatModeOff;
        }

        public bool PauseAtEnd
        {
            get => player.PauseAtEndOfMediaItems;
            set => player.PauseAtEndOfMediaItems = value;
        }

        public long? EntryAt(int index)
        {
            var entry = player.GetMediaItemAt(index)?.MediaMetadata?.Extras?.GetLong(ReplayGainAudioProcessor.Entry);
            return entry is > 0 ? entry : null;
        }

        public void SetVolume(float volume)
        {
            if (player.Volume.Equals(volume))
                return;
            player.Volume = volume;
            // Debug: the volume the output applies after the processors, at the position of the track, so that the PCM of both players
            // can be mixed on the media timeline as the listener hears it.
            capture?.Gain(player.CurrentPosition, volume);
        }

        public void Play() => player.Play();
        public void Pause() => player.Pause();

        public void PrepareFrom(IDeckPlayer source, int index, long positionMs)
        {
            player.PlayWhenReady = false;
            player.SetMediaItem(((ExoDeckPlayer)source).Player.GetMediaItemAt(index), positionMs);
            player.Prepare();
        }

        public void InsertFrom(int at, IDeckPlayer source, int start, int end)
        {
            var from = ((ExoDeckPlayer)source).Player;
            var items = Enumerable.Range(start, Math.Max(0, end - start)).Select(from.GetMediaItemAt).OfType<MediaItem>().ToArray();
            if (items.Length > 0)
                PlaybackMediaItems.Insert(player, at, items);
        }

        public void RemoveItems(int start, int end) => player.RemoveMediaItems(start, end);

        public void StopAndClear()
        {
            // Stop frees the decoder at once; the items go so that nothing is prepared again by accident.
            player.Stop();
            player.ClearMediaItems();
        }

        public void HandleAudioFocus(bool enabled) => player.SetAudioAttributes(attributes, enabled);
    }
}
