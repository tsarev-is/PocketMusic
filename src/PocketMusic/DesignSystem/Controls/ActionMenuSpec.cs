using Avalonia.Controls;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// Filters and groups available context actions with destructive actions last.
/// </summary>
public static class ActionMenuSpec
{
    /// <summary>
    /// Returns applicable actions grouped for display with destructive actions last.
    /// </summary>
    public static IReadOnlyList<MenuAction[]> Build(IEnumerable<IEnumerable<MenuAction>> source)
    {
        var groups = source.Select(g => g.Where(a => a.IsApplicable).ToArray()).ToArray();
        // Preserve the original dividers when destructive actions already form the suffix.
        var visible = groups.SelectMany(group => group);
        if (!visible.SkipWhile(action => !action.IsDestructive).Any(action => !action.IsDestructive))
            return groups.Where(group => group.Length > 0).ToArray();
        return new[] { false, true }.SelectMany(destructive => groups
            .Select(g => g.Where(a => a.IsDestructive == destructive).ToArray()).Where(g => g.Length > 0)).ToArray();
    }
}
