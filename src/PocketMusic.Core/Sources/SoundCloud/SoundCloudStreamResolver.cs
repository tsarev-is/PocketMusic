using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// The stream of a SoundCloud copy for «Послушать фрагмент»: the track is read again (its streams and their authorization are fresh), the
/// best free stream is resolved to its address, and the address is checked through the outbound boundary. An expired address is resolved
/// the same way again by the preview controller.
/// </summary>
/// <param name="client">
/// The client of api-v2.
/// </param>
/// <param name="services">
/// The switches of the services.
/// </param>
public sealed class SoundCloudStreamResolver(SoundCloudClient client, ExternalServices services) : ISourcePreviewResolver
{
    /// <summary>
    /// Serves the copies of SoundCloud.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a SoundCloud copy.
    /// </returns>
    public bool Handles(NormalizedCopy copy) => copy.Raw.Source == SoundCloudParser.SourceName;

    /// <summary>
    /// Resolves the stream.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <param name="token">
    /// Cancels the resolution.
    /// </param>
    /// <returns>
    /// The stream.
    /// </returns>
    /// <exception cref="SoundCloudException">
    /// SoundCloud is switched off, the track is restricted or gone, or SoundCloud did not answer.
    /// </exception>
    public async Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token)
    {
        if (!services.IsEnabled(OutboundProvider.SoundCloud))
            throw new SoundCloudException(SoundCloudError.Disabled, "service_disabled");
        if (copy.Raw.Restriction != SourceRestriction.None)
            throw new SoundCloudException(SoundCloudError.NotFound, "restricted");
        var intent = OutboundIntent.SelectedPreview;
        var deadline = client.Deadline(client.Tuning.RequestTimeout * 2);
        try
        {
            (string Address, SoundCloudTranscoding Stream) found;
            try
            {
                found = await ResolveOnceAsync(copy, intent, deadline, token).ConfigureAwait(false);
            }
            catch (SoundCloudException ex) when (ex.Code == "stream_403")
            {
                // The address expired between its resolution and the probe: the track and its authorization are read once more.
                found = await ResolveOnceAsync(copy, intent, deadline, token).ConfigureAwait(false);
            }

            await client.RecordAsync(null).ConfigureAwait(false);
            return new PreviewItem(copy.Ref, found.Address, new Dictionary<string, string> { ["User-Agent"] = SoundCloudClient.BrowserAgent }, copy.Title,
                copy.Artists.Count > 0 ? string.Join(", ", copy.Artists) : null, copy.Raw.DurationMs)
            {
                Hls = found.Stream.IsHls,
            };
        }
        catch (SoundCloudException ex)
        {
            await client.RecordAsync(ex.Error).ConfigureAwait(false);
            throw;
        }
        catch (SoundCloudFormatException ex)
        {
            await client.RecordAsync(SoundCloudError.Broken).ConfigureAwait(false);
            throw new SoundCloudException(SoundCloudError.Broken, "format", ex);
        }
    }

    private async Task<(string Address, SoundCloudTranscoding Stream)> ResolveOnceAsync(NormalizedCopy copy, OutboundIntent intent, DateTimeOffset deadline,
        CancellationToken token)
    {
        // A card of a shared link knows only the page of the track: SoundCloud is asked for the page.
        var byPage = copy.Raw.PageUrl is not null && !copy.Raw.Id.All(char.IsAsciiDigit);
        var json = await client.GetAsync(byPage ? "resolve?url=" + Uri.EscapeDataString(copy.Raw.PageUrl!) : "tracks/" + Uri.EscapeDataString(copy.Raw.Id),
            intent, deadline, token).ConfigureAwait(false);
        if (byPage && SoundCloudParser.KindOf(json) != "track")
            throw new SoundCloudException(SoundCloudError.NotFound, "not_track");
        var track = SoundCloudParser.Track(json);
        if (track.Restriction != SourceRestriction.None || track.BestStream is not { } stream)
            throw new SoundCloudException(SoundCloudError.NotFound, "restricted");
        var address = await client.StreamAsync(track, stream, intent, deadline, token).ConfigureAwait(false);
        if (!PreviewStreamPolicy.IsAllowed(address))
            throw new SoundCloudException(SoundCloudError.Broken, "foreign_stream");
        var final = await client.ProbeAsync(new Uri(address), intent, deadline, token).ConfigureAwait(false);
        if (!PreviewStreamPolicy.IsAllowed(final))
            throw new SoundCloudException(SoundCloudError.Broken, "foreign_stream");
        return (final, stream);
    }
}
