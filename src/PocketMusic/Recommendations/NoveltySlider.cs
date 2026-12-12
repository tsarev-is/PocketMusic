using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Texts;

namespace PocketMusic.Recommendations;

/// <summary>
/// The slider between the familiar and the new, in steps of 10 %. The same setting stands in the menu of the home screen, on the screen
/// of the radio and in the settings; a change applies at once.
/// </summary>
internal sealed class NoveltySlider : StackPanel
{
    private readonly TextBlock _value = Ui.Text(string.Empty, "Headline", 2);
    private readonly Slider _slider = new()
    {
        Name = "NoveltySlider",
        Minimum = 0,
        Maximum = 100,
        TickFrequency = RecommendationSettings.NoveltyStep,
        SmallChange = RecommendationSettings.NoveltyStep,
        LargeChange = RecommendationSettings.NoveltyStep,
        IsSnapToTickEnabled = true,
    };

    private readonly Button _less, _more;

    internal NoveltySlider(ISettingsStore settings, Action<Func<Task>> run)
    {
        Spacing = 4;
        _value.Name = "NoveltyValue";
        _value.HorizontalAlignment = HorizontalAlignment.Center;
        _value.TextAlignment = Avalonia.Media.TextAlignment.Center;

        // The slider itself speaks the value: a second element with the same words would only repeat it.
        AutomationProperties.SetAccessibilityView(_value, AccessibilityView.Raw);
        _less = Ui.IconButton(Icons.Remove, RecommendationTexts.Less, () => _slider.Value -= RecommendationSettings.NoveltyStep);
        _more = Ui.IconButton(Icons.Add, RecommendationTexts.More, () => _slider.Value += RecommendationSettings.NoveltyStep);
        _slider.Value = settings.Get(RecommendationSettings.Novelty);
        Show();
        _slider.ValueChanged += (_, _) =>
        {
            Show();
            run(() => settings.SetAsync(RecommendationSettings.Novelty, Percent));
        };
        var buttons = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8 };
        buttons.Place(_less, 0);
        buttons.Place(_value, 1);
        buttons.Place(_more, 2);
        Children.Add(_slider);
        Children.Add(buttons);
    }

    private int Percent => RecommendationSettings.ClampNovelty((int)Math.Round(_slider.Value));

    /// <summary>
    /// Keeps a drag of the slider from pulling the sheet down.
    /// </summary>
    internal void StandIn(BottomSheet sheet) =>
        _slider.AddHandler(InputElement.PointerPressedEvent, (_, _) => sheet.CancelDismissGesture(), RoutingStrategies.Tunnel);

    private void Show()
    {
        _value.Text = RecommendationTexts.Novelty(Percent);
        AutomationProperties.SetName(_slider, _value.Text);
        _less.IsEnabled = Percent > 0;
        _more.IsEnabled = Percent < 100;
    }
}
