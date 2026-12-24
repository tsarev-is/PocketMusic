using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Extensions.Logging;
using PocketMusic.Desktop.Platform;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Texts;
using Tmds.DBus.Protocol;

namespace PocketMusic.Desktop.Shell;

/// <summary>
/// The icon of the app in the tray: the way back to a closed window, and the few commands that are of use without it.
/// </summary>
/// <param name="session">
/// The playback the menu tells about.
/// </param>
/// <param name="language">
/// The language of the menu.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class Tray(PlaybackSession session, DesktopLanguage language, ILogger<Tray> logger) : IDisposable
{
    private TrayIcon? _icon;
    private NativeMenuItem? _play;
    private Action _open = () => { };
    private Action _quit = () => { };

    /// <summary>
    /// Shows the icon.
    /// </summary>
    /// <param name="open">
    /// Opens the window.
    /// </param>
    /// <param name="quit">
    /// Ends the app.
    /// </param>
    public void Show(Action open, Action quit)
    {
        (_open, _quit) = (open, quit);
        try
        {
            using var picture = AssetLoader.Open(new Uri("avares://PocketMusic.Desktop/Assets/icon.png"));
            _icon = new TrayIcon { Icon = new WindowIcon(picture), ToolTipText = "Pocket Music" };
            _icon.Clicked += (_, _) => open();
            FillMenu();
            _icon.IsVisible = true;
            language.Changed += FillMenu;
            session.PropertyChanged += OnSession;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning($"There is no icon in the tray ({exception.GetType().Name}).");
        }
    }

    /// <summary>
    /// Whether the desktop shows icons of apps at all. Without a tray a closed window would be out of reach.
    /// </summary>
    /// <returns>
    /// Whether there is a tray.
    /// </returns>
    public async Task<bool> IsThereAsync()
    {
        if (_icon is null)
            return false;
        if (!OperatingSystem.IsLinux())
            return true;
        if (DBusAddress.Session is not { Length: > 0 } address)
            return false;
        try
        {
            using var bus = new DBusConnection(address);
            await bus.ConnectAsync();
            return await bus.CallMethodAsync(Ask(bus), static (Message message, object? _) => message.GetBodyReader().ReadBool());
        }
        catch (Exception exception) when (exception is DBusExceptionBase or IOException)
        {
            return false;
        }

        static MessageBuffer Ask(DBusConnection bus)
        {
            using var writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s");
            writer.WriteString("org.kde.StatusNotifierWatcher");
            return writer.CreateMessage();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        language.Changed -= FillMenu;
        session.PropertyChanged -= OnSession;
        _icon?.Dispose();
        _icon = null;
    }

    private void OnSession(object? sender, PropertyChangedEventArgs e)
    {
        if (_play is not null && _play.Header != PlayLabel)
            _play.Header = PlayLabel;
        var title = session.Title is { Length: > 0 } playing ? playing : "Pocket Music";
        if (_icon is not null && _icon.ToolTipText != title)
            _icon.ToolTipText = title;
    }

    private string PlayLabel => session.ShowsPause ? Strings.Pause : Strings.Play;

    private void FillMenu()
    {
        if (_icon is null)
            return;
        _play = Item(PlayLabel, () => Run(session.TogglePlaybackAsync()));
        _icon.Menu =
        [
            Item(Strings.Tray_Open, () => _open()),
            new NativeMenuItemSeparator(),
            _play,
            Item(ShellTexts.Next, () => Run(session.SkipAsync(next: true))),
            Item(ShellTexts.Previous, () => Run(session.SkipAsync(next: false))),
            new NativeMenuItemSeparator(),
            Item(Strings.Tray_Quit, () => _quit()),
        ];
    }

    private static NativeMenuItem Item(string text, Action run)
    {
        var item = new NativeMenuItem(text);
        item.Click += (_, _) => run();
        return item;
    }

    private async void Run(Task command)
    {
        try
        {
            await command;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogError(exception, "A command of the tray failed.");
        }
    }
}
