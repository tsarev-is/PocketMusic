using Avalonia.Automation;
using Avalonia.Controls;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Toggles a labeled selection and exposes its state to assistive technology.
/// </summary>
public sealed class Chip : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    private readonly string label;

    /// <summary>
    /// Gets the chip's current selection state.
    /// </summary>
    public bool Selected { get; private set; }

    /// <summary>
    /// Raised with the new selection after a click.
    /// </summary>
    public event Action<bool>? SelectionChanged;

    /// <summary>
    /// Creates a labeled chip with the supplied initial state.
    /// </summary>
    public Chip(string label, bool selected = false)
    {
        this.label = label;
        Classes.Add("chip");
        SetSelected(selected);
        Click += (_, _) => { SetSelected(!Selected); SelectionChanged?.Invoke(Selected); };
    }

    /// <summary>
    /// Updates the appearance and accessible label for the supplied selection state.
    /// </summary>
    public void SetSelected(bool selected)
    {
        Selected = selected;
        Classes.Set("selected", selected);
        Content = selected ? string.Format(Strings.SelectedChip, label) : label;
        AutomationProperties.SetName(this, selected ? string.Format(Strings.ActionState, label, Strings.Selected) : label);
    }
}
