using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;

namespace PocketMusic.ViewModels;

/// <summary>
/// Observable ♥ («Любимое») state, accessible TalkBack labels, announcements, haptic feedback, and snackbar undo
/// consumed by «Сейчас играет» and track menus (the app shell and the library screens).
/// </summary>
public sealed partial class FavoriteStateViewModel : ObservableObject, IDisposable
{
    private readonly IFavoritesService _favorites;
    private readonly IAccessibilityAnnouncer _announcer;
    private readonly IHaptics? _haptics;
    private readonly SnackbarQueue? _snackbars;
    private readonly string _surface;
    private long _bindingGeneration;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrack))]
    private long? _trackId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText))]
    [NotifyPropertyChangedFor(nameof(StateText))]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    private bool _isFavorite;

    /// <summary>
    /// Creates a view model tracking ♥ state for the active track on <paramref name="surface"/>.
    /// </summary>
    /// <param name="favorites">
    /// Core favorites service.
    /// </param>
    /// <param name="announcer">
    /// Screen-reader announcer for TalkBack state transitions.
    /// </param>
    /// <param name="haptics">
    /// Optional haptics port (<see cref="Haptic.Confirm"/> on adding to favorites).
    /// </param>
    /// <param name="snackbars">
    /// Optional snackbar queue used by menu removal («Убрано из любимого · Отменить»).
    /// </param>
    /// <param name="surface">
    /// Surface recorded in <c>feedback</c> (defaults to <see cref="PlaybackSurfaces.NowPlaying"/>).
    /// </param>
    public FavoriteStateViewModel(
        IFavoritesService favorites,
        IAccessibilityAnnouncer announcer,
        IHaptics? haptics = null,
        SnackbarQueue? snackbars = null,
        string surface = PlaybackSurfaces.NowPlaying)
    {
        _favorites = favorites;
        _announcer = announcer;
        _haptics = haptics;
        _snackbars = snackbars;
        _surface = surface;
        _favorites.Changed += OnFavoritesChanged;
    }

    /// <summary>
    /// Whether a track is currently bound.
    /// </summary>
    public bool HasTrack => TrackId.HasValue;

    /// <summary>
    /// Action label for menus and buttons: «Убрать из любимого» when liked, «Добавить в любимое» otherwise.
    /// </summary>
    public string ActionText => IsFavorite ? Strings.FavoriteRemoveAction : Strings.FavoriteAddAction;

    /// <summary>
    /// Standalone state phrase for TalkBack announcements: «В любимом» or «Не в любимом».
    /// </summary>
    public string StateText => IsFavorite ? Strings.FavoriteStateOn : Strings.FavoriteStateOff;

    /// <summary>
    /// Combined accessible button name («Убрать из любимого, в любимом» or «Добавить в любимое, не в любимом»).
    /// </summary>
    public string AccessibleName => IsFavorite ? Strings.FavoriteRemove : Strings.FavoriteAdd;

    /// <summary>
    /// Accessible TalkBack custom action name duplicating the double-tap cover gesture («Добавить в любимое»).
    /// </summary>
    public string DoubleTapActionText => Strings.FavoriteAddAction;

    /// <summary>
    /// Binds the view model to <paramref name="trackId"/> and synchronizes <see cref="IsFavorite"/> without announcing.
    /// </summary>
    /// <param name="trackId">
    /// Track ID, or <see langword="null"/> when no track is selected.
    /// </param>
    public void BindTrack(long? trackId)
    {
        Interlocked.Increment(ref _bindingGeneration);
        TrackId = trackId;
        IsFavorite = trackId is { } id && _favorites.IsTrackFavorite(id);
    }

    /// <summary>
    /// Toggles ♥ on the bound track (Now Playing ♥ button: no snackbar, <see cref="Haptic.Confirm"/> on add,
    /// announces «В любимом» or «Не в любимом» to TalkBack).
    /// </summary>
    /// <returns>
    /// A task that completes after the commit and UI update.
    /// </returns>
    [RelayCommand]
    public async Task ToggleAsync()
    {
        if (TrackId is not { } id)
        {
            return;
        }

        var generation = Volatile.Read(ref _bindingGeneration);
        var result = await _favorites.ToggleAsync(id, _surface);
        await RunUiAsync(() =>
        {
            if (Volatile.Read(ref _bindingGeneration) != generation || TrackId != id)
            {
                return;
            }

            IsFavorite = result.IsFavorite;
            if (result.Changed)
            {
                if (result.IsFavorite)
                {
                    _haptics?.Perform(Haptic.Confirm);
                }

                _announcer.Announce(StateText);
            }
        });
    }

    /// <summary>
    /// Adds the bound track to favorites without removing an existing ♥ (double-tap on artwork).
    /// </summary>
    /// <returns>
    /// A task that completes after the commit and UI update.
    /// </returns>
    [RelayCommand]
    public async Task AddFromDoubleTapAsync()
    {
        if (TrackId is not { } id)
        {
            return;
        }

        var generation = Volatile.Read(ref _bindingGeneration);
        var result = await _favorites.AddAsync(id, _surface);
        await RunUiAsync(() =>
        {
            if (Volatile.Read(ref _bindingGeneration) != generation || TrackId != id)
            {
                return;
            }

            IsFavorite = result.IsFavorite;
            _haptics?.Perform(Haptic.Confirm);
            if (result.Changed)
            {
                _announcer.Announce(Strings.FavoriteStateOn);
            }
        });
    }

    /// <summary>
    /// Removes ♥ from a menu action and posts the «Убрано из любимого · Отменить» snackbar when a snackbar queue is wired.
    /// </summary>
    /// <returns>
    /// The undo token when ♥ was removed, or <see langword="null"/>.
    /// </returns>
    [RelayCommand]
    public async Task<Guid?> RemoveFromMenuAsync()
    {
        if (TrackId is not { } id)
        {
            return null;
        }

        var generation = Volatile.Read(ref _bindingGeneration);
        var result = await _favorites.RemoveAsync(id);
        await RunUiAsync(() =>
        {
            if (Volatile.Read(ref _bindingGeneration) == generation && TrackId == id)
            {
                IsFavorite = result.IsFavorite;
                if (result.Changed)
                {
                    _announcer.Announce(Strings.FavoriteStateOff);
                }
            }

            if (result.Changed && result.UndoToken is { } token)
            {
                _snackbars?.Show(new SnackbarMessage(Strings.FavoriteRemoved, new UndoFavoriteOperation(_favorites, token)));
            }
        });
        return result.UndoToken;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _favorites.Changed -= OnFavoritesChanged;
    }

    partial void OnTrackIdChanged(long? value)
    {
        _ = value;
        Interlocked.Increment(ref _bindingGeneration);
    }

    private void OnFavoritesChanged(object? sender, EventArgs e)
    {
        _ = RunUiAsync(() =>
        {
            if (TrackId is { } id)
            {
                IsFavorite = _favorites.IsTrackFavorite(id);
            }
        });
    }

    private static Task RunUiAsync(Action action)
    {
        if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private sealed class UndoFavoriteOperation(IFavoritesService favorites, Guid token) : IUndoableOperation
    {
        public void Undo()
        {
            _ = favorites.UndoAsync(token);
        }
    }
}
