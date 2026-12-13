using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;

namespace PocketMusic.Recommendations;

/// <summary>
/// «Почему этот трек»: the reason the app saved when it chose the track, what stands behind it, the way to the track it names, and the
/// reactions.
/// </summary>
internal static class WhySheet
{
    internal static BottomSheet Create(NeverTarget track, Explanation reason, MenuAction? like, IReadOnlyList<MenuAction> reactions, SheetHost host, SnackbarQueue messages)
    {
        var heading = Ui.Text(RecommendationTexts.WhyTitle, "Title2", 2);
        AutomationProperties.SetHeadingLevel(heading, 1);
        var subject = Ui.Text(track.Artist is { Length: > 0 } artist ? $"{track.Name} · {artist}" : track.Name, "Subhead", 2);
        subject.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var text = Ui.Paragraph(RecommendationTexts.Reason(reason), "Headline");
        text.Name = "WhyReason";
        var body = new StackPanel { Name = "WhyBody", Spacing = 4, Children = { text } };
        if (RecommendationTexts.Evidence(reason) is { } evidence)
        {
            var detail = Ui.Paragraph(evidence, "Subhead");
            detail.Name = "WhyEvidence";
            detail.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            body.Children.Add(detail);
        }

        body.Children.Add(ActionMenu.Rows(like is null ? [reactions] : [[like], reactions], host, messages));
        return new BottomSheet(new StackPanel { Children = { heading, subject } }, body);
    }
}
