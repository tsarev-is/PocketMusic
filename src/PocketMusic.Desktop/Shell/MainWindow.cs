using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Microsoft.Extensions.Logging;
using PocketMusic.Composition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Core.Text;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Playback;
using PocketMusic.Player;
using PocketMusic.Shell;

namespace PocketMusic.Desktop.Shell;

/// <summary>
/// The window of the app: the shared shell, the keyboard, and the size kept between the starts.
/// </summary>
internal sealed class MainWindow : Window
{
    private const string PlaceKey = "desktop.window";

    private readonly IServiceProvider _services;
    private readonly IAppSettings _settings;
    private readonly DesktopPlaybackService _playback;
    private readonly PlaybackSession _session;
    private readonly Mpris _mpris;
    private readonly ShellViewModel _shell;
    private readonly AppPresence _presence;
    private readonly DesktopLanguage _language;
    private readonly ILogger<MainWindow> _logger;
    private Size _normal;
    private bool _saved;

    /// <summary>
    /// Creates the window.
    /// </summary>
    /// <param name="services">
    /// The container.
    /// </param>
    /// <param name="settings">
    /// The settings of this computer.
    /// </param>
    /// <param name="playback">
    /// The player.
    /// </param>
    /// <param name="session">
    /// What plays.
    /// </param>
    /// <param name="mpris">
    /// The media controls of the desktop.
    /// </param>
    /// <param name="shell">
    /// The state of the shell.
    /// </param>
    /// <param name="presence">
    /// Hears whether the window is seen.
    /// </param>
    /// <param name="storage">
    /// The folder with the music.
    /// </param>
    /// <param name="ports">
    /// The dialogs.
    /// </param>
    /// <param name="language">
    /// The language of the interface.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public MainWindow(IServiceProvider services, IAppSettings settings, DesktopPlaybackService playback, PlaybackSession session, Mpris mpris, ShellViewModel shell,
        AppPresence presence, DesktopStorage storage, WindowPorts ports, DesktopLanguage language, ILogger<MainWindow> logger)
    {
        _services = services;
        _settings = settings;
        _playback = playback;
        _session = session;
        _mpris = mpris;
        _shell = shell;
        _presence = presence;
        _language = language;
        _logger = logger;
        Title = "Pocket Music";
        using (var icon = AssetLoader.Open(new Uri("avares://PocketMusic.Desktop/Assets/icon.png")))
            Icon = new WindowIcon(icon);
        MinWidth = 360;
        MinHeight = 480;
        var place = WindowPlace.Read(settings.Get(PlaceKey)) ?? new(1100, 760, false);
        Width = place.Width;
        Height = place.Height;
        _normal = new(place.Width, place.Height);
        WindowState = place.Maximized ? WindowState.Maximized : WindowState.Normal;
        ports.Window = this;
        storage.Picker = ports.PickFolderAsync;
        language.Changed += OnLanguageChanged;
        Content = new ShellView { DataContext = shell };

        // Before the controls: a focused button would take the space for itself.
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnPointer, RoutingStrategies.Tunnel);
    }

    /// <inheritdoc />
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Appear();
        _ = RestoreAsync();
        if (OperatingSystem.IsLinux())
            _ = _mpris.StartAsync(Raise, Close);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientSizeProperty && WindowState == WindowState.Normal)
            _normal = ClientSize;
        else if (change.Property == WindowStateProperty)
            Appear();
    }

    /// <inheritdoc />
    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _saved)
            return;
        // The window goes at once, the queue and the position are written before the process ends.
        e.Cancel = true;
        _saved = true;
        Hide();
        try
        {
            _settings.Set(PlaceKey, new WindowPlace(_normal.Width, _normal.Height, WindowState == WindowState.Maximized).ToString());
            await _playback.ShutDownAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning($"The playback was not saved in full ({exception.GetType().Name}).");
        }

        Close();
    }

    private void Raise()
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void Appear()
    {
        // A minimized window is an app in the background; one behind another window is still seen.
        var visible = IsVisible && WindowState != WindowState.Minimized;
        _presence.IsVisible = visible;
        _shell.IsInBackground = !visible;
        (_services.GetService(typeof(SoulseekSession)) as SoulseekSession)?.SetForeground(visible);
    }

    private async Task RestoreAsync()
    {
        try
        {
            await _playback.RestoreAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "The last queue could not be restored.");
        }
    }

    private void OnLanguageChanged()
    {
        // The pages are built in one language: they are made anew, the state stays in the view models.
        _shell.DropPageViews();
        Content = null;
        Content = new ShellView { DataContext = _shell };
        _ = AppStart.RefreshLocalizedNamesAsync(_services, () => _language.Current, _logger);
    }

    private void OnPointer(object? sender, PointerPressedEventArgs e)
    {
        // The side button of a mouse.
        if (e.GetCurrentPoint(this).Properties.IsXButton1Pressed)
            e.Handled = (Content as ShellView)?.HandleBack() == true;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        var writing = FocusManager?.GetFocusedElement() is TextBox;
        var onSlider = FocusManager?.GetFocusedElement() is Slider;
        if (Shortcuts.Of(e.Key, e.KeyModifiers, writing, onSlider) is not { } shortcut)
            return;
        e.Handled = shortcut switch
        {
            Shortcut.PlayPause => Run(_session.TogglePlaybackAsync()),
            Shortcut.Forward => Run(_playback.SeekTo(_playback.PositionMs + Shortcuts.StepMs)),
            Shortcut.Backward => Run(_playback.SeekTo(_playback.PositionMs - Shortcuts.StepMs)),
            Shortcut.Next => Run(_session.SkipAsync(next: true)),
            Shortcut.Previous => Run(_session.SkipAsync(next: false)),
            Shortcut.Louder => SetVolume(Shortcuts.VolumeStep),
            Shortcut.Quieter => SetVolume(-Shortcuts.VolumeStep),
            Shortcut.Search => Search(),
            Shortcut.Back => (Content as ShellView)?.HandleBack() == true,
            Shortcut.Home => Open(TabId.Home),
            Shortcut.Library => Open(TabId.Library),
            _ => false,
        };
    }

    private bool Run(Task command)
    {
        _ = LogAsync(command);
        return true;
    }

    private async Task LogAsync(Task command)
    {
        try
        {
            await command;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogError(exception, "A command of the keyboard failed.");
        }
    }

    private bool SetVolume(double step)
    {
        _playback.Volume = Math.Clamp(_playback.Volume + step, 0, 1);
        return true;
    }

    private bool Open(TabId tab)
    {
        _shell.IsNowPlayingOpen = false;
        _shell.SelectTab(tab);
        return true;
    }

    private bool Search()
    {
        Open(TabId.Search);
        if (!_shell.IsTabContentGated && _shell.SelectedTab.Stack.Top.ViewModel is ISearchTabRoot search)
            search.FocusQueryAndSelectAll();
        return true;
    }
}
