using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.DesignSystem.Controls;

internal sealed class EditionCard : MediaCard
{
    internal const int Edge = 160;
    internal const int ReservedHeight = 260;
    internal Image Mosaic { get; } = new() { Stretch = Stretch.UniformToFill };
    internal Color Tint { get; }

    internal EditionCard(EditionState state, DateOnly today, bool large, bool wide = false) : base(state.Title)
    {
        Name = "EditionCard";
        Tag = state;
        Width = wide ? double.NaN : Edge;
        MinHeight = wide ? Edge : ReservedHeight;
        KeepPicture();
        VerticalContentAlignment = VerticalAlignment.Top;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var (caption, glyph, tint, description) = Look(state);
        Tint = tint;
        var cover = new Grid { Width = Edge, Height = Edge, Background = new SolidColorBrush(Tint) };
        cover.Children.Add(Mosaic);
        cover.Children.Add(new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = [new(Color.FromArgb(38, 255, 255, 255), 0), new(Color.FromArgb(240, Tint.R, Tint.G, Tint.B), .7), new(Tint, 1)],
            },
        });
        cover.Children.Add(new Border { Classes = { "artwork-feedback" } });
        cover.Children.Add(new Border
        {
            Background = new SolidColorBrush(Tint), Width = 32, Height = 32, CornerRadius = new(16), Margin = new(8),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Child = new PmIcon { Text = glyph, Foreground = Brushes.White },
        });
        var title = Ui.Text(caption, "Title1");
        title.Foreground = Brushes.White;
        cover.Children.Add(new Viewbox
        {
            Child = title, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new(10),
        });

        var date = state.Hour is { } hour
            ? Loc.Format(Strings.Recommendations_UpdatedAt, EditionTexts.Hour(hour))
            : Loc.Format(Strings.Recommendations_UpdatedOn, Week[(int)state.Day!.Value.DayOfWeek]);
        var status = state.Delayed ? Strings.Recommendations_UpdateDelayed : date;
        var labels = new StackPanel { Margin = new(10, 6, 10, 10), Spacing = 2 };
        if (state.IsNew)
        {
            var dot = new Border { Width = 8, Height = 8, CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Center };
            dot.Role(Border.BackgroundProperty, "Accent");
            var badge = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 6 };
            badge.Place(dot, 0);
            badge.Place(Ui.Paragraph(Strings.Recommendations_NewEditionBadge, "Caption"), 1);
            labels.Children.Add(badge);
        }
        var detail = state.Subtitle ?? description;
        labels.Children.Add(large ? Ui.Paragraph(detail, "Subhead") : Ui.Text(detail, "Subhead", 2));
        if (state.FirstBySound)
        {
            var sound = Ui.Paragraph(EditionTexts.FirstBySound, "Caption");
            sound.Name = "FirstBySound";
            labels.Children.Add(sound);
        }
        var updated = Ui.Paragraph(status, "Caption");
        updated.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        labels.Children.Add(updated);
        var layout = new Grid { ColumnDefinitions = new(wide ? "Auto,*" : "*"), RowDefinitions = new(wide ? "Auto" : "Auto,Auto") };
        layout.Place(new Border { CornerRadius = new(10), ClipToBounds = true, Child = cover, VerticalAlignment = VerticalAlignment.Top }, 0);
        layout.Place(labels, wide ? 1 : 0, wide ? 0 : 1);
        labels.VerticalAlignment = VerticalAlignment.Center;
        Content = layout;
        var spokenDate = state.Day == today && state.Hour is null ? Strings.Recommendations_UpdatedToday : date;
        AutomationProperties.SetName(this, Loc.Format(Strings.Recommendations_EditionName, state.Title) + ", " + (state.IsNew ? Strings.Recommendations_NewEdition + ", " : "") +
            (state.Delayed ? status + ", " : "") + spokenDate + (state.FirstBySound ? ", " + char.ToLowerInvariant(EditionTexts.FirstBySound[0]) + EditionTexts.FirstBySound[1..] : ""));
    }

    /// <summary>
    /// The face of a generated list on the pages that show it: its short name, sign, color and what it is.
    /// </summary>
    internal static (string Caption, string Glyph, Color Tint, string Description) Look(EditionState state)
    {
        var (caption, glyph, color, description) = state.List.Generator switch
        {
            RecommendationSurfaces.ReleaseRadar => (Strings.Recommendations_CardReleaseRadar, Icons.Album, "#643176", Strings.Recommendations_CardReleaseRadarHint),
            RecommendationSurfaces.WeeklyDiscoveries => (Strings.Recommendations_CardDiscoveries, Icons.Headphones, "#165965", Strings.Recommendations_CardDiscoveriesHint),
            RecommendationSurfaces.ForgottenFavorites => (Strings.Recommendations_CardForgotten, Icons.Restore, "#624239", Strings.Recommendations_CardForgottenHint),
            RecommendationSurfaces.OnRepeat => (state.Title, Icons.Repeat, "#38487A", Strings.Recommendations_CardOnRepeatHint),
            RecommendationSurfaces.FavoritesMix => (Strings.Recommendations_CardFavorites, Icons.Favorite, "#782C52", Strings.Recommendations_CardFavoritesHint),
            RecommendationSurfaces.WeeklyMood => (Strings.Recommendations_CardMood, Icons.MusicNote, "#4E3A6E", Strings.Recommendations_CardMoodHint),
            RecommendationSurfaces.RightNow => (Strings.Recommendations_CardRightNow, Icons.Timer, "#1F5A4A", Strings.Recommendations_CardRightNowHint),
            _ => (state.Title, Icons.GraphicEq, MixColors[Math.Clamp(state.Slot - 1, 0, MixColors.Length - 1)], Strings.Recommendations_CardMixHint),
        };
        return (caption, glyph, Color.Parse(color), description);
    }

    /// <summary>
    /// The small picture of a generated list in a row.
    /// </summary>
    internal static Border Tile(string glyph, Color tint) => new()
    {
        Width = 48, Height = 48, CornerRadius = new(8), Background = new SolidColorBrush(tint),
        Child = new PmIcon { Text = glyph, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };

    private static readonly string[] MixColors = ["#344574", "#75314C", "#176356", "#6F4420", "#4C3378", "#255470"];
    private static string[] Week =>
    [
        Strings.Recommendations_WeekSun, Strings.Recommendations_WeekMon, Strings.Recommendations_WeekTue, Strings.Recommendations_WeekWed,
        Strings.Recommendations_WeekThu, Strings.Recommendations_WeekFri, Strings.Recommendations_WeekSat,
    ];
}

