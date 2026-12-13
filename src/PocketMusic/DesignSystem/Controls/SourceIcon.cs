using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Sources.YouTube;
using Path = Avalonia.Controls.Shapes.Path;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// The sign of a network source in its own color, instead of its name. A badge in the corner tells that the source still searches or did not
/// answer.
/// </summary>
internal sealed class SourceIcon : Panel
{
    private const string YouTubeMusicSign = "M12 0C5.376 0 0 5.376 0 12s5.376 12 12 12 12-5.376 12-12S18.624 0 12 0zm0 19.104c-3.924 0-7.104-3.18-7.104-7.104S8.076 4.896 12 4.896s7.104 3.18 7.104 7.104-3.18 7.104-7.104 7.104zm0-13.332c-3.432 0-6.228 2.796-6.228 6.228S8.568 18.228 12 18.228s6.228-2.796 6.228-6.228S15.432 5.772 12 5.772zM9.684 15.54V8.46L15.816 12l-6.132 3.54z";
    private const string YouTubeSign = "M23.498 6.186a3.016 3.016 0 0 0-2.122-2.136C19.505 3.545 12 3.545 12 3.545s-7.505 0-9.377.505A3.017 3.017 0 0 0 .502 6.186C0 8.07 0 12 0 12s0 3.93.502 5.814a3.016 3.016 0 0 0 2.122 2.136c1.871.505 9.376.505 9.376.505s7.505 0 9.377-.505a3.015 3.015 0 0 0 2.122-2.136C24 15.93 24 12 24 12s0-3.93-.502-5.814zM9.545 15.568V8.432L15.818 12l-6.273 3.568z";
    private const string SoundCloudSign = "M23.999 14.165c-.052 1.796-1.612 3.169-3.4 3.169h-8.18a.68.68 0 0 1-.675-.683V7.862a.747.747 0 0 1 .452-.724s.75-.513 2.333-.513a5.364 5.364 0 0 1 2.763.755 5.433 5.433 0 0 1 2.57 3.54c.282-.08.574-.121.868-.12.884 0 1.73.358 2.347.992s.948 1.49.922 2.373ZM10.721 8.421c.247 2.98.427 5.697 0 8.672a.264.264 0 0 1-.53 0c-.395-2.946-.22-5.718 0-8.672a.264.264 0 0 1 .53 0ZM9.072 9.448c.285 2.659.37 4.986-.006 7.655a.277.277 0 0 1-.55 0c-.331-2.63-.256-5.02 0-7.655a.277.277 0 0 1 .556 0Zm-1.663-.257c.27 2.726.39 5.171 0 7.904a.266.266 0 0 1-.532 0c-.38-2.69-.257-5.21 0-7.904a.266.266 0 0 1 .532 0Zm-1.647.77a26.108 26.108 0 0 1-.008 7.147.272.272 0 0 1-.542 0 27.955 27.955 0 0 1 0-7.147.275.275 0 0 1 .55 0Zm-1.67 1.769c.421 1.865.228 3.5-.029 5.388a.257.257 0 0 1-.514 0c-.21-1.858-.398-3.549 0-5.389a.272.272 0 0 1 .543 0Zm-1.655-.273c.388 1.897.26 3.508-.01 5.412-.026.28-.514.283-.54 0-.244-1.878-.347-3.54-.01-5.412a.283.283 0 0 1 .56 0Zm-1.668.911c.4 1.268.257 2.292-.026 3.572a.257.257 0 0 1-.514 0c-.241-1.262-.354-2.312-.023-3.572a.283.283 0 0 1 .563 0Z";
    private const string BandcampSign = "M0 18.75l7.437-13.5H24l-7.438 13.5H0z";

    // Soulseek has no sign of one color: two arrows, files that go both ways.
    private const string SoulseekSign = "M12 0a12 12 0 1 0 0 24A12 12 0 0 0 12 0ZM8.2 5.2l4.6 4.3H9.5v7.2H6.9V9.5H3.6ZM15.8 18.8l-4.6-4.3h3.3V7.3h2.6v7.2h3.3Z";

    private static readonly Dictionary<string, (Geometry Sign, IBrush Color)> Signs = [];

    /// <summary>
    /// Creates the sign.
    /// </summary>
    /// <param name="source">
    /// The ID or the name of the source.
    /// </param>
    /// <param name="size">
    /// The side, in dp.
    /// </param>
    /// <param name="badge">
    /// The glyph of the badge, or <see langword="null"/>.
    /// </param>
    internal SourceIcon(string source, double size, string? badge = null)
    {
        Width = Height = size;
        VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Source = source;
        if (Find(source) is { } known)
        {
            var sign = new Path
            {
                Data = known.Sign, Fill = known.Color, Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            // The canvas keeps the proportions of the sign inside its square.
            Children.Add(new Viewbox { Child = new Panel { Width = 24, Height = 24, Children = { sign } } });
        }
        else
        {
            Children.Add(new PmIcon { Text = Icons.Cloud, FontSize = size });
        }

        if (badge is null)
        {
            return;
        }

        var mark = new PmIcon { Text = badge, FontSize = Math.Round(size * 0.55) };
        mark.Role(TextBlock.ForegroundProperty, "Text.Primary");
        var plate = new Border
        {
            Name = "SourceBadge",
            Width = Math.Round(size * 0.7),
            Height = Math.Round(size * 0.7),
            CornerRadius = new CornerRadius(size),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -size * 0.3, -size * 0.2),
            Child = mark,
        };
        plate.Role(Border.BackgroundProperty, "Surface3");
        Children.Add(plate);
    }

    /// <summary>
    /// The source of the sign.
    /// </summary>
    internal string Source { get; }

    /// <summary>
    /// Tells whether a source has a sign of its own.
    /// </summary>
    internal static bool Knows(string source) => Find(source) is not null;

    private static (Geometry Sign, IBrush Color)? Find(string source)
    {
        if (Signs.TryGetValue(source, out var ready))
        {
            return ready;
        }

        (string Data, string Color)? sign = source switch
        {
            InnerTubeSearchParser.SourceName or "YouTube Music" => (YouTubeMusicSign, "#FF0033"),
            "YouTube" => (YouTubeSign, "#FF0033"),
            SoundCloudParser.SourceName => (SoundCloudSign, "#FF5500"),
            SourceIds.Bandcamp => (BandcampSign, "#1DA0C3"),
            SourceIds.Soulseek => (SoulseekSign, "#3D8BEF"),
            _ => null,
        };
        return sign is { } found
            ? Signs[source] = (StreamGeometry.Parse(found.Data), new SolidColorBrush(Color.Parse(found.Color)).ToImmutable())
            : null;
    }
}
