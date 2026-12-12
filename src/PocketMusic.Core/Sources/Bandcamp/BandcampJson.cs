using System.Globalization;
using System.Text.Json;

namespace PocketMusic.Core.Sources.Bandcamp;

internal sealed record BandcampRelease(string Id, string Type, string BandId, string Title, string Artist, string? AlbumId,
    string? Album, string? Url, string? Artwork, string? Date, bool Free, IReadOnlyList<BandcampTrack> Tracks);

internal sealed record BandcampTrack(string Id, int Number, string Title, string? Artist, string? AlbumId,
    string? Url, long? DurationMs, string? Stream)
{
    internal bool Available => Stream is not null;
}

internal sealed record BandcampListing(string Id, string Type, string BandId, string Title, string Artist, string? Date, string? Artwork);

internal static class BandcampJson
{
    internal static IReadOnlyList<RawResult> Search(JsonElement root)
    {
        var results = Array(Field(root, "auto"), "results");
        var parsed = new List<RawResult>();
        foreach (var item in results)
        {
            var type = Text(item, "type");
            if (type is not ("a" or "b" or "t"))
                continue;
            var id = RequiredId(item, "id");
            var title = Text(item, "name") ?? throw new JsonException("Bandcamp search item has no name.");
            var kind = type switch { "a" => RawKind.Album, "t" => RawKind.Track, _ => RawKind.Artist };
            var isPage = kind == RawKind.Artist;
            var artist = Text(item, "band_name") ?? (isPage ? title : null);
            var page = BandcampAddresses.Page(Text(item, "item_url_root"));
            parsed.Add(new(kind, SourceIds.Bandcamp, id, title, artist is null ? [] : [artist],
                Text(item, "album_name"), null, 1)
            {
                AlbumId = Id(item, "album_id"),
                ArtistId = isPage ? id : RequiredId(item, "band_id"),
                ThumbnailUrl = isPage && Id(item, "img_id") is not null ? Text(item, "img") :
                    BandcampAddresses.Artwork(Id(item, "art_id")) ?? Text(item, "img"),
                Url = BandcampAddresses.Page(Text(item, "item_url_path")) ?? page,
                SourcePage = page,
                IsLabel = True(item, "is_label"),
            });
        }
        if (parsed.Count == 0 && results.Length != 0)
            throw new JsonException("Bandcamp search returned no recognised result types.");
        return parsed;
    }

    /// <summary>
    /// The request for the newest albums of a tag.
    /// </summary>
    internal static string DiscoverRequest(string tag) =>
        $$"""{"category_id":0,"tag_norm_names":[{{JsonSerializer.Serialize(tag, BandcampPayloadJson.Default.String)}}],"geoname_id":0,"slice":"new","time_facet_id":null,"cursor":"*","size":20,"include_result_types":["a"]}""";

    internal static IReadOnlyList<StyleRelease> Discover(JsonElement root)
    {
        var releases = new List<StyleRelease>();
        foreach (var item in Array(root, "results"))
        {
            // What cannot be listened to or is not out yet is no candidate.
            if (Text(item, "resultType") != "a" || True(item, "isAlbumPreorder") || Id(item, "itemId") is not { } id || Id(item, "bandId") is not { } band ||
                Text(item, "title") is not { } title || (Text(item, "albumArtist") ?? Text(item, "bandName")) is not { } artist ||
                BandcampAddresses.Page(Text(item, "itemUrl")) is not { } url)
                continue;
            var track = Field(item, "playerData");
            if (track.ValueKind != JsonValueKind.Object || True(track, "isStreamingDisabled") || Id(track, "id") is not { } trackId || Text(track, "title") is not { } trackTitle)
                continue;
            var date = Text(item, "releaseDate");
            releases.Add(new(id, title, artist, url, date is { Length: >= 10 } ? date[..10] : null,
                new RawResult(RawKind.Track, SourceIds.Bandcamp, trackId, trackTitle, [artist], title, Number(track, "duration") is > 0 and var seconds ? (long)(seconds * 1000) : null, 1)
                {
                    AlbumId = id, ArtistId = band, ReleaseUrl = url, Url = BandcampAddresses.Page(Text(track, "url")), ThumbnailUrl = BandcampAddresses.Artwork(Id(track, "artId")),
                }));
        }

        return releases;
    }

