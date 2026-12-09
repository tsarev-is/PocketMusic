namespace PocketMusic.Shell;

/// <summary>
/// The three tabs of M1.
/// </summary>
public enum TabId
{
    /// <summary>
    /// «Главная».
    /// </summary>
    Home,

    /// <summary>
    /// «Поиск».
    /// </summary>
    Search,

    /// <summary>
    /// «Библиотека».
    /// </summary>
    Library,
}

/// <summary>
/// The root screen of a tab, for a repeated touch on the active tab.
/// </summary>
public interface ITabRoot
{
    /// <summary>
    /// Scrolls the root to its start.
    /// </summary>
    void ScrollToTop();
}

/// <summary>
/// The root of «Поиск» (implemented by the local search).
/// </summary>
public interface ISearchTabRoot : ITabRoot
{
    /// <summary>
    /// Focuses the query field, selects the query and raises the keyboard.
    /// </summary>
    void FocusQueryAndSelectAll();
}
