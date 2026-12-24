using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sync;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Sync;

/// <summary>
/// Tells the owner that the queue of the other device is here now, with the way back.
/// </summary>
public sealed class QueueArrivals
{
    /// <summary>
    /// Begins to tell it.
    /// </summary>
    /// <param name="link">
    /// The link to the other device.
    /// </param>
    /// <param name="messages">
    /// Shows the message.
    /// </param>
    /// <param name="presence">
    /// Tells whether somebody can see it.
    /// </param>
    public QueueArrivals(DeviceLink link, SnackbarQueue messages, AppPresence presence)
    {
        link.QueueChanged += async device =>
        {
            // Nobody looks: the bar above the queue tells it later.
            if (device is null || !presence.IsVisible)
                return;
            var hasBefore = await link.BeforeAsync().ConfigureAwait(false) is not null;
            UiThread.Run(() => messages.Show(new(Loc.Format(Strings.Sync_QueueFrom, device), ActionLabel: hasBefore ? Strings.Sync_QueueBack : null,
                Action: hasBefore ? () => _ = link.BringBackAsync() : null)));
        };
    }
}

/// <summary>
/// The bar above a queue that came from the other device. It is there as long as the queue that made room for it can come back.
/// </summary>
internal sealed class QueueArrivalBar : ContentControl
{
    private readonly DeviceLink? _link;

    public QueueArrivalBar(DeviceLink? link)
    {
        _link = link;
        Name = "QueueArrival";
        IsVisible = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        if (link is null)
            return;
        ViewLifetime.While(this, () =>
        {
            link.QueueChanged += Changed;
            _ = ReadAsync();
        }, () => link.QueueChanged -= Changed);
    }

    private void Changed(string? device) => UiThread.Run(() => _ = ReadAsync());

    private async Task ReadAsync()
    {
        var before = await _link!.BeforeAsync();
        IsVisible = before is not null;
        if (before is null)
        {
            Content = null;
            return;
        }

        var text = Ui.Text(Loc.Format(Strings.Sync_QueueFrom, before.Device), "Subhead", 2);
        var back = Ui.Button(Strings.Sync_QueueBack, () => _ = _link.BringBackAsync(), "link");
        back.Name = "QueueBringBack";
        back.Role(Button.ForegroundProperty, "Accent");
        Content = new StackPanel { Margin = new Thickness(0, 0, 0, 8), Children = { text, back } };
    }
}
