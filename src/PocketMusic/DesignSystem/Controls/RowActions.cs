using Avalonia.Automation;
using Avalonia.Controls;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// An action of a row a finger reaches by a swipe.
/// </summary>
/// <param name="Label">
/// What it does.
/// </param>
/// <param name="Run">
/// The action.
/// </param>
public sealed record RowAction(string Label, Action Run);

/// <summary>
/// Offers the swipes of a row to the screen reader: the Android host finds the row by its automation ID and adds the actions to the node, so
/// TalkBack has them in its menu of actions. Avalonia has no property for the actions of a control.
/// </summary>
public static class RowActions
{
    private const string Prefix = "pm-row:";
    private static readonly Dictionary<string, Func<IReadOnlyList<RowAction>>> Shown = new(StringComparer.Ordinal);
    private static long _last;

    /// <summary>
    /// Offers the actions while the control is on the screen.
    /// </summary>
    /// <param name="control">
    /// The control the screen reader stops at.
    /// </param>
    /// <param name="actions">
    /// Reads the actions the row has at the moment.
    /// </param>
    public static void Attach(Control control, Func<IReadOnlyList<RowAction>> actions)
    {
        var id = Prefix + ++_last;
        AutomationProperties.SetAutomationId(control, id);
        control.AttachedToVisualTree += (_, _) => Shown[id] = actions;
        control.DetachedFromVisualTree += (_, _) => Shown.Remove(id);
    }

    /// <summary>
    /// Reads the actions of a row.
    /// </summary>
    /// <param name="automationId">
    /// The automation ID of a node (Android: the end of its view ID resource name).
    /// </param>
    /// <returns>
    /// The actions, none when the node is not such a row.
    /// </returns>
    public static IReadOnlyList<RowAction> Of(string? automationId)
    {
        var at = automationId?.IndexOf(Prefix, StringComparison.Ordinal) ?? -1;
        return at >= 0 && Shown.TryGetValue(automationId![at..], out var actions) ? actions() : [];
    }
}
