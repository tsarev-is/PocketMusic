using PocketMusic.Home;

namespace PocketMusic.Shell;

/// <summary>
/// The roots registered from the start: «Главная». «Библиотека» and «Поиск» register their own.
/// </summary>
public static class ShellRoots
{
    /// <summary>
    /// Registers the root of «Главная».
    /// </summary>
    /// <param name="roots">
    /// The registry.
    /// </param>
    /// <param name="home">
    /// The root of «Главная».
    /// </param>
    /// <returns>
    /// The registry.
    /// </returns>
    public static TabRootRegistry Register(TabRootRegistry roots, HomeViewModel? home)
    {
        if (home is not null)
        {
            roots.Register(TabId.Home, () => new ShellPage(home, model => new HomeView((HomeViewModel)model)));
        }

        return roots;
    }
}
