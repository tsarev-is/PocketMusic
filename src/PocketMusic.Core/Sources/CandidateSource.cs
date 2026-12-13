using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources;

/// <summary>
/// A source the night search for «Можно скачать» asks for the recordings of an artist: one search is one request, so that the budget of the
/// requests can be kept.
/// </summary>
public interface ICandidateSource
{
    /// <summary>
    /// The ID in references of copies (<c>YouTubeMusic</c>).
    /// </summary>
    string Id { get; }

    /// <summary>
    /// Whether the owner switched the source on.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Searches for recordings with one request.
    /// </summary>
    /// <param name="query">
    /// The artist, or the artist and the title, of something outside the collection.
    /// </param>
    /// <param name="intent">
    /// The declared operation.
    /// </param>
    /// <param name="token">
    /// Cancels the search.
    /// </param>
    /// <returns>
    /// The recordings found.
    /// </returns>
    /// <exception cref="SourceSearchException">
    /// The source did not answer.
    /// </exception>
    Task<IReadOnlyList<RawResult>> FindTracksAsync(string query, OutboundIntent intent, CancellationToken token);
}

/// <summary>
/// A source that lists the new releases of a style.
/// </summary>
public interface IStyleReleases
{
    /// <summary>
    /// Whether the owner switched the source on.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Asks for the newest releases of a style with one request: the name of the style is all that goes out.
    /// </summary>
    /// <param name="style">
    /// The name of the style.
    /// </param>
    /// <param name="intent">
    /// The declared operation.
    /// </param>
    /// <param name="token">
    /// Cancels the request.
    /// </param>
    /// <returns>
    /// The releases, each with a track whose fragment can be played.
    /// </returns>
    /// <exception cref="SourceSearchException">
    /// The source did not answer.
    /// </exception>
    Task<IReadOnlyList<StyleRelease>> NewReleasesAsync(string style, OutboundIntent intent, CancellationToken token);
}

/// <summary>
/// A new release of a style.
/// </summary>
/// <param name="Id">
/// The ID of the album on the source.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Url">
/// The public page.
/// </param>
/// <param name="Date">
/// The release date («2026-12-11»), if known.
/// </param>
/// <param name="Track">
/// The track the source plays from it.
/// </param>
public sealed record StyleRelease(string Id, string Title, string Artist, string Url, string? Date, RawResult Track);
