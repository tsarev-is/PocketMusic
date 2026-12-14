using PocketMusic.Shell;

namespace PocketMusic.Downloads;

/// <summary>
/// The page «Загрузки».
/// </summary>
/// <param name="Segment">
/// The segment it opens on; <see langword="null"/> keeps the last one, unless a download waits for the owner.
/// </param>
/// <param name="JobId">
/// The job whose row it shows, or <see langword="null"/>.
/// </param>
public sealed record DownloadsRef(DownloadSegment? Segment = null, long? JobId = null) : NavRef;

/// <summary>
/// The sign-in of a source («Войти» of a download that waits with «Нужен вход»). The page is registered by the source that has
/// one; after a successful sign-in it calls <see cref="Core.Acquisition.DownloadCoordinator.SignedInAsync"/>.
/// </summary>
/// <param name="Source">
/// The source, as the jobs name it.
/// </param>
public sealed record SourceSignInRef(string Source) : NavRef;

/// <summary>
/// Registers the page «Загрузки».
/// </summary>
public static class DownloadsPages
{
    /// <summary>
    /// Registers the page. It opens also without the access to the collection: the list says what waits for it.
    /// </summary>
    /// <param name="pages">
    /// The registry.
    /// </param>
    /// <param name="model">
    /// Gives the one model of the page; it lives as long as the process, so the segment and the open albums survive the page.
    /// </param>
    public static void Register(PageRegistry pages, Func<DownloadsViewModel> model) =>
        pages.Register<DownloadsRef>(target =>
        {
            var downloads = model();
            downloads.Enter(target);
            return downloads;
        }, shown => new DownloadsView((DownloadsViewModel)shown), availableWithoutCollection: true);
}
