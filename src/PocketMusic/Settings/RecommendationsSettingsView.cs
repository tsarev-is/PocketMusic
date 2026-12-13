using PocketMusic.Recommendations;
using PocketMusic.Texts;

namespace PocketMusic.Settings;

/// <summary>
/// Shows the recommendation preferences.
/// </summary>
internal sealed class RecommendationsSettingsView : SettingsPageView
{
    internal RecommendationsSettingsView(SettingsViewModel model) : base(model, SettingsParts.None)
    {
        Content = model.Recommendations is { } recommendations
            ? SettingsLayout.CardPage(RecommendationTexts.Title, new RecommendationSettingsGroup(recommendations))
            : SettingsLayout.CardPage(RecommendationTexts.Title);
    }
}
