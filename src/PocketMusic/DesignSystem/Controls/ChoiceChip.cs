using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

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
    public ChoiceChip(string label, Action showChoices) : this(label, showChoices, "Body")
    {
    }

    internal ChoiceChip(string label, Action showChoices, string textStyle)
    {
        Classes.Add("chip");
        var icon = new PmIcon { Text = Icons.ExpandMore, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var caption = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 4 };
        caption.Place(Ui.Text(label, textStyle), 0);
        caption.Place(icon, 1);
        Content = caption;
        AutomationProperties.SetName(this, label);
        Click += (_, _) => showChoices();
    }
}
