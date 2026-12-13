using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Resolves channel releases and inspects a batch of candidate playlists through yt-dlp.
/// </summary>
public sealed class YouTubeDiscography(IExtractorRuntime runtime, IAppDirectories directories, YouTubeMusicSearch search,
    YouTubeAlbums albums, MetadataCache cache, TimeProvider time, ILogger<YouTubeDiscography> logger)
{
    internal async Task<IReadOnlyList<CatalogRelease>> CatalogAsync(string artist, OutboundIntent intent, CancellationToken token)
    {
        var searchUrl = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(artist) + "&sp=EgIQAg%3D%3D";
        var results = await InspectAsync([searchUrl], intent, OutboundProvider.YouTube, token).ConfigureAwait(false);
        var channel = results.SelectMany(Entries).FirstOrDefault();
        var title = Text(channel, "channel") ?? Text(channel, "title");
        var id = Text(channel, "channel_id") ?? Text(channel, "id");
        var url = Text(channel, "url") ?? Text(channel, "webpage_url");
        if (id?.StartsWith("UC", StringComparison.Ordinal) != true && url is not null &&
            Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Host is "www.youtube.com" or "youtube.com" &&
            address.AbsolutePath.Split('/') is ["", "channel", var channelId, ..])
            id = channelId;
        if (id?.StartsWith("UC", StringComparison.Ordinal) != true || title is null ||
            DiscographyMatching.AlbumKey(title) != DiscographyMatching.AlbumKey(artist))
            return [];
        var pages = await InspectAsync(["https://www.youtube.com/channel/" + Uri.EscapeDataString(id) + "/releases"],
            intent, OutboundProvider.YouTube, token).ConfigureAwait(false);
        return ParseReleases(pages.SelectMany(Entries));
    }

    private static IReadOnlyList<CatalogRelease> ParseReleases(IEnumerable<JsonElement> entries) => entries
        .Select(e => (Id: Text(e, "id"), Title: Text(e, "title"), Entry: e))
        .Where(e => e.Id?.StartsWith("OLAK5uy", StringComparison.Ordinal) == true && !string.IsNullOrWhiteSpace(e.Title))
        .DistinctBy(e => e.Id)
        .Select(e => new CatalogRelease(e.Id!, e.Title!, ReleaseTypes.None, CoverUrl: YouTubeArtistPage.ReleaseThumbnail(e.Entry))).ToList();

    private const int CandidateLimit = 5;
    private const string PlaylistCache = "youtube-discography-playlist";
    private const string BrowseCache = "youtube-discography-album-audio";
    private static readonly TimeSpan PlaylistTtl = TimeSpan.FromDays(7);

    internal sealed record CopySearch(IReadOnlyList<AlbumCopy> Copies, bool SearchFailed);

    internal async Task<IReadOnlyDictionary<string, CopySearch>> CopiesAsync(
        IReadOnlyList<(DiscographyEdition Edition, string ReleaseTitle)> albumsToFind,
        Func<CancellationToken, Task<IReadOnlyList<CatalogRelease>>> channel,
        CancellationToken token)
    {
        var intent = OutboundIntent.FindSelectedCopies;
        var titleKeys = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var audio = new Dictionary<string, IReadOnlyList<AlbumCopy>>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (edition, releaseTitle) in albumsToFind.DistinctBy(a => a.Edition.Id))
        {
            var titles = new HashSet<string>(StringComparer.Ordinal)
            {
                DiscographyMatching.AlbumKey(edition.Title), DiscographyMatching.AlbumKey(releaseTitle),
            };
            titleKeys.Add(edition.Id, titles);

            var copies = new List<AlbumCopy>();
            audio.Add(edition.Id, copies);
            try
            {
                var found = await search.FindAlbumsAsync(edition.Artist + " " + releaseTitle, intent, token).ConfigureAwait(false);
                var shortlist = found.Where(r => titles.Contains(DiscographyMatching.AlbumKey(r.Title)) &&
                        RecordingMatcher.ArtistSimilarity([edition.Artist], r.Artists) >= 0.9)
                    .OrderByDescending(r => r.Officiality).DistinctBy(r => r.Id).Take(CandidateLimit);
                foreach (var result in shortlist)
                {
                    var tracks = await ReadAlbumAudioAsync(result.Id, intent, token).ConfigureAwait(false);
                    if (tracks.Count > 0)
                        copies.Add(new(result.Id, result.Title, result.Artists.FirstOrDefault() ?? edition.Artist, tracks,
                            result.Officiality, IsPlaylist: false));
                }
            }
            catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex) || ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                failed.Add(edition.Id);
            }
        }

        // Extract the channel playlists in one run when the browse page could not supply a covering audio edition.
        var needsPlaylist = albumsToFind.Select(a => a.Edition).DistinctBy(e => e.Id)
            .Where(edition => DiscographyMatching.Rank(edition, audio[edition.Id]).Count == 0).ToList();
        var releases = needsPlaylist.Any(edition => edition.IsMusicBrainz) ? await channel(token).ConfigureAwait(false) : [];
        var selections = needsPlaylist.ToDictionary(edition => edition.Id, edition =>
        {
            var playlists = releases.Where(r => titleKeys[edition.Id].Contains(DiscographyMatching.AlbumKey(r.Title))).Take(CandidateLimit)
                .ToDictionary(r => r.Id, r => (r.Title, edition.Artist, Officiality: 0.8), StringComparer.Ordinal);
            if (!edition.IsMusicBrainz && edition.Id.StartsWith("OLAK", StringComparison.Ordinal))
                playlists[edition.Id] = (edition.Title, edition.Artist, 1);
            return playlists;
        }, StringComparer.Ordinal);
        var all = selections.SelectMany(s => s.Value).GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        IReadOnlyDictionary<string, AlbumCopy> inspected;
        try
        {
            inspected = (await ReadCopiesAsync(all, intent, token).ConfigureAwait(false)).ToDictionary(c => c.Id, StringComparer.Ordinal);
        }
        catch (Exception ex) when (DiscographyDownloads.IsSourceFailure(ex))
        {
            failed.UnionWith(selections.Where(row => row.Value.Count > 0).Select(row => row.Key));
            inspected = new Dictionary<string, AlbumCopy>();
        }
        return audio.ToDictionary(p => p.Key, p => new CopySearch(p.Value.Concat((selections.GetValueOrDefault(p.Key) ?? [])
            .Where(s => inspected.ContainsKey(s.Key))
            .Select(s => inspected[s.Key] with { Title = s.Value.Title, Artist = s.Value.Artist, Officiality = s.Value.Officiality })).ToList(),
            failed.Contains(p.Key)), StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<AlbumCopyTrack>> ReadAlbumAudioAsync(string id, OutboundIntent intent, CancellationToken token)
    {
        var stored = await cache.TryGetAsync(BrowseCache, id, token).ConfigureAwait(false);
        if (stored is { } entry && !entry.IsExpired(time.GetUtcNow()))
            return JsonSerializer.Deserialize(entry.Payload, DiscographyJson.Default.IReadOnlyListAlbumCopyTrack) ?? [];
        var album = await albums.ReadAsync(id, intent, token).ConfigureAwait(false);
        var audio = album?.Tracks.Select((t, i) => new AlbumCopyTrack(i + 1, t.VideoId ?? "", t.Title ?? "", t.DurationMs))
            .Where(t => t.Id.Length > 0 && t.Title.Length > 0).ToList() ?? [];
        if (audio.Count > 0)
            await cache.PutAsync(BrowseCache, id, JsonSerializer.Serialize(audio, DiscographyJson.Default.IReadOnlyListAlbumCopyTrack),
                PlaylistTtl, token).ConfigureAwait(false);
        return audio;
    }

    internal Task<IReadOnlyList<AlbumCopy>> SourceEditionAsync(CatalogRelease release, string artist, CancellationToken token) =>
        ReadCopiesAsync(new Dictionary<string, (string, string, double)> { [release.Id] = (release.Title, artist, 1) },
            OutboundIntent.ArtistDiscography, token);

    private async Task<IReadOnlyList<AlbumCopy>> ReadCopiesAsync(
        Dictionary<string, (string Title, string Artist, double Officiality)> selections, OutboundIntent intent, CancellationToken token)
    {
        var tracklists = new Dictionary<string, IReadOnlyList<AlbumCopyTrack>>(StringComparer.Ordinal);
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in selections.Keys)
        {
            var stored = await cache.TryGetAsync(PlaylistCache, id, token).ConfigureAwait(false);
            if (stored is { } entry && !entry.IsExpired(time.GetUtcNow()) &&
                JsonSerializer.Deserialize(entry.Payload, DiscographyJson.Default.IReadOnlyListAlbumCopyTrack) is { Count: > 0 } tracks)
                tracklists[id] = tracks;
            else
                missing.Add(id);
        }

        if (missing.Count > 0)
        {
            var urls = missing.Select(id => "https://music.youtube.com/playlist?list=" + Uri.EscapeDataString(id)).ToList();
            var started = Stopwatch.GetTimestamp();
            try
            {
                var pages = await InspectAsync(urls, intent, OutboundProvider.YouTubeMusic, token).ConfigureAwait(false);
                foreach (var page in pages)
                {
                    if (Text(page, "id") is not { } id || !missing.Contains(id) || ParseTracks(page) is not { Count: > 0 } tracks)
                        continue;
                    tracklists[id] = tracks;
                    await cache.PutAsync(PlaylistCache, id,
                        JsonSerializer.Serialize(tracks, DiscographyJson.Default.IReadOnlyListAlbumCopyTrack), PlaylistTtl, token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (YouTubeDiagnostics.IsFailure(ex, token))
            {
                YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Catalog, "album-page", ex, started);
                if (tracklists.Count == 0 || !DiscographyDownloads.IsSourceFailure(ex)) throw;
            }
        }
        return tracklists.Select(p =>
        {
            var info = selections[p.Key];
            return new AlbumCopy(p.Key, info.Title, info.Artist, p.Value, info.Officiality);
        }).ToList();
    }

    /// <summary>
    /// The newest uploads of a channel that are looked at.
    /// </summary>
    internal const int UploadLimit = 100;

    /// <summary>
    /// Lists the uploads of channels and what each channel has under the name of an artist, in one run.
    /// </summary>
    /// <param name="channels">
    /// The IDs of the channels, and whether the channel is also searched for the name.
    /// </param>
    /// <param name="artist">
    /// The name of the artist.
    /// </param>
    /// <param name="language">
    /// The language of the titles: YouTube translates a title into the language of the request when the uploader let it.
    /// </param>
    /// <param name="intent">
    /// The label of the requests.
    /// </param>
    /// <param name="token">
    /// Cancels the listing.
    /// </param>
    /// <returns>
    /// The channels that answered.
    /// </returns>
    internal async Task<IReadOnlyList<ChannelListing>> UploadsAsync(IReadOnlyList<(string Id, bool Search)> channels, string artist, string language,
        OutboundIntent intent, CancellationToken token)
    {
        var urls = channels.SelectMany(channel =>
        {
            var page = "https://www.youtube.com/channel/" + Uri.EscapeDataString(channel.Id);
            return channel.Search ? new[] { page + "/videos", page + "/search?query=" + Uri.EscapeDataString(artist) } : [page + "/videos"];
        }).ToList();
        var pages = await InspectAsync(urls, intent, OutboundProvider.YouTube, token,
            ["-I", "1:" + UploadLimit, "--extractor-args", "youtube:lang=" + language]).ConfigureAwait(false);
        return channels.Select(channel =>
        {
            var own = pages.Where(p => Text(p, "channel_id") == channel.Id).ToList();
            var name = own.Select(p => Text(p, "channel")).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            return name is null ? null : new ChannelListing(channel.Id, name, Read(own.Where(p => !IsSearch(p))), Read(own.Where(IsSearch)));

            IReadOnlyList<RawResult> Read(IEnumerable<JsonElement> found) =>
                found.SelectMany(Entries).Select(e => Upload(e, channel.Id, name!)).OfType<RawResult>().DistinctBy(r => r.Id).ToList();
        }).OfType<ChannelListing>().ToList();

        static bool IsSearch(JsonElement page) =>
            Uri.TryCreate(Text(page, "webpage_url"), UriKind.Absolute, out var url) && url.AbsolutePath.EndsWith("/search", StringComparison.Ordinal);
    }

    // A recording among the uploads: a video with a length. A playlist, a stream that runs or is announced and a broken entry are not.
    private static RawResult? Upload(JsonElement entry, string channelId, string channel)
    {
        if (Text(entry, "id") is not { Length: 11 } id || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            Text(entry, "title") is not { } title || string.IsNullOrWhiteSpace(title) || Text(entry, "live_status") is "is_live" or "is_upcoming" or "post_live" ||
            !entry.TryGetProperty("duration", out var length) || length.ValueKind != JsonValueKind.Number || !length.TryGetDouble(out var seconds) ||
            seconds is not (> 0 and < 86400))
            return null;
        return new RawResult(RawKind.Track, InnerTubeSearchParser.SourceName, id, title.Trim(), [channel], null, (long)(seconds * 1000), Officiality.Reupload)
        {
            ArtistIsChannel = true,
            ChannelId = channelId,
            ThumbnailUrl = "https://i.ytimg.com/vi/" + id + "/hqdefault.jpg",
        };
    }

    internal static IReadOnlyList<AlbumCopyTrack> ParseTracks(JsonElement page) => Entries(page)
        .Select((e, i) => new AlbumCopyTrack(PlaylistIndex(e, i + 1), Text(e, "id") ?? "", Text(e, "title") ?? "",
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number &&
            d.TryGetDouble(out var seconds) && seconds is > 0 and < 86400 ? (long)(seconds * 1000) : null))
        .Where(t => t.Id.Length != 0 && t.Title.Length != 0).ToList();

    private static int PlaylistIndex(JsonElement entry, int fallback) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("playlist_index", out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var index) && index > 0 ? index : fallback;

    private async Task<IReadOnlyList<JsonElement>> InspectAsync(IReadOnlyList<string> urls, OutboundIntent intent,
        OutboundProvider provider, CancellationToken token, IReadOnlyList<string>? options = null)
    {
        await runtime.EnsureReadyAsync(token).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var output = new List<JsonElement>();
        var staging = Path.Combine(directories.StagingDirectory, "discography");
        Directory.CreateDirectory(staging);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            await foreach (var line in runtime.RunAsync(intent, provider,
                ["--flat-playlist", "--dump-single-json", "--ignore-errors", "--socket-timeout", "8",
                    "--retries", "1", "--extractor-retries", "1", .. options ?? [], "--", .. urls], staging, runtime.ActiveVersion.Id, limit.Token).ConfigureAwait(false))
            {
                if (line.Stream == ExtractorStream.Stdout && line.Text.StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(line.Text);
                    output.Add(doc.RootElement.Clone());
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException && !token.IsCancellationRequested || ex is ExtractorProcessException && output.Count > 0)
        {
            if (output.Count == 0) throw new IOException("Listing timed out.", ex);
            YouTubeDiagnostics.Write(logger, YouTubeDiagnostics.Catalog, provider == OutboundProvider.YouTube ? "channel" : "album-page", ex, started);
        }
        return output.Count > 0 ? output : throw new IOException("The YouTube listing did not answer.");
    }

    private static IEnumerable<JsonElement> Entries(JsonElement page) =>
        page.ValueKind == JsonValueKind.Object && page.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array
            ? entries.EnumerateArray() : [];

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
