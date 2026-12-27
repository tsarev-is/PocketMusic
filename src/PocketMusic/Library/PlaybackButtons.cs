using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;

namespace PocketMusic.Library;

/// <summary>
/// «Играть» and «Перемешать» at the head of a list, side by side or one above the other at a large font.
/// </summary>
internal static class PlaybackButtons
{
    internal static Grid Create(bool stacked, Action<bool> play, bool compact = false)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new(stacked ? "*" : "*,*"), RowDefinitions = new(stacked ? "Auto,Auto" : "Auto"), ColumnSpacing = 8, RowSpacing = 8,
        };
        grid.Place(Button(false, play, compact), 0);
        grid.Place(Button(true, play, compact), stacked ? 0 : 1, stacked ? 1 : 0);
        return grid;
    }

    /// <summary>
    /// The wide button of a page that only plays, without an order of its own to shuffle.
    /// </summary>
    internal static Button Play(Action play)
    {
        var button = Button(false, _ => play(), compact: false);
        if (!HostFeatures.Current.IsPhone)
        {
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Padding = new Thickness(20, 0, 24, 0);
        }

        return button;
    }

    private static Button Button(bool shuffle, Action<bool> play, bool compact)
    {
        var label = shuffle ? Strings.LibActionShuffle : Strings.LibActionPlay;
        var button = Ui.Button(label, () => play(shuffle), shuffle ? "secondary" : "primary");
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.MinHeight = 48;
        var icon = new PmIcon { Text = shuffle ? Icons.Shuffle : Icons.PlayArrow };
        var text = Ui.Text(label);
        icon.Bind(TextBlock.ForegroundProperty, button.GetObservable(Avalonia.Controls.Button.ForegroundProperty));
        text.Bind(TextBlock.ForegroundProperty, button.GetObservable(Avalonia.Controls.Button.ForegroundProperty));
        button.Padding = new Thickness(4, 0);
        button.Content = compact ? icon : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { icon, text } };
        AutomationProperties.SetName(button, label);
        return button;
    }

    /// <summary>
    /// Makes the pair as wide as its labels, for a pointer, or as wide as the page, for a thumb.
    /// </summary>
    /// <param name="playback">
    /// The buttons of <see cref="Create" />.
    /// </param>
    /// <param name="narrow">
    /// Whether they keep to their labels.
    /// </param>
    internal static void KeepToLabels(Grid playback, bool narrow)
    {
        if (playback.RowDefinitions.Count == 1)
        {
            // The columns stay and change their width: a grid that is given new ones of the same number goes on measuring them as the old.
            foreach (var column in playback.ColumnDefinitions) column.Width = narrow ? GridLength.Auto : GridLength.Star;
        }

        playback.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        foreach (var button in playback.Children)
        {
            ((Avalonia.Controls.Button)button).Padding = new Thickness(narrow ? 20 : 4, 0, narrow ? 24 : 4, 0);
            button.MinHeight = narrow ? 44 : 48;
        }
    }
}
