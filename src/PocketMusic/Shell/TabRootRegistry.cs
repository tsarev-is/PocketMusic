namespace PocketMusic.Shell;

/// <summary>
/// The root screens of the tabs, registered by the changes that own them (home: the shell; search: the local search; library:
/// the library screens). A tab without a registered root shows its title only.
/// </summary>
public sealed class TabRootRegistry
{
    private readonly Dictionary<TabId, Func<ShellPage>> _roots = [];

    /// <summary>
    /// Registers the root of a tab.
    /// </summary>
    /// <param name="tab">
    /// The tab.
    /// </param>
    /// <param name="create">
    /// Creates the root page.
    /// </param>
    public void Register(TabId tab, Func<ShellPage> create)
    {
        _roots[tab] = create;
    }

    /// <summary>
    /// Creates the root of a tab.
    /// </summary>
    /// <param name="tab">
    /// The tab.
    /// </param>
    /// <returns>
    /// The registered root, or a page with the tab's title.
    /// </returns>
    public ShellPage Create(TabId tab)
    {
        return _roots.TryGetValue(tab, out var create) ? create() : TitleOnlyRoot.Page(tab);
    }
}
