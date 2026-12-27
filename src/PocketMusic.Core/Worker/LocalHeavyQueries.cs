using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Worker;

/// <summary>
/// Calculates in this process, on the calling thread.
/// </summary>
/// <param name="database">
/// The library.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class LocalHeavyQueries(LibraryDatabase database, ILogger logger) : IHeavyQueries
{
    /// <inheritdoc />
    public IEnumerable<IReadOnlyList<EditionDraft>?> MakeEditions(EditionRequest request, CancellationToken cancellationToken)
    {
        var data = database.Read(c => EditionData.Read(c, request.NowUtc, request.Offset, AffinityStore.Read(c, request.TasteUtc), ArtistGraphStore.Load(c, request.NetworkGraph),
            request.Preferences, request.HasSoundModel, request.NetworkTracks));
        foreach (var (generator, at) in request.Lists)
        {
            IReadOnlyList<EditionDraft>? drafts = null;
            try
            {
                drafts = database.Read(c => EditionGenerators.Make(c, data, EditionCatalog.Find(generator)!, at, cancellationToken, request.Again));
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                // One list that cannot be made does not hold back the others; it is tried again at the next occasion.
                logger.LogError(exception, $"The edition of {generator} could not be made.");
            }

            yield return drafts;
        }
    }

    /// <inheritdoc />
    public DuplicateReport FindDuplicates(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return database.Read(DuplicateFinder.FindAll);
    }
}
