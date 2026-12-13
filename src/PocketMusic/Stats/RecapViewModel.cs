using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Stats;

/// <summary>
/// The cards of a recap.
/// </summary>
/// <param name="RecapId">
/// <c>recap.id</c>.
/// </param>
/// <param name="Period">
/// Its period; the name of the header is made from it when the page is built, in the language of that moment.
/// </param>
public sealed record RecapRef(long RecapId, RecapPeriod Period) : NavRef;

/// <summary>
/// One recap on the screen. When the year is counted anew meanwhile, the cards follow, so that they and the playlist are of one issue.
/// </summary>
public sealed class RecapViewModel : ObservableObject
{
    private readonly RecapRef _target;
    private readonly RecapStore _store;
    private readonly INavigator _navigator;
    private readonly IPlaybackService _playback;
    private readonly SharedImageFiles _files;
    private readonly IShareImage _share;
    private readonly SnackbarQueue _messages;
    private readonly TimeProvider _clock;
    private readonly ILogger<RecapViewModel> _logger;
    private readonly IAccessibilityAnnouncer? _announcer;
    private readonly Func<string, Task<ArtworkPalette?>>? _palette;
    private bool _loading, _again, _sharing;

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="target">
    /// The recap.
    /// </param>
    /// <param name="store">
    /// The recaps.
    /// </param>
    /// <param name="navigator">
    /// Opens artists, albums and the playlist.
    /// </param>
    /// <param name="playback">
    /// Plays the top tracks.
    /// </param>
    /// <param name="files">
    /// The pictures that are shared.
    /// </param>
    /// <param name="share">
    /// The system share sheet.
    /// </param>
    /// <param name="messages">
    /// Tells that sharing failed.
    /// </param>
    /// <param name="clock">
    /// The clock of the phone.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    /// <param name="announcer">
    /// Says the card a button has brought.
    /// </param>
    /// <param name="palette">
    /// Reads the colors of a cover by its hash.
    /// </param>
    public RecapViewModel(RecapRef target, RecapStore store, INavigator navigator, IPlaybackService playback, SharedImageFiles files, IShareImage share, SnackbarQueue messages,
        TimeProvider clock, ILogger<RecapViewModel> logger, IAccessibilityAnnouncer? announcer = null, Func<string, Task<ArtworkPalette?>>? palette = null)
    {
        (_target, _store, _navigator, _playback, _files, _share, _messages) = (target, store, navigator, playback, files, share, messages);
        (_clock, _logger, _announcer, _palette) = (clock, logger, announcer, palette);
        Color = CardColor.Background(null, Title);
    }

    internal string Title => RecapTexts.Title(_target.Period, DateOnly.FromDateTime(_clock.GetLocalNow().DateTime));

    internal Recap? Recap { get; private set; }

    internal string? Through { get; private set; }

    internal IReadOnlyList<RecapCard> Cards { get; private set; } = [];

    /// <summary>
    /// The card on the screen; it is kept while an artist or an album is open above the page.
    /// </summary>
    internal int Index { get; private set; }

    /// <summary>
    /// The background of the cards.
    /// </summary>
    internal Rgb Color { get; private set; }

    internal bool ShowsSkeleton { get; private set; }

    internal bool Failed { get; private set; }

    /// <summary>
    /// The recap was deleted, or the database was restored from a backup without it.
    /// </summary>
    internal bool Gone { get; private set; }

    /// <summary>
    /// The reading of the recap, for tests.
    /// </summary>
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal void Activate()
    {
        _store.Changed += OnChanged;
        Reload();
    }

    internal void Deactivate() => _store.Changed -= OnChanged;

    internal void Reload()
    {
        if (_loading)
        {
            _again = true;
            return;
        }

        _loading = true;
        Pending = LoadAsync();
    }

    private void OnChanged() => UiThread.Post(Reload);

