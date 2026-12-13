using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Library;

internal static class AlbumHeading
{
    internal static TextBlock Add(StackPanel header, Control picture, string title, string artist, string metadata, Action? openArtist)
    {
        header.Children.Add(picture);
        var heading = Ui.Text(title, "Title1", 2);
        heading.Name = "AlbumHeading";
        AutomationProperties.SetHeadingLevel(heading, 1);
        header.Children.Add(heading);
        if (openArtist is null)
        {
            var label = Ui.Text(artist, "Headline", 2);
            label.Role(TextBlock.ForegroundProperty, "Accent");
            header.Children.Add(label);
        }
        else
        {
            var link = Ui.Button(artist, openArtist, "link");
            link.Name = "AlbumArtist";
            link.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            link.Role(Button.ForegroundProperty, "Accent");
            header.Children.Add(link);
        }
        header.Children.Add(Ui.Text(metadata, "Subhead", 3));
        return heading;
    }
}
