using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Settings;

/// <summary>
/// Builds the texts, buttons and pages the settings screens share.
/// </summary>
internal static class SettingsLayout
{
    internal static TextBlock Text(string text, string style = "Body")
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        label.Classes.Add("Text" + style);
        return label;
    }

    internal static TextBlock Heading(string text, string style = "Title1", int level = 1)
    {
        var label = Text(text, style);
        AutomationProperties.SetHeadingLevel(label, level);
        return label;
    }

    internal static Button Button(string label, Action action, string style = "text")
    {
        var button = Ui.Button(label, action, style);
        AutomationProperties.SetName(button, label);
        if (style != "primary")
            button.Content = Text(label);
        return button;
    }

    /// <summary>
    /// The answers of a sheet side by side, the main one first; they go one under another only when the width is not enough.
    /// </summary>
    /// <param name="buttons">
    /// The answers.
    /// </param>
    /// <returns>
    /// The row of buttons.
    /// </returns>
    internal static WrapPanel Answers(params Button[] buttons)
    {
        var row = new WrapPanel { ItemSpacing = 12, LineSpacing = 8 };
        row.Children.AddRange(buttons);
        return row;
    }

    internal static RadioButton Choice(string label, bool selected, string group)
    {
        var option = new RadioButton
        {
            Content = Text(label),
            IsChecked = selected,
            GroupName = group,
            MinHeight = 48,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        option.Classes.Add("choice");
        AutomationProperties.SetName(option, label);
        return option;
    }

    internal static SettingsRow Toggle(string label, Action execute) =>
        new(label, Strings.SettingsSwitch, execute, Strings.SettingsOn, Strings.SettingsOff);

    internal static Button TextAction(string label, Action action)
    {
        var button = Ui.Button(label, action);
        button.Role(Avalonia.Controls.Button.ForegroundProperty, "Accent");
        AutomationProperties.SetName(button, label);
        return button;
    }

    /// <summary>
    /// The heading above the card of a section.
    /// </summary>
    /// <param name="text">
    /// The heading.
    /// </param>
    /// <returns>
    /// The heading of level 2, closer to its own card than to the previous one.
    /// </returns>
    internal static TextBlock SectionHeading(string text)
    {
        var heading = Heading(text, "Headline", 2);
        heading.Margin = new Thickness(0, 12, 0, 0);
        return heading;
    }

    /// <summary>
    /// A page of cards: the same insets as <see cref="Page"/> with the smaller gaps between cards.
    /// </summary>
    /// <param name="title">
    /// The title of the page.
    /// </param>
    /// <param name="children">
    /// The cards and their headings.
    /// </param>
    /// <returns>
    /// The page.
    /// </returns>
    internal static Control CardPage(string title, params Control[] children)
    {
        var list = new StackPanel { Margin = new Thickness(16, 8, 16, 24), Spacing = 12 };
        list.Children.AddRange(children);
        return PageWithList(title, new ScrollViewer { Content = list });
    }

    internal static Control Page(string title, params Control[] children)
    {
        var list = new StackPanel { Margin = new Thickness(16, 8, 16, 24), Spacing = 16 };
        list.Children.AddRange(children);
        return PageWithList(title, new ScrollViewer { Content = list });
    }

    internal static Control PageWithList(string title, ScrollViewer scroller, bool statusAtBottom = false)
    {
        // The rows stand in the middle, the bar to scroll them stays at the edge of the window.
        if (scroller.Content is Control list)
            WideLayout.Center(list, scroller.Margin.Left + scroller.Margin.Right);
        return PageWithContent(title, scroller, statusAtBottom, isColumn: true);
    }

    /// <summary>
    /// The scrolling list of a page: only the rows in sight exist, each is built once for its item.
    /// </summary>
    /// <param name="list">
    /// The list with its items.
    /// </param>
    /// <param name="makeRow">
    /// Builds the row of an item.
    /// </param>
    /// <returns>
    /// The scroller for <see cref="PageWithList"/> or <see cref="PageWithContent"/>.
    /// </returns>
    internal static ScrollViewer VirtualRows(ItemsControl list, Func<object?, Control?> makeRow)
    {
        list.ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel());
        list.ItemTemplate = new FuncDataTemplate<object>((row, _) => makeRow(row), supportsRecycling: false);
        return new ScrollViewer { Content = list, Margin = new Thickness(16, 8, 16, 0) };
    }

    /// <summary>
    /// What a page shows when its first reading failed: there is nothing older to keep on the screen.
    /// </summary>
    /// <param name="retry">
    /// Reads again.
    /// </param>
    /// <returns>
    /// The state with «Повторить».
    /// </returns>
    internal static ErrorState ReadError(Func<Task> retry) =>
        new(Strings.Stats_ReadFailed, Strings.Stats_TryAgain, "", new RelayCommand(() => _ = retry()));

    internal static Control PageWithContent(string title, Control content, bool statusAtBottom = false, TextBlock? subtitle = null, bool isColumn = false)
    {
        var back = new Button { IsVisible = false };
        back.Classes.Add("icon");
        back.Name = "SettingsBackButton";
        back.Content = new PmIcon { Text = Icons.ArrowBack };
        AutomationProperties.SetName(back, Strings.SettingsBack);
        back.AttachedToVisualTree += (_, _) => back.IsVisible = back.FindAncestorOfType<ShellView>() is not null;
        back.Click += (_, _) => back.FindAncestorOfType<ShellView>()?.HandleBack();
        var header = new RootHeader(title, "SettingsPageTitle", back: back, subtitle: subtitle);
        header.Title.Margin = new Thickness(0, 0, 12, 0);
        header.Title.TextWrapping = TextWrapping.Wrap;
        header.Title.TextTrimming = TextTrimming.None;
        header.Title.MaxLines = 0;
        if (isColumn)
            WideLayout.Center(header);
        DockPanel.SetDock(header, Dock.Top);
        var page = new DockPanel { Children = { header } };
        if (statusAtBottom)
        {
            // Use the report's bottom margin for the scan strip so a background scan cannot move the rows.
            header.Children.Remove(header.StatusSlot);
            header.StatusSlot.VerticalAlignment = VerticalAlignment.Top;
            var footer = new Border { MinHeight = 32, Child = header.StatusSlot };
            DockPanel.SetDock(footer, Dock.Bottom);
            page.Children.Add(footer);
        }
        page.Children.Add(content);
        return page;
    }
}
