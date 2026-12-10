namespace PocketMusic.Shell;

/// <summary>
/// A page that should leave the tab stack once its work is finished, so returning to the tab shows the tab again.
/// </summary>
public interface IDismissOnReturn
{
    /// <summary>
    /// Gets whether the page has finished and should close when the owner leaves it or selects its tab.
    /// </summary>
    bool DismissOnReturn { get; }

    /// <summary>
    /// Returns the page to its start, so the next open does not show the finished result.
    /// </summary>
    void Dismiss();
}
