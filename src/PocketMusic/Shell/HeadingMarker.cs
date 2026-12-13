using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace PocketMusic.Shell;

/// <summary>
/// Marks every control with a heading level by an automation id, so the Android host can tell TalkBack it is a heading
/// (AvaloniaUI #23142: Avalonia 12.2 does not pass the heading level on).
/// </summary>
public static class HeadingMarker
{
    /// <summary>
    /// The prefix of a marked automation id.
    /// </summary>
    public const string Prefix = "pm-heading:";

    private static bool _installed;

    /// <summary>
    /// Starts marking headings; controls with their own automation id keep it and are not marked.
    /// </summary>
    public static void Install()
    {
        if (_installed)
        {
            return;
        }

        _installed = true;
        AutomationProperties.HeadingLevelProperty.Changed.AddClassHandler<Control>((control, e) => Mark(control, e.GetNewValue<int>()));
    }

    /// <summary>
    /// Checks whether an automation id carries the heading mark.
    /// </summary>
    /// <param name="automationId">
    /// The automation id, or the node's view id.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a heading.
    /// </returns>
    public static bool IsMarked(string? automationId) => automationId?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Marks or unmarks one control.
    /// </summary>
    /// <param name="control">
    /// The control.
    /// </param>
    /// <param name="level">
    /// Its heading level; 0 is not a heading.
    /// </param>
    public static void Mark(Control control, int level)
    {
        var current = AutomationProperties.GetAutomationId(control);
        if (level > 0 && current is null)
        {
            AutomationProperties.SetAutomationId(control, Prefix + level + ":" + (control.Name ?? string.Empty));
        }
        else if (level <= 0 && IsMarked(current))
        {
            control.ClearValue(AutomationProperties.AutomationIdProperty);
        }
    }
}
