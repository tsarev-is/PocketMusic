using Avalonia.Automation;
using Avalonia.Controls;

namespace PocketMusic.Shell;

/// <summary>
/// Names what a touch on a control does, for the screen reader: the Android host reads the mark from the automation ID of the node
/// and gives the click action that label, so TalkBack says «Коснитесь дважды, чтобы перемотать к строке» instead of the generic
/// «активировать». Avalonia has no property for the label of an action.
/// </summary>
public static class ActionMarker
{
    /// <summary>
    /// The prefix of the automation ID that carries the label.
    /// </summary>
    public const string Prefix = "pm-action:";

    /// <summary>
    /// Sets or removes the label of the action of a control.
    /// </summary>
    /// <param name="control">
    /// The control a touch acts on.
    /// </param>
    /// <param name="label">
    /// What the touch does («Перемотать к строке»); <see langword="null"/> or empty when it does nothing special.
    /// </param>
    public static void Set(Control control, string? label)
    {
        var current = AutomationProperties.GetAutomationId(control);
        if (!string.IsNullOrEmpty(label))
        {
            var id = Prefix + label;
            if (current != id)
            {
                AutomationProperties.SetAutomationId(control, id);
            }
        }
        else if (current?.StartsWith(Prefix, StringComparison.Ordinal) == true)
        {
            control.ClearValue(AutomationProperties.AutomationIdProperty);
        }
    }

    /// <summary>
    /// Reads the label out of an automation ID.
    /// </summary>
    /// <param name="automationId">
    /// The automation ID of a node (Android: the end of its view ID resource name).
    /// </param>
    /// <returns>
    /// The label, or <see langword="null"/> when the ID carries none.
    /// </returns>
    public static string? LabelOf(string? automationId)
    {
        var at = automationId?.IndexOf(Prefix, StringComparison.Ordinal) ?? -1;
        return at < 0 ? null : automationId![(at + Prefix.Length)..];
    }
}
