using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Shell;

namespace PocketMusic.Downloads;

/// <summary>
/// The sign-in of a source («Войти» of a download that waits with «Нужен вход»). The page is registered by the source that has
/// one; after a successful sign-in it calls <see cref="Core.Acquisition.DownloadCoordinator.SignedInAsync"/>.
/// </summary>
/// <param name="Source">
/// The source, as the jobs name it.
/// </param>
public sealed record SourceSignInRef(string Source) : NavRef;

/// <summary>
/// Registers the root of the «Загрузки» tab.
/// </summary>
public static class DownloadsPages
{
    /// <summary>
    /// Makes the list of downloads the root of the «Загрузки» tab.
    /// </summary>
    /// <param name="roots">
    /// The registry of tab roots.
    /// </param>
    /// <param name="model">
    /// The root of the tab; it lives as long as the process, so the segment, the open albums and the scroll position survive a
    /// switch to another tab.
    /// </param>
    /// <returns>
    /// The registry.
    /// </returns>
    public static TabRootRegistry Root(TabRootRegistry roots, DownloadsViewModel model)
    {
        roots.Register(TabId.Downloads, () => new ShellPage(model, m => new DownloadsView((DownloadsViewModel)m), availableWithoutCollection: true));
        return roots;
    }

    /// <summary>
    /// Makes the list of downloads the root of the «Загрузки» tab, taking the view model from the container.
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
        Root(roots, services.GetRequiredService<DownloadsViewModel>());
}
