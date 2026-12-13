using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Home;

/// <summary>
/// The row of the moods. Without a model of the sound, and without a track for any mood, it takes no place.
/// </summary>
internal sealed class MoodChips : Panel
{
    private readonly MoodChipsViewModel _model;
    private readonly Dictionary<RadioMood, Chip> _chips = [];
    private bool _allowed = true;

    internal MoodChips(MoodChipsViewModel model, double edge = 16)
    {
        _model = model;
        Name = "MoodChips";
        MinHeight = 48;
        foreach (var mood in Enum.GetValues<RadioMood>())
        {
            var chip = new Chip(RecommendationTexts.Mood(mood)) { Name = "Mood" + mood, SpokenName = selected => RecommendationTexts.MoodName(mood, selected) };
            chip.SelectionChanged += selected => _ = model.ToggleAsync(mood);
            _chips[mood] = chip;
        }

        var strip = new ChipStrip(_chips.Values);
        ((StackPanel)strip.Content!).Margin = new Thickness(edge, 0);
        AutomationProperties.SetName(strip, RecommendationTexts.Moods);
        Children.Add(strip);
        Refresh();
        ViewLifetime.Observe(this, model, _ => Refresh());
        ViewLifetime.While(this, model.StartObserving, model.StopObserving);
    }

    /// <summary>
    /// Whether the screen has a place for the row at all.
    /// </summary>
    internal bool IsAllowed
    {
        get => _allowed;
        set
        {
            _allowed = value;
            Refresh();
        }
    }

    private void Refresh()
    {
        IsVisible = _allowed && _model.HasRow;
        foreach (var (mood, chip) in _chips)
        {
            chip.IsVisible = _model.Available.Contains(mood);
            chip.SetSelected(_model.Selected == mood);
        }
    }
}
