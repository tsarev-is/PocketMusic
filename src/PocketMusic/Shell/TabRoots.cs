using PocketMusic.Search;

namespace PocketMusic.Shell;

/// <summary>
/// The tabs of the bottom bar: three of M1 and «Загрузки» of M2.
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

    /// <summary>
    /// «Загрузки».
    /// </summary>
    Downloads,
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
    /// The current text of the search field.
    /// </summary>
    string Query { get; }

    /// <summary>
    /// Focuses the query field, selects the query and raises the keyboard.
    /// </summary>
    void FocusQueryAndSelectAll();
}

/// <summary>
/// A tab root with a number on the icon of its tab (the active downloads of «Загрузки»).
/// </summary>
public interface ITabBadge
{
    /// <summary>
    /// Gets the number; the circle is hidden at zero.
    /// </summary>
    int BadgeCount { get; }

    /// <summary>
    /// Raised when <see cref="BadgeCount"/> changes.
    /// </summary>
    event EventHandler? BadgeCountChanged;
}

/// <summary>
/// A tab root that asks the shell to open another tab («Найти музыку» of «Загрузки» opens «Поиск»).
/// </summary>
public interface ITabRequests
{
    /// <summary>
    /// Raised when the root asks to open «Поиск» in the mode «Найти и скачать».
    /// </summary>
    event EventHandler? FindAndDownloadRequested;
}

/// <summary>
/// The artist name available from the shared channel address.
/// </summary>
public sealed class ChannelLookupEventArgs(string? artist) : EventArgs
{
    /// <summary>
    /// The artist to look up, if known.
    /// </summary>
    public string? Artist { get; } = artist;
}

/// <summary>
/// A search root that accepts explicit channel lookups.
/// </summary>
public interface IChannelLookupRoot
{
    /// <summary>
    /// Opens artist search with the supplied name or an empty field.
    /// </summary>
    Task FindArtistAsync(string? artist);
}

/// <summary>
/// The root of «Поиск» that has the mode «Найти и скачать».
/// </summary>
public interface IFindAndDownloadRoot : ISearchTabRoot
{
    /// <summary>
    /// Switches to «Найти и скачать» and focuses the query field without sending a request.
    /// </summary>
    void EnterFindAndDownload();

    /// <summary>
    /// Opens the network search and submits the supplied intent.
    /// </summary>
    /// <param name="intent">
    /// The query, chip, and the copy that prompted the search, when known.
    /// </param>
    Task SearchFromIntentAsync(SearchIntent intent);
}
