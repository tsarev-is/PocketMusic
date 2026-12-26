using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Core.Worker;

/// <summary>
/// The calculations that read a large part of the library into memory and change nothing in it. Android does them in the worker; what comes
/// of them is written by the caller.
/// </summary>
public interface IHeavyQueries
{
    /// <summary>
    /// Chooses the tracks of editions. They come one list at a time: the next one is asked for when the one before is written.
    /// </summary>
    /// <param name="request">
    /// The lists and all they depend on besides the library.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the calculation.
    /// </param>
    /// <returns>
    /// The drafts of each list in the order of the request, <see langword="null"/> for one that could not be made.
    /// </returns>
    internal IEnumerable<IReadOnlyList<EditionDraft>?> MakeEditions(EditionRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Compares the whole library with itself.
    /// </summary>
    /// <param name="cancellationToken">
    /// Frees the caller.
    /// </param>
    /// <returns>
    /// The copies.
    /// </returns>
    internal DuplicateReport FindDuplicates(CancellationToken cancellationToken);
}

/// <summary>
/// What the editions depend on besides the library: the moment, the settings and what only the app knows.
/// </summary>
/// <param name="NowUtc">
/// The moment, Unix milliseconds.
/// </param>
/// <param name="TasteUtc">
/// The moment as of which the taste was brought up to date.
/// </param>
/// <param name="Offset">
/// The time zone of the phone.
/// </param>
/// <param name="Preferences">
/// The settings of the recommendations.
/// </param>
/// <param name="NetworkGraph">
/// Whether the graph of artists has the connections found in the network.
/// </param>
/// <param name="HasSoundModel">
/// Whether a sound model is on the phone.
/// </param>
/// <param name="NetworkTracks">
/// Whether the mixes may take tracks from outside the collection.
/// </param>
/// <param name="Again">
/// Whether the editions replace those of today and have to differ from them.
/// </param>
/// <param name="Lists">
/// The lists with the moments of their editions.
/// </param>
internal sealed record EditionRequest(long NowUtc, long TasteUtc, TimeSpan Offset, RecommendationPreferences Preferences, bool NetworkGraph, bool HasSoundModel,
    bool NetworkTracks, bool Again, IReadOnlyList<AskedEdition> Lists);

/// <summary>
/// An edition to make.
/// </summary>
internal readonly record struct AskedEdition(string Generator, DateTime At);
