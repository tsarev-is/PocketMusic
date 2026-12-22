using PocketMusic.Core.Acquisition.Discography;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem;
using PocketMusic.Discography;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Shell;

namespace PocketMusic.Search;

/// <summary>
/// <see cref="ISearchHost"/> over the library actions: pages open in the stack of the current tab, «Играть» works as on the page of
/// the object, and the track menu is the one of the library.
/// </summary>
public sealed class SearchHost : ISearchHost
{
    private readonly LibraryActions _actions;
    private readonly ITrackMenuPresenter _menu;
    private readonly IPlaybackService _playback;
    private readonly ITrackInfoSource _covers;
    private readonly SnackbarQueue _messages;
    private readonly DiscographyPages? _pages;

    /// <summary>
    /// Creates the host.
    /// </summary>
    /// <param name="actions">
    /// The library actions.
    /// </param>
    /// <param name="menu">
    /// The track menu.
    /// </param>
    /// <param name="playback">
    /// Playback.
    /// </param>
    /// <param name="covers">
    /// Where covers are loaded from.
    /// </param>
    /// <param name="messages">
    /// The snackbar queue.
    /// </param>
    /// <param name="pages">
    /// The catalog used by online album pages.
    /// </param>
    public SearchHost(LibraryActions actions, ITrackMenuPresenter menu, IPlaybackService playback, ITrackInfoSource covers,
        SnackbarQueue messages, DiscographyPages? pages = null)
    {
        _actions = actions;
        _menu = menu;
        _playback = playback;
        _covers = covers;
        _messages = messages;
        _pages = pages;
        _actions.Changes.Changed += (_, _) => LibraryChanged?.Invoke();
        _actions.Playlists.Changed += () => LibraryChanged?.Invoke();
    }

    /// <inheritdoc />
    public event Action? LibraryChanged;

    /// <inheritdoc />
    public void Open(NavRef target) => _actions.Open(target);

    /// <inheritdoc />
    public async Task<DiscographyEdition?> ReadEditionAsync(NetworkAlbumRef album, CancellationToken token)
    {
        if (_pages is null)
            return null;
        var target = DiscographyPages.AlbumTarget(album);
        var editions = await _pages.Catalog.EditionsAsync(target.Artist, target.Release, null, true, token);
        return editions.FirstOrDefault();
    }

    /// <inheritdoc />
    public bool CanOpen(NavRef target) => _actions.CanOpen(target);

    /// <inheritdoc />
    public async Task PlayAsync(NavRef target, string title)
    {
        // «Играть» of a page plays what the page shows: artists and folders as a whole, albums and playlists with the sort and the
        // filters the owner saved for the page.
        var spec = LibraryScreenModel.Contents(target);
        if (target is not (ArtistRef or FolderRef))
        {
            var model = new LibraryScreenModel(_actions, target);
            model.State = await _actions.States.ReadAsync(model.Key, model.MakeSpec().State);
            spec = model.MakeSpec();
        }

        await _actions.PlayAsync(spec, title);
    }

    /// <inheritdoc />
    public void ShowTrackMenu(long trackId) => _menu.Show(trackId, TrackMenuContext.Search);

    /// <inheritdoc />
    public void ShowAlbumMenu(long releaseId) => _actions.ShowAlbumMenu(releaseId);

    /// <inheritdoc />
    public Task AddToEndAsync(long trackId) => _playback.AddToEnd([trackId]);

    /// <inheritdoc />
    public Task<Bitmap?> LoadCoverAsync(string? cover, int size) => _covers.LoadCoverAsync(cover, size);

    /// <inheritdoc />
    public async Task<string?> TrackArtworkHashAsync(long trackId) =>
        (await _covers.GetTracksAsync([trackId]).ConfigureAwait(false)).GetValueOrDefault(trackId)?.ArtworkHash;

    /// <inheritdoc />
    public Task<string?> FindAlbumCoverAsync(string artist, string album, OutboundIntent? artworkIntent, CancellationToken token) =>
        _pages?.Catalog.FindAlbumCoverAsync(artist, album, artworkIntent, token) ?? Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<Bitmap?> LoadPlaylistArtAsync(long playlistId, int size, IReadOnlyList<string>? covers = null) => _actions.LoadPlaylistArtAsync(playlistId, size, covers);

    /// <inheritdoc />
    public void ShowMessage(string text) => _messages.Show(new SnackbarMessage(text));

    /// <inheritdoc />
    public void HideKeyboard() => _actions.Shell?.Surface?.HideKeyboard();

    /// <inheritdoc />
    public bool AddFiles()
    {
        if (_actions.Shell?.ImportEntry is not { } entry)
        {
            return false;
        }

        entry.AddFilesCommand.Execute(null);
        return true;
    }

    /// <inheritdoc />
    /// <inheritdoc />
    public bool FindInNetwork()
    {
        if (_actions.Shell is not { } shell)
        {
            return false;
        }

        shell.OpenFindAndDownload();
        return true;
    }

    /// <inheritdoc />
    public Task<bool> ConfirmClearHistoryAsync()
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_actions.Sheets is not { } host)
        {
            result.SetResult(false);
            return result.Task;
        }

        var title = Ui.Text(SearchTexts.ClearHistoryTitle, "Title2", 2);
        var text = Ui.Text(SearchTexts.ClearHistoryText, "Body", 4);
        var confirm = Ui.Button(SearchTexts.ClearConfirm, () =>
        {
            result.TrySetResult(true);
            host.TryCloseTop();
        }, "primary");
        confirm.Name = "ConfirmClearHistory";
        var cancel = Ui.Button(SearchTexts.Cancel, () => host.TryCloseTop(), "text");
        cancel.Name = "CancelClearHistory";
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, confirm } };
        var body = new StackPanel { Spacing = 16, Children = { text, buttons } };
        var sheet = new BottomSheet(title, body);
        void Closed(BottomSheet closed)
        {
            if (!ReferenceEquals(closed, sheet))
            {
                return;
            }

            host.Closed -= Closed;
            result.TrySetResult(false);
        }

        host.Closed += Closed;
        host.Show(sheet);
        return result.Task;
    }
}
