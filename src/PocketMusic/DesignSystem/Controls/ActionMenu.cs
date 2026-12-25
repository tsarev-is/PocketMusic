using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Presentation;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Builds a contextual action sheet linked to the active snackbar queue.
/// </summary>
public static class ActionMenu
{
    /// <summary>
    /// Creates a sheet that dismisses on selection and displays any returned message.
    /// </summary>
    /// <param name="title">
    /// The title of the object.
    /// </param>
    /// <param name="subtitle">
    /// The line under the title.
    /// </param>
    /// <param name="cover">
    /// The cover, or <see langword="null"/> without one.
    /// </param>
    /// <param name="actions">
    /// The groups of actions.
    /// </param>
    /// <param name="host">
    /// The sheet host.
    /// </param>
    /// <param name="messages">
    /// The queue of messages the actions return.
    /// </param>
    /// <param name="fallback">
    /// The placeholder picture shown without a cover, as in the row the sheet was opened from.
    /// </param>
    /// <param name="loadCover">
    /// Configures the artwork to load its cover when the sheet opens.
    /// </param>
    /// <param name="tellsMore">
    /// Whether the heading says what the row the menu was opened from does not: a question, another copy, a reason. Only then does a
    /// menu at the pointer show it.
    /// </param>
    /// <returns>
    /// The sheet.
    /// </returns>
    public static BottomSheet Create(string title, string subtitle, IImage? cover, IEnumerable<IEnumerable<MenuAction>> actions,
        SheetHost host, SnackbarQueue messages, PlaceholderArt? fallback = null, Action<Artwork>? loadCover = null, bool tellsMore = false)
    {
        var header = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12 };
        var artwork = new Artwork { Fallback = fallback, Source = cover, Name = "ActionMenuArtwork" };
        loadCover?.Invoke(artwork);
        header.Place(artwork, 0);
        header.Place(new StackPanel { Children = { Ui.Text(title, "Headline", 2), Ui.Text(subtitle, "Subhead", 2) } }, 1);
        // A menu without a second line is read by its title alone, without a comma that leads nowhere.
        AutomationProperties.SetName(header, subtitle.Length == 0 ? title : title + ", " + subtitle);
        return new BottomSheet(header, Rows(actions, host, messages)) { Kind = SheetKind.Menu, IsBesideItsSubject = !tellsMore };
    }

    /// <summary>
    /// Creates the rows of commands alone, for a sheet that shows something above them.
    /// </summary>
    /// <param name="actions">
    /// The groups of commands; a divider stands between two groups.
    /// </param>
    /// <param name="host">
    /// The host whose top sheet a command closes before it runs.
    /// </param>
    /// <param name="messages">
    /// Shows the message a command returns.
    /// </param>
    /// <returns>
    /// The rows.
    /// </returns>
    internal static StackPanel Rows(IEnumerable<IEnumerable<MenuAction>> actions, SheetHost host, SnackbarQueue messages)
    {
        var items = new StackPanel();
        foreach (var group in ActionMenuSpec.Build(actions))
        {
            if (items.Children.Count != 0)
            {
                var divider = new Border { Height = 1 };
                divider.Role(Border.BackgroundProperty, "Line.Divider");
                items.Children.Add(divider);
            }
            foreach (var action in group)
            {
                var row = Ui.SheetRow(action.Label, () =>
                {
                    if (!host.TryCloseTop()) return;
                    if (action.Execute() is { } result) messages.Show(result);
                });
                var icon = new PmIcon { Text = action.Glyph };
                var label = Ui.Text(action.Label, "Body", 2);
                var color = action.IsDestructive ? "State.Error" : "Text.Primary";
                icon.Role(TextBlock.ForegroundProperty, color);
                label.Role(TextBlock.ForegroundProperty, color);
                row.Role(Button.ForegroundProperty, color);
                var content = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 16 };
                content.Place(icon, 0);
                content.Place(label, 1);
                if (action.IsMuted)
                    content.Opacity = Ui.MutedOpacity;
                row.Content = content;
                AutomationProperties.SetName(row, action.State is { } state ? action.Label + ", " + state : action.Label);
                items.Children.Add(row);
            }
        }
        return items;
    }
}
