using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// The identity of the copy that prompted a search.
/// </summary>
/// <param name="Source">
/// The source of the copy.
/// </param>
/// <param name="Id">
/// The ID at the source.
/// </param>
/// <param name="Reason">
/// Why the owner started the search from this copy.
/// </param>
/// <param name="Kind">
/// The media kind, when known. A track and an album can share an ID at a source.
/// </param>
public sealed record SearchCopyOrigin(string Source, string Id, SearchCopyReason Reason = SearchCopyReason.Opened, RawKind? Kind = null)
{
    /// <summary>
    /// Creates an origin when both parts of the source identity are known.
    /// </summary>
    public static SearchCopyOrigin? Create(string? source, string? id, SearchCopyReason reason = SearchCopyReason.Opened, RawKind? kind = null) =>
        string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(id) ? null : new(source, id, reason, kind);

    /// <summary>
    /// Checks the source, ID, and media kind of the result against this origin.
    /// </summary>
    public bool Matches(RawResult copy) =>
        copy.Kind != RawKind.Artist && (Kind is null || copy.Kind == Kind) && copy.Source == Source && copy.Id == Id;
}

/// <summary>
/// The reason displayed next to the copy that prompted a search.
/// </summary>
public enum SearchCopyReason
{
    /// <summary>
    /// The owner searched from the copy's menu.
    /// </summary>
    Opened,

    /// <summary>
    /// The owner asked Downloads for another source.
    /// </summary>
    DownloadFailed,
}
