using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays the active filter count and a reset action while filters are applied.
/// </summary>
public sealed class FilterChip : StackPanel
{
    /// <summary>
    /// Raised when the user opens filters or clears them.
    /// </summary>
    public event Action? OpenRequested, ResetRequested;

    /// <summary>
    /// Gets the button that opens the filter controls.
    /// </summary>
    public Button Filters { get; }

    /// <summary>
    /// Gets the reset button shown when at least one filter is active.
    /// </summary>
    public Button Reset { get; }

    /// <summary>
    /// Identifies the bindable ActiveCount property.
    /// </summary>
    public static readonly StyledProperty<int> ActiveCountProperty = AvaloniaProperty.Register<FilterChip, int>(
        nameof(ActiveCount), 0, validate: value => value >= 0);

    /// <summary>
    /// Gets or sets the number of applied filters.
    /// </summary>
    public int ActiveCount { get => GetValue(ActiveCountProperty); set => SetValue(ActiveCountProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActiveCountProperty) Refresh();
    }

    private void Refresh()
    {
        int count = ActiveCount;
        Filters.Content = count == 0 ? Strings.Filters : string.Format(Strings.FilterCount, count);
        AutomationProperties.SetName(Filters, count == 0 ? Strings.Filters : string.Format(Strings.FiltersActive, count));
        Filters.Classes.Set("selected", count > 0);
        Reset.IsVisible = count > 0;
    }

    /// <summary>
    /// Creates the filter and reset actions with an initial count of zero.
    /// </summary>
    public FilterChip()
    {
        Orientation = Orientation.Horizontal;
        Filters = Ui.Button("", () => OpenRequested?.Invoke(), "chip");
        Reset = Ui.Button(Strings.Reset, () => { ActiveCount = 0; ResetRequested?.Invoke(); }, "chip");
        Children.AddRange([Filters, Reset]);
        Refresh();
    }
}