    internal static BandcampRelease Release(JsonElement root, string bandId)
    {
        var id = RequiredId(root, "id");
        var type = Text(root, "type");
        if (type is not ("a" or "t"))
            throw new JsonException("Bandcamp release has an unknown type.");
        var title = Text(root, "title") ?? throw new JsonException("Bandcamp release has no title.");
        var artist = Text(root, "tralbum_artist") ?? Text(Field(root, "band"), "name") ??
            throw new JsonException("Bandcamp release has no artist.");
        var albumId = Id(root, "album_id");
        var tracks = Array(root, "tracks").Select((track, i) =>
        {
            var url = Text(Field(track, "streaming_url"), "mp3-128");
            if (url is not null && (!Uri.TryCreate(url, UriKind.Absolute, out var address) || !BandcampAddresses.IsMedia(address)))
                throw new JsonException("Bandcamp supplied an unexpected stream address.");
            var duration = Number(track, "duration");
            return new BandcampTrack(RequiredId(track, "track_id"), Integer(track, "track_num") is > 0 and var number ? number : i + 1,
                Text(track, "title") ?? throw new JsonException("Bandcamp track has no title."),
                Text(track, "band_name"), Id(track, "album_id") ?? albumId, BandcampAddresses.Page(Text(track, "track_url")),
                duration is > 0 and < 86_400 ? (long)Math.Round(duration.Value * 1000) : null,
                Field(track, "is_streamable").ValueKind == JsonValueKind.False ? null : url);
        }).ToList();
        var seconds = Number(root, "release_date");
        var date = seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds((long)seconds.Value)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        return new(id, type, bandId, title, artist, albumId, Text(root, "album_title"),
            BandcampAddresses.Page(Text(root, "bandcamp_url")), BandcampAddresses.Artwork(Id(root, "art_id")), date,
            !True(root, "is_preorder") && (True(root, "free_download") ||
                True(root, "has_digital_download") && Number(root, "price") == 0), tracks);
    }

    internal static IReadOnlyList<BandcampListing> Catalog(JsonElement root, string bandId)
    {
        var name = Text(root, "name") ?? throw new JsonException("Bandcamp page has no name.");
        return Array(root, "discography").Where(item => Text(item, "item_type") is "album" or "track").Select(item =>
        {
            var date = DateTimeOffset.TryParse(Text(item, "release_date"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var when) ? when.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
            return new BandcampListing(RequiredId(item, "item_id"), Text(item, "item_type") == "album" ? "a" : "t",
                Id(item, "band_id") ?? bandId, Text(item, "title") ?? throw new JsonException("Bandcamp release has no title."),
                Text(item, "artist_name") ?? Text(item, "band_name") ?? name, date, BandcampAddresses.Artwork(Id(item, "art_id")));
        }).ToList();
    }

    internal static bool NotFound(JsonElement root) =>
        True(root, "error") && Text(root, "error_message") is { } message &&
        (message.StartsWith("No such ", StringComparison.OrdinalIgnoreCase) || message.Contains("not found", StringComparison.OrdinalIgnoreCase));

    private static JsonElement Field(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) ? value : default;

    private static JsonElement[] Array(JsonElement root, string key) => Field(root, key) is { ValueKind: JsonValueKind.Array } array
        ? array.EnumerateArray().ToArray() : throw new JsonException("Bandcamp response is missing " + key + ".");

    private static string? Text(JsonElement root, string key) =>
        Field(root, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool True(JsonElement root, string key) => Field(root, key).ValueKind == JsonValueKind.True;
    private static int? Integer(JsonElement root, string key) =>
        Field(root, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
    private static double? Number(JsonElement root, string key) =>
        Field(root, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;

    private static string? Id(JsonElement root, string key) =>
        Field(root, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetUInt32(out var id) && id > 0
            ? id.ToString(CultureInfo.InvariantCulture) : null;

    private static string RequiredId(JsonElement root, string key) =>
        Id(root, key) ?? throw new JsonException("Bandcamp response is missing " + key + ".");
}
