using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Opens a list of choices from a compact labeled button.
/// </summary>
public sealed class ChoiceChip : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    /// <summary>
    /// Connects a choice label to its selection action.
    /// </summary>
    public ChoiceChip(string label, Action showChoices)
    {
        Classes.Add("chip");
        Content = string.Format(Strings.ChoiceChip, label);
        AutomationProperties.SetName(this, label);
        Click += (_, _) => showChoices();
    }
}
