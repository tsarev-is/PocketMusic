using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.DesignSystem;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Player;

/// <summary>
/// Finds a playlist the queue was saved to, so the snackbar can open it.
/// </summary>
/// <remarks>
/// Registered by the library screens together with the playlist repository; without it the queue cannot be saved.
/// </remarks>
public interface IPlaylistLookup
{
    /// <summary>
    /// Finds the newest playlist with this name.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <returns>
    /// Playlist ID, or <see langword="null"/>.
    /// </returns>
    Task<long?> FindByNameAsync(string name);
}

/// <summary>
/// The sheet «Сохранить как плейлист»: a name field and the pinned «Сохранить».
/// </summary>
public sealed partial class SaveQueueViewModel : ObservableObject
{
    private readonly PlaybackSession _session;
    private readonly IPlaylistLookup _lookup;
    private readonly INavigator _navigator;
    private readonly SnackbarQueue? _snackbars;
    private readonly ILogger<SaveQueueViewModel> _logger;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    [NotifyPropertyChangedFor(nameof(Hint))]
    private string _name = string.Empty;

    /// <summary>
    /// Creates the sheet.
    /// </summary>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="lookup">
    /// Finds the saved playlist.
    /// </param>
    /// <param name="navigator">
    /// Opens the playlist from the snackbar.
    /// </param>
    /// <param name="snackbars">
    /// Snackbars.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public SaveQueueViewModel(PlaybackSession session, IPlaylistLookup lookup, INavigator navigator, SnackbarQueue? snackbars = null,
        ILogger<SaveQueueViewModel>? logger = null)
    {
        _session = session;
        _lookup = lookup;
        _navigator = navigator;
        _snackbars = snackbars;
        _logger = logger ?? NullLogger<SaveQueueViewModel>.Instance;
    }

    /// <summary>
    /// Raised when the sheet should close.
    /// </summary>
    public event Action? Closed;

    /// <summary>
    /// Gets whether «Сохранить» is available.
    /// </summary>
    public bool CanSave => !string.IsNullOrWhiteSpace(Name);

    /// <summary>
    /// Gets «Введите название» while the field is empty.
    /// </summary>
    public string? Hint => CanSave ? null : ShellTexts.EnterName;

    /// <summary>
    /// Clears the field before the sheet opens.
    /// </summary>
    public void Reset()
    {
        Name = string.Empty;
    }

    /// <summary>
    /// «Сохранить»: the current track and «Далее» in playing order.
    /// </summary>
    /// <returns>
    /// A task that completes when the playlist is saved.
    /// </returns>
    public async Task SaveAsync()
    {
        if (!CanSave)
        {
            return;
        }

        var name = Name.Trim();
        Closed?.Invoke();
        try
        {
            await _session.Playback.SaveQueueAsPlaylist(name);
            var id = await FindAsync(name);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var target = id is { } playlist ? new PlaylistRef(playlist) : null;
                var open = target is not null && _navigator.CanOpen(target);
                _snackbars?.Show(new SnackbarMessage(ShellTexts.SavedTo(name), null, open ? ShellTexts.Open : null,
                    open ? () => _navigator.Open(target!) : null));
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The queue could not be saved as a playlist.");
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _snackbars?.Show(new SnackbarMessage(RecommendationTexts.Failed)));
        }
    }

    // The playlist is saved by now: without its address only «Открыть» is missing.
    private async Task<long?> FindAsync(string name)
    {
        try
        {
            return await _lookup.FindByNameAsync(name);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The saved playlist could not be found by its name.");
            return null;
        }
    }
}
