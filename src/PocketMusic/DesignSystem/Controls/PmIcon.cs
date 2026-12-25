using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Displays an outlined or filled glyph from the bundled Material Symbols subsets.
/// </summary>
public sealed class PmIcon : TextBlock
{
    private static readonly FontFamily Outline = new("avares://PocketMusic/Assets/Icons#PocketMusic Symbols Outlined");
    private static readonly FontFamily Fill = new("avares://PocketMusic/Assets/Icons#PocketMusic Symbols Filled");

    /// <summary>
    /// Identifies the bindable IsFilled property.
    /// </summary>
    public static readonly StyledProperty<bool> IsFilledProperty = AvaloniaProperty.Register<PmIcon, bool>(nameof(IsFilled));

    /// <summary>
    /// Selects the filled glyph variant.
    /// </summary>
    public bool IsFilled { get => GetValue(IsFilledProperty); set => SetValue(IsFilledProperty, value); }

    /// <summary>
    /// Creates an outlined decorative symbol at the standard icon size.
    /// </summary>
    public PmIcon()
    {
        FontFamily = Outline;
        FontSize = 24;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
    }

    /// <summary>
    /// Colors the sign of a toggle: the accent while it is on.
    /// </summary>
    /// <param name="on">
    /// Whether it is.
    /// </param>
    internal void ShowOn(bool on)
    {
        if (HostFeatures.Current.IsPhone)
        {
            this.Role(ForegroundProperty, on ? "Accent" : "Text.Primary");
            return;
        }

        // On a computer the styles color the sign: a color set here would keep it from answering the pointer.
        Classes.Set("on", on);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsFilledProperty) FontFamily = IsFilled ? Fill : Outline;
    }
}
