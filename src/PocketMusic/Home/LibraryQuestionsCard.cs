using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;

namespace PocketMusic.Home;

/// <summary>
/// The card at the top of Home with what the app leaves to the owner: copies, editions of an album, untidy names.
/// </summary>
internal sealed class LibraryQuestionsCard : Border
{
    internal LibraryQuestionsCard(LibraryQuestionsViewModel model)
    {
        Name = "LibraryQuestions";
        Margin = new Thickness(16, 0);
        Padding = new Thickness(16, 12);
        CornerRadius = new CornerRadius(10);
        this.Role(BackgroundProperty, "Surface.Card");
        var title = Ui.Text("", "Headline", 2);
        AutomationProperties.SetHeadingLevel(title, 2);
        var detail = Ui.Text("", "Subhead", 4);
        detail.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var open = Ui.Button(Strings.HomeQuestions_Open, model.Open, "primary");
        open.Name = "LibraryQuestionsOpen";
        var later = Ui.Button(Strings.Updates_Later, model.Later, "secondary");
        later.Name = "LibraryQuestionsLater";
        var answers = SettingsLayout.Answers(open, later);
        answers.Margin = new Thickness(0, 8, 0, 0);
        Child = new StackPanel { Spacing = 4, Children = { title, detail, answers } };
        Render();
        ViewLifetime.While(this, () =>
        {
            model.Changed += Render;
            model.StartObserving();
            Render();
        }, () =>
        {
            model.Changed -= Render;
            model.StopObserving();
        });

        void Render()
        {
            IsVisible = model.IsOffered;
            title.Text = model.Title;
            detail.Text = model.Detail;
        }
    }
}
