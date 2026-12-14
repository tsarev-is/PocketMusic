using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Library;
using PocketMusic.Resources;
using PocketMusic.Recommendations;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Home;

/// <summary>
/// «Моё радио»: the subtitle is made from the artists when the page is built, in the language of that moment.
/// </summary>
/// <param name="First">
/// The first artist the radio starts from, <see langword="null"/> for the whole collection.
/// </param>
/// <param name="Second">
/// The second artist, if any.
/// </param>
internal sealed record MyRadioRef(string? First = null, string? Second = null) : NavRef
{
    /// <summary>
    /// The subtitle of the card and the page.
    /// </summary>
    internal string Subtitle => (First, Second) switch
    {
        (null, _) => Strings.Home_RadioFromCollection,
        (_, null) => Loc.Format(Strings.Home_RadioFromOne, First),
        _ => Loc.Format(Strings.Home_RadioFromTwo, First, Second),
    };
}

internal sealed class MyRadioView : UserControl
{
    internal MyRadioView(MyRadioRef target, RadioActions radio, RecommendationActions recommendations, MoodChipsViewModel? moods = null)
    {
        var content = new List<Control> { Ui.Paragraph(target.Subtitle, "Subhead"), PlaybackButtons.Play(radio.StartMine) };
        if (moods is not null)
        {
            content.Add(new MoodChips(moods, 0));
        }

        content.AddRange([SettingsLayout.Heading(RecommendationTexts.NoveltyTitle, "Title2", 2), new NoveltySlider(recommendations.Settings, recommendations.Run)]);
        Content = SettingsLayout.Page(EditionTexts.MyRadio, [.. content]);
    }
}
