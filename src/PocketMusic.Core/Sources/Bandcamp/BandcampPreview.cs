using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Sources.Bandcamp;

internal sealed class BandcampPreviewRestrictedException : IOException;

/// <summary>
/// Routes previews to the resolver for the selected source.
/// </summary>
public sealed class SourcePreviewResolver(YouTubeStreamResolver youtube, BandcampClient bandcamp) : IPreviewStreamResolver
{
    /// <inheritdoc />
    public async Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token)
    {
        if (!PreviewController.CanPreview(copy.Raw.Source))
            throw new NotSupportedException("The source has no fragments.");
        if (copy.Raw.Source != SourceIds.Bandcamp)
            return await youtube.ResolveAsync(copy, token).ConfigureAwait(false);
        var raw = copy.Raw;
        if (raw.ArtistId is not { } band)
            throw new InvalidOperationException("The Bandcamp track has no page ID.");

        var release = await bandcamp.ReleaseAsync(band, raw.AlbumId ?? raw.Id, raw.AlbumId is null ? "t" : "a",
            OutboundIntent.SelectedPreview, token).ConfigureAwait(false);
        if (release?.Tracks.FirstOrDefault(t => t.Id == raw.Id)?.Stream is not { } stream)
            throw new BandcampPreviewRestrictedException();

        return new(copy.Ref, stream, new Dictionary<string, string>(), copy.Title,
            copy.Artists.Count == 0 ? null : string.Join(", ", copy.Artists), raw.DurationMs);
    }
}
