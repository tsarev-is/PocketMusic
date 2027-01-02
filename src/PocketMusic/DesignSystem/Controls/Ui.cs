using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

internal static class Ui
{
    internal static T? Service<T>() where T : class => App.Services?.GetService<T>();
    internal static IMotionPreferences? Preferences => (Application.Current as App)?.Motion;
    /// <summary>
    /// Whether a list of the application moves now.
    /// </summary>
    internal static bool Scrolling => (Application.Current as App)?.Scrolling.IsActive == true;

    /// <summary>
    /// Whether the application is out of sight: nothing is prepared for a finger then.
    /// </summary>
    internal static bool InBackground => Service<AppPresence>()?.IsVisible == false;

    /// <summary>
    /// Runs an update of the screen now, or as soon as no list moves; without an application it runs at once.
    /// </summary>
    internal static void AtRest(object key, Action update)
    {
        if ((Application.Current as App)?.Scrolling is { } scrolling) scrolling.AtRest(key, update);
        else update();
    }

    internal static AmbientColors? Ambient => (Application.Current as App)?.Theme?.Ambient;
    internal static bool Animations => Preferences?.AnimationsEnabled ?? true;

    internal static TextBlock Text(string text, string style = "Body", int lines = 1)
    {
        var label = new TextBlock
        {
            Text = text,
            MaxLines = lines,
            TextWrapping = lines > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.Classes.Add("Text" + style);
        return label;
    }

    internal static TextBlock Paragraph(string text, string style = "Body")
    {
        var label = Text(text, style, 0);
        label.TextWrapping = TextWrapping.Wrap;
        label.TextTrimming = TextTrimming.None;
        return label;
    }

    internal static Control Badge(string text)
    {
        var badge = new Border
        {
            Child = Ui.Text(text, "Caption"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new(4),
            Padding = new(6, 1),
        };
        badge.Role(Border.BackgroundProperty, "Surface2");
        AutomationProperties.SetAccessibilityView(badge, AccessibilityView.Raw);
        return badge;
    }

    internal static Button Button(string label, Action click, string style = "text")
    {
        var button = new LabelButton { Content = label };
        button.Classes.Add(style);
        button.Click += (_, _) => click();
        return button;
    }

    internal static ItemSurface Row(string label, Action click) => new(label, click)
    {
        Content = label,
        Padding = new Thickness(12, 4),
        MinHeight = 56,
    };

    /// <summary>
    /// A row of a sheet: its label stands level with the heading, its press fill reaches the sides. The chosen one of several values is
    /// marked by the accent and a check.
    /// </summary>
    internal static ItemSurface SheetRow(string label, Action click, bool chosen = false)
    {
        var row = Row(label, click);
        row.Margin = new Thickness(-BottomSheet.Inset, 0);
        row.Padding = new Thickness(BottomSheet.Inset, 4);
        if (!chosen)
            return row;

        var content = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 16 };
        var text = Text(label, "Body", 2);
        var check = new PmIcon { Text = Icons.Check };
        content.Place(text, 0);
        content.Place(check, 1);
        foreach (var part in new[] { text, check })
            part.Role(TextBlock.ForegroundProperty, "Accent");
        row.Content = content;
        AutomationProperties.SetName(row, string.Format(Strings.ActionState, label, Strings.Controls_Selected));
        return row;
    }

    internal static CheckBox CheckRow(string label, bool isChecked) => new()
    {
        Content = label,
        IsChecked = isChecked,
        Classes = { "row" },
    };

    /// <summary>
    /// The bar at the foot of a list in which rows are chosen: what is chosen, and what can be done with it.
    /// </summary>
    internal static Border SelectionBar(params Control[] children)
    {
        var content = new StackPanel { Spacing = 4 };
        content.Children.AddRange(children);
        var bar = new Border { Padding = new Thickness(16, 8), BorderThickness = new Thickness(0, 1, 0, 0), Child = content };
        bar.Role(Border.BackgroundProperty, "Surface.Card");
        bar.Role(Border.BorderBrushProperty, "Line.Divider");
        return bar;
    }

    internal static Button Segment(string label, string name, Action activate)
    {
        var button = Button(label, activate, "secondary");
        button.Classes.Add("segment");
        button.Name = name;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    internal static void SelectSegment(Button button, bool selected)
    {
        using var transition = SuspendFillTransition(button, selected != button.Classes.Contains("primary"));
        button.Classes.Set("primary", selected);
        button.Classes.Set("secondary", !selected);
        AutomationProperties.SetItemStatus(button, selected ? Strings.Controls_Selected : "");
    }

    // Selection changes the label and fill together. Suspend the fill transition only for that update,
    // so the presenter can still animate pointer feedback.
    internal static IDisposable? SuspendFillTransition(Button button, bool selectionChanged) =>
        selectionChanged ? button.Presenter?.SetValue(Animatable.TransitionsProperty, null, BindingPriority.Animation) : null;

    /// <summary>
    /// The paleness of a control that is off, as the style of a disabled button has it.
    /// </summary>
    internal const double MutedOpacity = .38;

    internal static Button IconButton(string glyph, string name, Action click)
    {
        var button = Button("", click, "icon");
        button.Content = new PmIcon { Text = glyph };
        AutomationProperties.SetName(button, name);
        // A sign without a caption is explained under the pointer; the name may change with the state of the button.
        if (!HostFeatures.Current.IsPhone)
            button.Bind(ToolTip.TipProperty, button.GetObservable(AutomationProperties.NameProperty));
        return button;
    }

    /// <summary>
    /// A button that stands over a picture: the sign is white on a dark circle, so it is seen over any cover in both themes.
    /// </summary>
    internal static Button PictureButton(string glyph, string name, Action click)
    {
        var button = IconButton(glyph, name, click);
        button.Classes.Add("on-picture");
        return button;
    }

    /// <summary>
    /// Gives a property a color of the design, which follows the theme and the cover. To take it away again, dispose the result: after
    /// <see cref="AvaloniaObject.ClearValue(AvaloniaProperty)"/> alone the next change of the colors would bring it back.
    /// </summary>
    internal static IDisposable Role(this StyledElement element, AvaloniaProperty property, string key) =>
        element.Bind(property, element.GetResourceObservable(key));

    internal static void Place(this Grid grid, Control control, int column, int row = 0)
    {
        Grid.SetColumn(control, column);
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    /// <summary>
    /// Gives a panel its children in an order. A control that stays keeps its place in the tree, so its picture, a press and the focus
    /// survive the change.
    /// </summary>
    internal static void SetChildren(this Panel panel, IReadOnlyList<Control> desired) => panel.Children.SetTo(desired);

    /// <summary>
    /// Brings the children of a card or a panel to the wanted ones, as <see cref="SetChildren"/> does.
    /// </summary>
    internal static void SetTo(this Avalonia.Controls.Controls children, IReadOnlyList<Control> desired)
    {
        if (children.SequenceEqual(desired))
            return;
        children.RemoveAll(children.Except(desired).ToList());
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < children.Count && ReferenceEquals(children[i], desired[i]))
                continue;
            var at = children.IndexOf(desired[i]);
            if (at >= 0)
                children.Move(at, i);
            else
                children.Insert(i, desired[i]);
        }
    }
}
