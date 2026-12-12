using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// The heading of a sheet with a line under it, read as one heading: the sheet focuses it when it opens, so it has to say both.
/// </summary>
public sealed class SheetTitle : StackPanel
{
    /// <summary>
    /// Creates the heading.
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="line">
    /// The line under the title.
    /// </param>
    /// <param name="spoken">
    /// What a screen reader says for both.
    /// </param>
    public SheetTitle(Control title, Control line, string spoken)
    {
        Children.Add(title);
        Children.Add(line);
        AutomationProperties.SetName(this, spoken);
        AutomationProperties.SetHeadingLevel(this, 1);
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new SheetTitlePeer(this);

    private sealed class SheetTitlePeer(SheetTitle owner) : ControlAutomationPeer(owner)
    {
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [];
    }
}
