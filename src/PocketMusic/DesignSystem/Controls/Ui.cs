using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Platform;

namespace PocketMusic.DesignSystem.Controls;

internal static class Ui
{
    internal static T? Service<T>() where T : class => App.Services?.GetService<T>();
    internal static IMotionPreferences? Preferences => (Application.Current as App)?.Motion;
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

    internal static Button Button(string label, Action click, string style = "text")
    {
        var button = new Button { Content = label };
        button.Classes.Add(style);
        button.Click += (_, _) => click();
        return button;
    }

    internal static Button IconButton(string glyph, string name, Action click)
    {
        var button = Button("", click, "icon");
        button.Content = new PmIcon { Text = glyph };
        AutomationProperties.SetName(button, name);
        return button;
    }

    internal static void Role(this StyledElement element, AvaloniaProperty property, string key) =>
        element.Bind(property, element.GetResourceObservable(key));

    internal static void Place(this Grid grid, Control control, int column, int row = 0)
    {
        Grid.SetColumn(control, column);
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }
}
