using PocketMusic.ViewModels;

namespace PocketMusic.Shell;

/// <summary>
/// Where the navigator opens pages: the shell.
/// </summary>
public interface INavigationHost
{
    /// <summary>
    /// Closes «Сейчас играет» if it is open and opens the page in the stack of the current tab.
    /// </summary>
    /// <param name="page">
    /// The page.
    /// </param>
    void Show(ShellPage page);
}

/// <summary>
/// The app's <see cref="INavigator"/>: page factories from <see cref="PageRegistry"/>, pages shown by the shell.
/// </summary>
public sealed class ShellNavigator(PageRegistry pages) : INavigator, IImportNavigator
{
    /// <summary>
    /// Gets or sets the shell; set when the shell is created.
    /// </summary>
    public INavigationHost? Host { get; set; }

    /// <summary>
    /// Gets the page factories.
    /// </summary>
    public PageRegistry Pages => pages;

    /// <inheritdoc />
    bool IImportNavigator.CanOpen => CanOpen(new RecentlyAddedRef()) || CanOpen(new AlbumRef(0));

    /// <inheritdoc />
    public bool CanOpen(NavRef target)
    {
        return pages.CanCreate(target);
    }

    /// <inheritdoc />
    public bool Open(NavRef target)
    {
        if (Host is not { } host || pages.Create(target) is not { } page)
        {
            return false;
        }

        host.Show(page);
        return true;
    }

    /// <summary>
    /// «Открыть» after an import: the album when all the tracks are from one album, «Недавно добавлено» otherwise.
    /// </summary>
    /// <param name="trackIds">
    /// The imported tracks.
    /// </param>
    /// <param name="releaseIds">
    /// Their albums.
    /// </param>
    public void OpenTracks(IReadOnlyList<long> trackIds, IReadOnlyList<long> releaseIds)
    {
        if (releaseIds.Count == 1 && Open(new AlbumRef(releaseIds[0])))
        {
            return;
        }

        Open(new RecentlyAddedRef(trackIds));
    }
}
