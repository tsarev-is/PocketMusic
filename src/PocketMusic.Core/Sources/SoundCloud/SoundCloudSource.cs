using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// Downloads SoundCloud tracks and links under the operation «Download». The app reads the track through api-v2 itself: its policy
/// (a Go+ track, a track closed for the region), its whole duration and its free streams. It chooses the stream by the quality profile
/// and resolves it with the authorization of the track. yt-dlp then gets only the address of that media and transfers it: it never
/// discovers the formats of SoundCloud, so the original of the uploader (<c>tracks/{id}/download</c>) and the snippets are never asked
/// for. The same rules hold for a copy from the search and for a shared link.
/// </summary>
/// <param name="runtime">
/// The extractor runtime.
/// </param>
/// <param name="client">
/// The client of api-v2.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class SoundCloudSource(IExtractorRuntime runtime, SoundCloudClient client, ILogger<SoundCloudSource> logger) : ISource
{
    /// <summary>
    /// The address the app keeps for a track a set gives only by its ID.
    /// </summary>
    public const string TrackAddress = "https://api.soundcloud.com/tracks/";

    private sealed record Resolved(SoundCloudTrack Track, SoundCloudTranscoding Stream, string Address);

    /// <summary>
    /// Resolves links and downloads tracks.
    /// </summary>
    public SourceCapabilities Capabilities => SourceCapabilities.Resolve | SourceCapabilities.Download;

    /// <summary>
    /// Serves SoundCloud.
    /// </summary>
    /// <param name="provider">
    /// The provider of the job.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for SoundCloud.
    /// </returns>
    public bool Handles(OutboundProvider provider) => provider == OutboundProvider.SoundCloud;

    /// <summary>
    /// The command of yt-dlp for one stream the app resolved: the generic extractor on the address of the media, one format, a file name
    /// the app chose.
    /// </summary>
    /// <param name="address">
    /// The address of the media.
    /// </param>
    /// <param name="folder">
    /// The staging folder of the track.
    /// </param>
    /// <param name="id">
    /// The ID of the track.
    /// </param>
    /// <param name="index">
    /// The position of the track in its list, or 0.
    /// </param>
    /// <param name="stream">
    /// The stream.
    /// </param>
    /// <returns>
    /// The arguments.
    /// </returns>
    public static IReadOnlyList<string> Arguments(string address, string folder, string id, int index, SoundCloudTranscoding stream)
    {
        var format = SoundCloudFormats.FormatId(stream);
        var place = index.ToString(CultureInfo.InvariantCulture);
        return
        [
            "--newline", "--progress", "--color", "never", "--continue", "--no-overwrites", "--no-mtime",
            "--force-generic-extractor", "--no-playlist", "-f", "ba/b", "--no-simulate",
            "--print", "after_move:PMDONE\t" + place + "\t" + id + "\t" + format + "\t%(filepath)s",
            "--progress-template", "download:PMTRANSFER\t" + place + "\t" + id + "\t%(progress.{downloaded_bytes,total_bytes,total_bytes_estimate,speed,eta})j",
            "-o", Path.Combine(folder, id + ".f" + format + "." + SoundCloudFormats.Extension(stream)),
            "--", address,
        ];
    }

    /// <summary>
    /// Downloads the tracks of a unit one by one, or reads the tracks of a shared set.
    /// </summary>
    /// <param name="unit">
    /// The process.
    /// </param>
    /// <param name="stagingRoot">
    /// The staging folder.
    /// </param>
    /// <param name="version">
    /// The pinned version of the extractor.
    /// </param>
    /// <param name="token">
    /// Stops the process.
    /// </param>
    /// <returns>
    /// The events.
    /// </returns>
    public async IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version, [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var job in unit.Tracks)
        {
            var events = TrackAsync(unit, job, stagingRoot, version, token).GetAsyncEnumerator(token);
            try
            {
                while (true)
                {
                    EngineEvent item;
                    try
                    {
                        if (!await events.MoveNextAsync().ConfigureAwait(false))
                            break;
                        item = events.Current;
                    }
                    catch (EngineFailedException failed) when (unit.Tracks.Count > 1 && !Shared(failed.Error, failed.Code))
                    {
                        // One track of a list failed: the others still go.
                        item = new ItemFailed(failed.Error, failed.Code);
                    }

                    yield return Own(item, unit, job);
                    if (item is ItemFailed && unit.Tracks.Count > 1)
                        break;
                }
            }
            finally
            {
                await events.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // A condition of the whole process (the source switched off, a network that is not allowed, the boundary refused) stops every track.
    private static bool Shared(EngineError error, string code) =>
        error is EngineError.SourceDisabled or EngineError.Blocked || code is "wifi_required" or "outbound_blocked";

    // The events of the process of one track belong to it, whatever the line of yt-dlp said.
    private static EngineEvent Own(EngineEvent item, DownloadUnit unit, DownloadJob job)
    {
        var index = unit.IsPlaylist ? job.ItemIndex : null;
        return item is LinkCollection ? item : item with { Index = index ?? item.Index, SourceId = item.SourceId ?? job.SourceId };
    }

    private async IAsyncEnumerable<EngineEvent> TrackAsync(DownloadUnit unit, DownloadJob job, string stagingRoot, string version,
        [EnumeratorCancellation] CancellationToken token)
    {
        var intent = unit.Intent;
        var deadline = client.Deadline(client.Tuning.LongTime);
        var answer = await ResolveAsync(unit, job, intent, deadline, token).ConfigureAwait(false);
        if (answer is LinkCollection or ItemFailed)
        {
            yield return (EngineEvent)answer;
            yield break;
        }

        var (track, stream, address) = (Resolved)answer;
        var id = track.Id.ToString(CultureInfo.InvariantCulture);
        var index = unit.IsPlaylist ? job.ItemIndex ?? 0 : 0;
        yield return Started(track, stream, job) with { Index = index == 0 ? null : index, SourceId = id };
        var folder = YtDlpProtocol.TrackFolder(unit, stagingRoot, job with { SourceId = job.SourceId ?? id });
        IReadOnlyList<string> args = [.. YtDlpProtocol.BudgetArguments(unit), .. Arguments(address, folder, id, index, stream)];
        await foreach (var item in YtDlpDownloadEngine.RunExtractorAsync(runtime, logger, unit, stagingRoot, version, token,
            recordHealth: RecordAsync, arguments: args).ConfigureAwait(false))
        {
            // The start was told above; the ID of the media, which the generic extractor gives, is not the ID of the track.
            if (item is ItemStarted)
                continue;
            if (item is not ItemFinished finished)
            {
                yield return item with { SourceId = id };
                continue;
            }

            await PlainAsync(finished.FilePath, job.Id).ConfigureAwait(false);
            yield return finished with { FormatId = SoundCloudFormats.FormatId(stream), SourceId = id };
        }
    }

    // An HLS stream of AAC comes from yt-dlp (without ffmpeg) as a fragmented MP4 whose header says 0 s: the platform would read
    // only its first fragment, and the check of the whole track would fail. The file becomes a plain MP4 before it is checked; a file
    // that is not fragmented stays as it is.
    private async Task PlainAsync(string path, long job)
    {
        if (!path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            if (await Task.Run(() => FragmentedMp4.Flatten(path)).ConfigureAwait(false))
                logger.LogInformation("SRC-SC-DL The stream of job {Job} was rewritten as a plain MP4.", job);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file stays as it came; its check decides.
            logger.LogWarning(ex, "SRC-SC-DL The stream of job {Job} could not be rewritten as a plain MP4.", job);
        }
    }

    /// <summary>
    /// The start of a track with what api-v2 told of it: its whole duration (never the duration of a snippet), the quality of the stream,
    /// the account and the officiality.
    /// </summary>
    /// <param name="track">
    /// The track.
    /// </param>
    /// <param name="stream">
    /// The chosen stream.
    /// </param>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// The event.
    /// </returns>
    public static ItemStarted Started(SoundCloudTrack track, SoundCloudTranscoding stream, DownloadJob job)
    {
        var chosen = job.Link?.Officiality is "artist_account" or "reupload" ? job.Link.Officiality : null;
        var officiality = chosen ?? SoundCloudOfficiality.Label(SoundCloudOfficiality.Of(track.User, SoundCloudResults.NamedArtists(track)));
        var extension = SoundCloudFormats.Extension(stream);
        var (title, artist) = SoundCloudResults.Named(track);
        return new ItemStarted(SoundCloudFormats.FormatId(stream), extension, null, track.DurationMs ?? job.ExpectedDurationMs, SoundCloudFormats.Label(stream))
        {
            Title = title,
            Artist = artist,
            Album = track.PublisherAlbum,
            Artwork = track.ArtworkUrl is { } image ? new(Thumbnails: [new(image)]) : null,
            Url = track.PermalinkUrl,
            Metadata = job.Link is null ? null : new LinkMetadata(LinkType.Track, null, track.Year, null, officiality, Container: extension,
                Bitrate: stream.BitrateKbps)
            {
                Account = track.User?.Username,
                Delivery = "stream",
            },
        };
    }

    // Reads the item of a job: a set gives its tracks; a track gives its chosen stream, resolved to the address of its media, or the reason
    // SoundCloud does not give it.
    private async Task<object> ResolveAsync(DownloadUnit unit, DownloadJob job, OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        try
        {
            object result;
            if ((Number(job.SourceId) ?? Number(job.CandidateRef) ?? Number(job.Url)) is { } number)
                result = await TrackAsync(SoundCloudParser.Track(await client.GetAsync("tracks/" + number, intent, deadline, token).ConfigureAwait(false)),
                    intent, deadline, token).ConfigureAwait(false);
            else if ((job.CandidateRef ?? job.Url) is { } address)
            {
                var json = await client.GetAsync("resolve?url=" + Uri.EscapeDataString(address), intent, deadline, token).ConfigureAwait(false);
                result = SoundCloudParser.KindOf(json) switch
                {
                    "track" => await TrackAsync(SoundCloudParser.Track(json), intent, deadline, token).ConfigureAwait(false),
                    "playlist" when unit.Tracks.Count == 1 && job.Kind == DownloadKind.Link =>
                        Collection(await WholeAsync(SoundCloudParser.Playlist(json), intent, deadline, token).ConfigureAwait(false), unit.Owner),
                    _ => new ItemFailed(EngineError.Unsupported, "unsupported"),
                };
            }
            else
                result = new ItemFailed(EngineError.Unavailable, "no_address");

            // SoundCloud answered: a refusal of a track is its policy, not a failure of the source. A resolved stream is recorded when
            // its transfer ends.
            if (result is not Resolved)
                await client.RecordAsync(null).ConfigureAwait(false);
            return result;
        }
        catch (SoundCloudException ex)
        {
            await client.RecordAsync(ex.Error).ConfigureAwait(false);
            logger.LogInformation("SRC-SC-DL The SoundCloud track of job {Job} was not resolved: {Error} ({Code}).", job.Id, ex.Error, ex.Code);
            return ex.Error switch
            {
                // Deleted, private or closed by the uploader: «Удалён или закрыт автором», with «Другой источник».
                SoundCloudError.NotFound => new ItemFailed(EngineError.Unavailable, "removed"),
                SoundCloudError.Disabled => throw new EngineFailedException(EngineError.SourceDisabled, "service_disabled"),
                SoundCloudError.WifiRequired => throw new EngineFailedException(EngineError.Transient, "wifi_required"),
                SoundCloudError.Blocked => throw new EngineFailedException(EngineError.Blocked, ex.Code),
                SoundCloudError.Broken when ex.Code == "outbound_blocked" => throw new EngineFailedException(EngineError.Blocked, "outbound_blocked"),
                SoundCloudError.NoAnswer => throw new EngineFailedException(EngineError.Transient, ex.Code),
                _ => throw new EngineFailedException(EngineError.ExtractorBroken, "soundcloud_" + ex.Code),
            };
        }
        catch (SoundCloudFormatException ex)
        {
            await client.RecordAsync(SoundCloudError.Broken).ConfigureAwait(false);
            logger.LogWarning("SRC-SC-FORMAT The SoundCloud answer for job {Job} cannot be read: {Message}", job.Id, ex.Message);
            throw new EngineFailedException(EngineError.ExtractorBroken, "soundcloud_format");
        }
    }

    // The policy of the track decides before anything is transferred: a Go+ track and a track closed for the region end with their
    // reasons, and only a free whole stream is resolved.
    private async Task<object> TrackAsync(SoundCloudTrack track, OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        switch (track.Restriction)
        {
            case SourceRestriction.SubscriptionOnly:
                return Refused(track, EngineError.SubscriptionOnly, "snip");
            case SourceRestriction.Region:
                return Refused(track, EngineError.RegionRestricted, "region");
        }

        if (track.BestStream is not { } stream)
            return Refused(track, EngineError.SubscriptionOnly, "no_stream");
        var address = await client.StreamAsync(track, stream, intent, deadline, token).ConfigureAwait(false);
        if (!PreviewStreamPolicy.IsAllowed(address))
            throw new SoundCloudException(SoundCloudError.Broken, "foreign_stream");
        return new Resolved(track, stream, address);
    }

    // A refusal of SoundCloud names the track it refused: the job of a shared link shows it.
    private static ItemFailed Refused(SoundCloudTrack track, EngineError error, string code)
    {
        var (title, artist) = SoundCloudResults.Named(track);
        return new ItemFailed(error, code) { SourceId = track.Id.ToString(CultureInfo.InvariantCulture), Title = title, Artist = artist, Url = track.PermalinkUrl };
    }

    private async Task<SoundCloudPlaylist> WholeAsync(SoundCloudPlaylist release, OutboundIntent intent, DateTimeOffset deadline, CancellationToken token)
    {
        var stubs = release.Tracks.Where(t => t.IsStub).Select(t => t.Id).Distinct().ToList();
        if (stubs.Count == 0)
            return release;
        var found = new Dictionary<long, SoundCloudTrack>();
        foreach (var part in stubs.Chunk(50))
        {
            var json = await client.GetAsync("tracks?ids=" + string.Join("%2C", part.Select(i => i.ToString(CultureInfo.InvariantCulture))), intent,
                deadline, token).ConfigureAwait(false);
            foreach (var track in SoundCloudParser.Tracks(json))
                found[track.Id] = track;
        }

        return release with { Tracks = release.Tracks.Select(t => t.IsStub && found.TryGetValue(t.Id, out var whole) ? whole : t).ToList() };
    }

    /// <summary>
    /// The tracks of a shared set: each with its own address, the tracks that only a subscription or another region gets with their
    /// reasons.
    /// </summary>
    /// <param name="release">
    /// The set, with its tracks read whole.
    /// </param>
    /// <param name="owner">
    /// The job of the shared link.
    /// </param>
    /// <returns>
    /// The collection.
    /// </returns>
    public static LinkCollection Collection(SoundCloudPlaylist release, DownloadJob owner)
    {
        var album = release.IsAlbum;
        var artist = release.User?.Username;
        var tracks = new List<DownloadItem>();
        foreach (var (track, i) in release.Tracks.Select((t, i) => (t, i + 1)))
        {
            var id = track.Id.ToString(CultureInfo.InvariantCulture);
            var reason = track.IsStub ? DownloadReason.Private : track.Restriction switch
            {
                SourceRestriction.SubscriptionOnly => DownloadReason.SubscriptionOnly,
                SourceRestriction.Region => DownloadReason.RegionRestricted,
                _ when track.BestStream is null => DownloadReason.SubscriptionOnly,
                _ => DownloadReason.None,
            };
            var officiality = SoundCloudOfficiality.Label(SoundCloudOfficiality.Of(track.User, SoundCloudResults.NamedArtists(track)));
            var named = SoundCloudResults.Named(track);
            tracks.Add(new DownloadItem(SoundCloudParser.SourceName, id, track.PermalinkUrl ?? TrackAddress + id, track.IsStub ? Acquisition.LinkOutput.Untitled(i) : named.Title,
                named.Artist ?? artist, album ? release.Title : null, i, track.DurationMs)
            {
                Artwork = track.ArtworkUrl is { } image ? new(Thumbnails: [new(image)]) : null,
                Link = new(LinkType.Track, album ? artist : null, album ? release.Year : null, album ? i : null, officiality),
                InitialReason = reason,
            });
        }

        var available = tracks.Count(t => t.InitialReason == DownloadReason.None);
        // The quality of the set is the stream most of its tracks give: «SoundCloud · AAC 160» on its row.
        var quality = release.Tracks.Where(SoundCloudCatalog.Available).Select(t => SoundCloudFormats.Label(t.BestStream!))
            .GroupBy(l => l).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        return new(new DownloadItem(SoundCloudParser.SourceName, owner.SourceId, owner.Url, album && artist is not null ? artist + " · " + release.Title : release.Title,
            artist, album ? release.Title : null, Quality: quality)
        {
            Artwork = album ? new(SoundCloudParser.SourceName, release.Id.ToString(CultureInfo.InvariantCulture), release.ArtworkUrl, tracks.Count) : null,
            Link = new(album ? LinkType.Album : LinkType.Playlist, artist, release.Year, Available: available, Total: tracks.Count),
        }, tracks);
    }

    // The numeric ID of a track: the ID itself, or the address the app keeps for a track of a set.
    private static string? Number(string? text)
    {
        if (text is null)
            return null;
        var id = text.StartsWith(TrackAddress, StringComparison.Ordinal) ? text[TrackAddress.Length..] : text;
        return id.Length is > 0 and < 20 && id.All(char.IsAsciiDigit) ? id : null;
    }

    private Task RecordAsync(EngineError? error) => client.RecordAsync(error switch
    {
        null or EngineError.Unavailable or EngineError.SubscriptionOnly or EngineError.RegionRestricted or EngineError.ExpiredLink => null,
        EngineError.Blocked => SoundCloudError.Blocked,
        EngineError.Transient => SoundCloudError.NoAnswer,
        EngineError.SourceDisabled => SoundCloudError.Disabled,
        _ => SoundCloudError.Broken,
    });
}
