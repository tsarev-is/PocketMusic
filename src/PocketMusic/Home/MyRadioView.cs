using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Recommendations;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Home;

internal sealed record MyRadioRef(string Subtitle) : NavRef;

internal sealed class MyRadioView : UserControl
{
    internal MyRadioView(MyRadioRef target, RadioActions radio, RecommendationActions recommendations)
    {
        Content = SettingsLayout.Page(EditionTexts.MyRadio,
            Ui.Paragraph(target.Subtitle, "Subhead"),
            Ui.Button(EditionTexts.Play, radio.StartMine, "primary"),
            SettingsLayout.Heading(RecommendationTexts.NoveltyTitle, "Title2", 2),
            new NoveltySlider(recommendations.Settings, recommendations.Run));
    }
}
