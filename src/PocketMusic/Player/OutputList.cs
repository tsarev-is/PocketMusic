using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using PocketMusic.Core.Sync;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Player;

/// <summary>
/// The devices that can play: this computer and the paired phones, as in the output switcher of a phone. The list stays open until the chosen device has the music.
/// </summary>
internal sealed class OutputList : StackPanel
{
    private readonly RemotePlayback _remote;
    private readonly Action _connect;
    private readonly Action _done;
    private readonly IReadOnlyList<SyncDevice> _devices;

    /// <summary>
    /// Creates the list.
    /// </summary>
    /// <param name="remote">
    /// The player with the choice of the device.
    /// </param>
    /// <param name="devices">
    /// The paired devices: the menu is as tall as its first content.
    /// </param>
    /// <param name="connect">
    /// Opens the page where a phone is paired.
    /// </param>
    /// <param name="done">
    /// Closes the list.
    /// </param>
    public OutputList(RemotePlayback remote, IReadOnlyList<SyncDevice> devices, Action connect, Action done)
    {
        // Those within reach come first; the order stays while the list is open.
        (_remote, _devices, _connect, _done) = (remote, [.. devices.OrderByDescending(remote.CanReach)], connect, done);
        Show();
        ViewLifetime.While(this, () =>
        {
            remote.Changed += Refresh;
            remote.DevicesChanged += Refresh;
            Show();
        }, () =>
        {
            remote.Changed -= Refresh;
            remote.DevicesChanged -= Refresh;
        });
    }

    private void Refresh() => UiThread.Run(Show);

    private void Show()
    {
        var focused = Children.OfType<Control>().FirstOrDefault(row => row.IsKeyboardFocusWithin)?.Name;
        Children.Clear();
        var asked = _remote.Asked?.Id;
        Children.Add(Row("OutputHere", Icons.Computer, Strings.Player_OutputThisComputer, null, _remote.Chosen is null && asked is null, () => Choose(null)));
        foreach (var device in _devices)
        {
            var isChosen = asked is null && _remote.Chosen?.Id == device.Id;
            var isReachable = _remote.CanReach(device);
            Children.Add(Row("Output" + device.Id, device.IsComputer ? Icons.Computer : Icons.Smartphone, device.Name,
                asked == device.Id ? Strings.Player_OutputConnecting : isReachable ? null : isChosen ? Strings.Player_OutputLost : Strings.Player_OutputAsleep,
                isChosen, () => Choose(device.Id), isDim: !isReachable && asked != device.Id));
        }

        Children.Add(Row("OutputConnect", Icons.Add, Strings.Player_OutputConnect, null, false, _connect));
        if (focused is not null)
            Children.OfType<Control>().FirstOrDefault(row => row.Name == focused)?.Focus();
    }

    private async void Choose(string? id)
    {
        // Whether it failed is told by the message of the player.
        if (await _remote.ChooseAsync(id))
            _done();
    }

    private static Control Row(string name, string glyph, string label, string? hint, bool isChosen, Action click, bool isDim = false)
    {
        var row = Ui.SheetRow(label, click);
        row.Name = name;
        // The second line comes and goes while the menu is open.
        row.MinHeight = 56;
        var content = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 16 };
        var icon = new PmIcon { Text = glyph, VerticalAlignment = VerticalAlignment.Center };
        var title = Ui.Text(label);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Children = { title } };
        if (hint is not null)
        {
            var small = Ui.Text(hint, "Caption", 2);
            small.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            words.Children.Add(small);
        }

        content.Place(icon, 0);
        content.Place(words, 1);
        var role = isChosen ? "Accent" : isDim ? "Text.Secondary" : "Text.Primary";
        icon.Role(TextBlock.ForegroundProperty, role);
        title.Role(TextBlock.ForegroundProperty, role);
        if (isChosen)
        {
            var check = new PmIcon { Text = Icons.Check, VerticalAlignment = VerticalAlignment.Center };
            check.Role(TextBlock.ForegroundProperty, "Accent");
            content.Place(check, 2);
        }

        row.Content = content;
        var state = string.Join(", ", new[] { isChosen ? Strings.Controls_Selected : null, hint }.OfType<string>());
        AutomationProperties.SetName(row, state.Length == 0 ? label : string.Format(Strings.ActionState, label, state));
        return row;
    }
}
