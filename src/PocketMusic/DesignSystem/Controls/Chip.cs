using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Toggles a labeled selection and exposes its state to assistive technology.
/// </summary>
public sealed class Chip : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    private readonly string label;
    private Func<bool, string>? spokenName;
    private readonly PmIcon check = new() { Text = Icons.Check, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>
    /// Gets the chip's current selection state.
    /// </summary>
    public bool Selected { get; private set; }

    /// <summary>
    /// Gets or sets the accessible name for each selection state, when the label and «выбрано» are not enough.
    /// </summary>
    public Func<bool, string>? SpokenName
    {
        get => spokenName;
        set
        {
            spokenName = value;
            SetSelected(Selected);
        }
    }

    /// <summary>
    /// Raised with the new selection after a click.
    /// </summary>
    public event Action<bool>? SelectionChanged;

    /// <summary>
    /// Creates a labeled chip with the supplied initial state.
    /// </summary>
    public Chip(string label, bool selected = false) : this(label, selected, wrapLabel: false) { }

    internal Chip(string label, bool selected, bool wrapLabel)
    {
        this.label = label;
        Classes.Add("chip");
        var text = wrapLabel ? Ui.Paragraph(label) : Ui.Text(label);
        UseChipForeground(check);
        UseChipForeground(text);
        AutomationProperties.SetAccessibilityView(check, AccessibilityView.Raw);
        if (wrapLabel)
        {
            var face = new Grid { ColumnDefinitions = new("Auto,*") };
            face.Place(check, 0);
            face.Place(text, 1);
            check.Margin = new Thickness(0, 0, 6, 0);
            Content = face;
        }
        else
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { check, text } };
        }
        SetSelected(selected);
        Click += (_, _) => { SetSelected(!Selected); SelectionChanged?.Invoke(Selected); };
    }

    internal void UseChipForeground(TextBlock content) =>
        content.Bind(TextBlock.ForegroundProperty, this.GetObservable(ForegroundProperty));

    /// <summary>
    /// Updates the appearance and accessible label for the supplied selection state.
    /// </summary>
    public void SetSelected(bool selected)
    {
        using var transition = Ui.SuspendFillTransition(this, selected != Selected);
        Selected = selected;
        Classes.Set("selected", selected);
        check.IsVisible = selected;
        AutomationProperties.SetName(this, spokenName?.Invoke(selected) ?? (selected ? string.Format(Strings.ActionState, label, Strings.Selected) : label));
    }
}