    private async Task LoadAsync()
    {
        try
        {
            do
            {
                _again = false;
                await ReadAsync();
            }
            while (_again);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Cards that are on the screen already stay there.
            _logger.LogWarning(exception, "A recap could not be read.");
            Failed = Cards.Count == 0;
            OnPropertyChanged(nameof(Cards));
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task ReadAsync()
    {
        Failed = false;
        var read = _store.OpenAsync(_target.RecapId);
        var recap = Recap is not null ? await read : await new DelayedLoading(_clock).RunAsync(read, on =>
        {
            ShowsSkeleton = on;
            OnPropertyChanged(nameof(ShowsSkeleton));
        });
        if (recap is not null && Recap is null)
        {
            // The color comes with the cards: it never changes under them.
            Color = CardColor.Background(await PaletteAsync(recap.Cover), recap.Artists.Count > 0 ? recap.Artists[0].Name : recap.Title);
        }

        var cards = recap is null ? [] : RecapTexts.Cards(recap);
        var through = recap is null ? null : RecapTexts.Through(recap.Period);
        var throughChanged = Through != through;
        Through = through;
        Recap = recap;
        Gone = recap is null;
        if (cards.Count > 0 && cards.Count == Cards.Count && cards.Zip(Cards).All(pair => pair.First.SameAs(pair.Second)))
        {
            if (throughChanged) OnPropertyChanged(nameof(Through));
            return;
        }

        // The owner stays on the card with the same title.
        var title = Index < Cards.Count ? Cards[Index].Title : null;
        Index = Math.Max(0, cards.ToList().FindIndex(c => c.Title == title));
        Cards = cards;
        OnPropertyChanged(nameof(Cards));
    }

    /// <summary>
    /// Follows the pager and says the new card: its number and caption.
    /// </summary>
    internal void Moved(int index)
    {
        Index = index;
        _announcer?.Announce(Cards[index].Speech);
        OnPropertyChanged(nameof(Index));
    }

    internal void Open(RecapRow row)
    {
        // What was heard only by streams has no page in the library and plays only in the radio and the mixes.
        if (row.Id < 0)
        {
            return;
        }

        switch (row.Kind)
        {
            case RecapRowKind.Artist:
                _navigator.Open(new ArtistRef(row.Id));
                break;
            case RecapRowKind.Album:
                _navigator.Open(new AlbumRef(row.Id));
                break;
            case RecapRowKind.Track:
                _ = PlayAsync(row.Id);
                break;
        }
    }

    internal void OpenPlaylist()
    {
        if (Recap?.PlaylistId is { } playlist)
        {
            _navigator.Open(new PlaylistRef(playlist));
        }
    }

    internal async Task PlayAsync(long trackId)
    {
        if (Recap is not { } shown)
        {
            return;
        }

        try
        {
            // The year may have been counted anew a moment ago: the queue is the playlist as it is now. A track that has left it plays with the
            // tracks the card shows, not under the name of the playlist.
            var now = await _store.OpenAsync(_target.RecapId);
            var recap = now?.Tracks.Any(t => t.Id == trackId) == true ? now : shown;
            var tracks = recap.Tracks.Where(t => t.Playable).Select(t => t.Id).ToArray();
            var start = Array.IndexOf(tracks, trackId);
            if (start < 0)
            {
                _messages.Show(new(Resources.Strings.FileMissing));
                return;
            }

            var source = recap == now && recap.PlaylistId is { } playlist
                ? new QueueSource(PlaybackSurfaces.Playlist, playlist.ToString(System.Globalization.CultureInfo.InvariantCulture), recap.Title)
                : new QueueSource(PlaybackSurfaces.Tracks, null, recap.Title);
            await _playback.PlayContext(new QueueContext(source, tracks, start));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The tracks of a recap could not be started.");
        }
    }

    /// <summary>
    /// Hands the card on the screen to the system share sheet. Only a press of the owner calls it.
    /// </summary>
    internal async Task ShareAsync()
    {
        if (_sharing || Recap is null || Index >= Cards.Count)
        {
            return;
        }

        _sharing = true;
        try
        {
            var path = await _files.WriteAsync(RecapCardRenderer.Render(Cards[Index], Title, Color));
            if (_share.Share(path))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "A card of a recap could not be shared.");
        }
        finally
        {
            _sharing = false;
        }

        _messages.Show(new(RecapTexts.ShareFailed));
    }

    private async Task<ArtworkPalette?> PaletteAsync(string? cover)
    {
        if (cover is null || _palette is null)
        {
            return null;
        }

        try
        {
            return await _palette(cover);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "The colors of a cover could not be read.");
            return null;
        }
    }
}