/// <summary>
/// The place of a list that has no edition yet: what it is and when it comes. A touch opens its page.
/// </summary>
internal sealed class EditionHintCard : MediaCard
{
    internal EditionHintCard(EditionList list, string text) : base(Loc.Format(Strings.Recommendations_EditionHint, list.Title, text))
    {
        Name = "EditionHintCard";
        Tag = list;
        Width = EditionCard.Edge;
        MinHeight = EditionCard.ReservedHeight;
        VerticalContentAlignment = VerticalAlignment.Center;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var title = Ui.Paragraph(list.Title, "Headline");
        var detail = Ui.Paragraph(text, "Subhead");
        detail.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        title.TextAlignment = detail.TextAlignment = TextAlignment.Center;
        Content = new StackPanel { Margin = new(12), Spacing = 8, Children = { title, detail } };
    }
}

internal sealed class RadioCard : Grid
{
    internal Border Mosaic { get; } = new();
    internal const int ReservedHeight = 112;
    internal static readonly Color Tint = Color.Parse("#344574");

    internal RadioCard(string subtitle, Action open, Action play)
    {
        Margin = new(16, 0);
        MinHeight = ReservedHeight;
        var labels = new StackPanel
        {
            Margin = new(16, 12, 88, 12), Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
            Children = { Ui.Paragraph(EditionTexts.MyRadio, "Headline"), Ui.Paragraph(subtitle, "Subhead") },
        };
        foreach (var label in labels.Children.OfType<TextBlock>()) label.Foreground = Brushes.White;
        var body = new MediaCard(Loc.Format(Strings.Recommendations_OpenMyRadio, EditionTexts.MyRadio, char.ToLowerInvariant(subtitle[0]) + subtitle[1..]))
        {
            Name = "OpenMyRadio", VerticalContentAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new Border
            {
                CornerRadius = new(10), ClipToBounds = true, Background = new SolidColorBrush(Tint),
                Child = new Grid
                {
                    Children =
                    {
                        Mosaic, new Border { Background = new SolidColorBrush(Colors.Black, .60) },
                        new Border { Classes = { "artwork-feedback" } }, labels,
                    },
                },
            },
        };
        body.KeepPicture();
        body.Click += (_, _) => open();
        var button = Ui.IconButton(Icons.PlayArrow, Strings.Recommendations_PlayMyRadio, play);
        button.Role(Button.BackgroundProperty, "Accent");
        button.Role(Button.ForegroundProperty, "Accent.Label");
        ((PmIcon)button.Content!).IsFilled = true;
        button.Name = "PlayMyRadio";
        button.Width = button.Height = 56;
        button.Padding = default;
        button.CornerRadius = new(28);
        button.Margin = new(0, 0, 16, 0);
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.VerticalAlignment = VerticalAlignment.Center;
        Children.AddRange([body, button]);
    }
}

internal sealed class ShelfHint : Grid
{
    internal ShelfHint(string text, string action, Action click, string? help = null)
    {
        ColumnDefinitions = new("*,Auto");
        ColumnSpacing = 8;
        var label = Ui.Paragraph(text, "Headline");
        label.VerticalAlignment = VerticalAlignment.Center;
        label.MaxLines = 1;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        this.Place(label, 0);
        var button = Ui.Button(action, click, "chip");
        if (help is not null)
        {
            AutomationProperties.SetHeadingLevel(label, 2);
            AutomationProperties.SetHelpText(button, help);
        }
        this.Place(button, 1);
    }
}
