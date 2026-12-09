using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Library;

public sealed class LibraryImportNavigator(INavigator navigator, LibraryCatalogue catalogue, ILogger<LibraryImportNavigator> logger) : IImportNavigator
{
    public bool CanOpen => navigator.CanOpen(new AlbumRef(0)) && navigator.CanOpen(new RecentlyAddedRef());

    public void OpenTracks(IReadOnlyList<long> trackIds, IReadOnlyList<long> releaseIds)
    {
        if (releaseIds.Distinct().Take(2).Count() > 1)
            navigator.Open(new RecentlyAddedRef(trackIds));
        else
            _ = OpenResolvedAsync(trackIds);
    }

    private async Task OpenResolvedAsync(IReadOnlyList<long> tracks)
    {
        // Individual rows of the import sheet only have a track ID. A summary can also
        // contain tracks without an edition, which do not appear in its list of release IDs.
        try
        {
            if (await catalogue.CommonReleaseAsync(tracks) is long id && navigator.Open(new AlbumRef(id))) return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Could not resolve the imported tracks to an album.");
        }
        navigator.Open(new RecentlyAddedRef(tracks));
    }
}
