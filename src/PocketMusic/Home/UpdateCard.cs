using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;

namespace PocketMusic.Home;

/// <summary>
/// The card of a new version of the app at the top of Home: the version, its state, the next step and «Позже».
/// </summary>
internal sealed class UpdateCard : Border
{
    private readonly AppUpdateViewModel _model;
    private readonly TextBlock _title = Ui.Text("", "Headline", 2), _detail = Ui.Text("", "Subhead", 2);
    private readonly Button _action, _later;

    internal UpdateCard(AppUpdateViewModel model)
    {
        _model = model;
        Name = "UpdateCard";
        Margin = new Thickness(16, 0);
        Padding = new Thickness(16, 12);
        CornerRadius = new CornerRadius(10);
        this.Role(BackgroundProperty, "Surface.Card");
        _action = Ui.Button("", async () => await model.RunAsync(), "primary");
        _action.Name = "UpdateAction";
        _later = Ui.Button(Strings.Updates_Later, model.Dismiss, "secondary");
        _later.Name = "UpdateLater";
        _detail.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetHeadingLevel(_title, 2);
        AutomationProperties.SetLiveSetting(_detail, AutomationLiveSetting.Polite);
        Child = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                _title, _detail,
                new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 8, 0, 0), Children = { _action, _later } },
            },
        };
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
    }

    private void Render()
    {
        IsVisible = _model.IsOffered;
        _title.Text = _model.Title;
        _detail.Text = _model.Detail;
        _action.Content = _model.Action;
        _action.IsVisible = _model.Action is not null;
    }
}
