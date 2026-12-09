using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Cycles through the available repeat modes.
/// </summary>
public sealed class RepeatModeButton : Button
{
    private readonly PmIcon icon = new();
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// Gets or sets the active repeat setting.
    /// </summary>
    public RepeatMode Mode
    {
        get;
        set
        {
            field = value;
            icon.Text = value == RepeatMode.One ? Icons.RepeatOne : Icons.Repeat;
            icon.IsFilled = value != RepeatMode.Off;
            icon.Role(TextBlock.ForegroundProperty, icon.IsFilled ? "Accent" : "Text.Primary");
            AutomationProperties.SetName(this, value switch
            { RepeatMode.All => Strings.RepeatAll, RepeatMode.One => Strings.RepeatOne, _ => Strings.RepeatOff });
        }
    }

    /// <summary>
    /// Creates a repeat toggle with repeat initially off.
    /// </summary>
    public RepeatModeButton()
    {
        Classes.Add("icon"); Content = icon; Mode = RepeatMode.Off;
        Click += (_, _) => Mode = Mode switch
        { RepeatMode.Off => RepeatMode.All, RepeatMode.All => RepeatMode.One, _ => RepeatMode.Off };
    }
}
