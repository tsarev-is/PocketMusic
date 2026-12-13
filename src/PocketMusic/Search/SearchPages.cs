using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Shell;

namespace PocketMusic.Search;

/// <summary>
/// Registers the root of the «Поиск» tab.
/// </summary>
public static class SearchPages
{
    /// <summary>
    /// Makes the search screen the root of the «Поиск» tab.
    /// </summary>
    /// <param name="roots">
    /// The registry of tab roots.
    /// </param>
    /// <param name="model">
    /// The root of the tab; it lives as long as the process, so the query, the results and the scroll position survive a switch to
    /// another tab.
    /// </param>
    /// <returns>
    /// The registry.
    /// </returns>
    public static TabRootRegistry Root(TabRootRegistry roots, SearchViewModel model)
    {
        roots.Register(TabId.Search, () => new ShellPage(model, m => new SearchView((SearchViewModel)m)));
        return roots;
    }

    /// <summary>
    /// Makes the search screen the root of the «Поиск» tab, taking the view model from the container.
    /// </summary>
    /// <param name="roots">
    /// The registry of tab roots.
    /// </param>
    /// <param name="services">
    /// The container.
    /// </param>
    /// <returns>
    /// The registry.
    /// </returns>
    public static TabRootRegistry Root(TabRootRegistry roots, IServiceProvider services) =>
        Root(roots, services.GetRequiredService<SearchViewModel>());
}
