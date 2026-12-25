using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Library;

internal static class AlbumHeading
{
    /// <summary>
    /// Adds the picture, the title, the artist and the line of facts, and returns the title and that line.
    /// </summary>
    internal static (TextBlock Title, TextBlock Metadata) Add(StackPanel header, Control? picture, string title, string? artist, string metadata, Action? openArtist)
    {
        if (picture is not null) header.Children.Add(picture);
        var heading = Ui.Text(title, "Title1", 2);
        heading.Name = "AlbumHeading";
        AutomationProperties.SetHeadingLevel(heading, 1);
        header.Children.Add(heading);
        if (!string.IsNullOrWhiteSpace(artist) && openArtist is null)
        {
            var label = Ui.Text(artist, "Headline", 2);
            label.Role(TextBlock.ForegroundProperty, "Accent");
            header.Children.Add(label);
        }
        else if (!string.IsNullOrWhiteSpace(artist) && openArtist != null)
        {
            var link = Ui.Button(artist, openArtist, "link");
            link.Name = "AlbumArtist";
            link.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            link.Role(Button.ForegroundProperty, "Accent");
            header.Children.Add(link);
        }
        var facts = Ui.Text(metadata, "Subhead", 3);
        header.Children.Add(facts);
        return (heading, facts);
    }
}
