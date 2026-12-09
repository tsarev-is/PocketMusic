using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Toggles shuffle and exposes its current state in the button label.
/// </summary>
public sealed class ShuffleButton : Button
{
    private readonly PmIcon icon = new() { Text = Icons.Shuffle };
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// Gets or sets whether shuffle is active.
    /// </summary>
    public bool Shuffling
    {
        get => icon.IsFilled;
        set
        {
            icon.IsFilled = value;
            icon.Role(TextBlock.ForegroundProperty, value ? "Accent" : "Text.Primary");
            AutomationProperties.SetName(this, value ? Strings.ShuffleOn : Strings.ShuffleOff);
        }
    }

    /// <summary>
    /// Creates a shuffle toggle with shuffle initially off.
    /// </summary>
    public ShuffleButton()
    {
        Classes.Add("icon"); Content = icon; Shuffling = false;
        Click += (_, _) => Shuffling = !Shuffling;
    }
}
