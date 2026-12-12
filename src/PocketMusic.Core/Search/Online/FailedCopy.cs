using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// The identity of the copy the owner could not download.
/// </summary>
/// <param name="Source">
/// The source of the download.
/// </param>
/// <param name="Id">
/// The ID at the source.
/// </param>
/// <param name="Kind">
/// The media kind, when known. A track and an album can share an ID at a source.
/// </param>
public sealed record FailedCopy(string Source, string Id, RawKind? Kind)
{
    internal bool Matches(RawResult copy) =>
        copy.Kind != RawKind.Artist && (Kind is null || copy.Kind == Kind) && copy.Source == Source && copy.Id == Id;
}
