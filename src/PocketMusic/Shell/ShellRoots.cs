using PocketMusic.Home;

namespace PocketMusic.Shell;

/// <summary>
/// The roots the app has today: «Главная» and the overview of «Библиотека». «Поиск» keeps its title until the local search.
/// </summary>
public static class ShellRoots
{
    /// <summary>
    /// Registers the roots.
    /// </summary>
    /// <param name="roots">
    /// The registry.
    /// </param>
    /// <param name="home">
    /// The root of «Главная».
    /// </param>
    /// <param name="library">
    /// The root of «Библиотека».
    /// </param>
    /// <returns>
    /// The registry.
    /// </returns>
    public static TabRootRegistry Register(TabRootRegistry roots, HomeViewModel? home, LibraryRootViewModel? library)
    {
        if (home is not null)
        {
            roots.Register(TabId.Home, () => new ShellPage(home, model => new HomeView((HomeViewModel)model)));
        }

        if (library is not null)
        {
            roots.Register(TabId.Library, () => new ShellPage(library, model => new LibraryRootView((LibraryRootViewModel)model)));
        }

        return roots;
    }
}
