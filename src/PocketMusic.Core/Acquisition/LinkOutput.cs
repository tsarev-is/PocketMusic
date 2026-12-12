using PocketMusic.Core.Sources.YouTube;
using System.Text.Json;

namespace PocketMusic.Core.Acquisition;

internal sealed record PlaylistDiscovered : EngineEvent;

/// <summary>
/// A resolved collection with its ordered track requests.
/// </summary>
public sealed record LinkCollection(DownloadItem Parent, IReadOnlyList<DownloadItem> Tracks) : EngineEvent;

internal static class LinkOutput
{
    /// <summary>
    /// The title of a track the source gives no title for.
    /// </summary>
    /// <param name="number">
    /// Its number in the list, from 1.
    /// </param>
    /// <returns>
    /// «Track 3», «Трек 3».
    /// </returns>
    internal static string Untitled(int number) => Resources.CoreText.Format(Resources.CoreStrings.Tracks_Untitled, number);

    // Unclassified addresses can point at an entire feed. Read one extra entry to detect overflow.
    internal const int DiscoveryLimit = 100;

    internal static string? Text(this JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    internal static double? Number(this JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var n)
            && double.IsFinite(n) && n > 0 ? n : null;

    private static string? Artist(JsonElement e)
    {
        if (e.Text("artist") is { Length: > 0 } artist) return artist;
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("creators", out var creators) && creators.ValueKind == JsonValueKind.Array)
        {
            var names = string.Join(", ", creators.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()));
            if (names.Length > 0) return names;
        }
        return e.Text("channel")?.Replace(" - Topic", "", StringComparison.Ordinal) ?? e.Text("uploader");
    }

    public static LinkCollection Collection(string json, DownloadJob owner, AlbumEdition? edition)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var album = owner.Link?.Type == LinkType.Album;
        var title = edition?.Title ?? root.Text("album") ?? root.Text("title") ?? owner.Title;
        if (album && title.StartsWith("Album - ", StringComparison.Ordinal)) title = title[8..];
        var entries = root.GetProperty("entries").EnumerateArray().ToList();
        if (owner.Url is { } address && DownloadLinks.Parse(address)?.Type == LinkType.Unknown && entries.Count > DiscoveryLimit)
            throw new EngineFailedException(EngineError.Unsupported, "collection_too_large");
        var artist = edition?.Artist ?? root.Text("album_artist") ?? Artist(root) ?? Artist(entries.FirstOrDefault());
        var year = edition?.Year ?? (int?)root.Number("release_year");
        var artwork = album && owner.SourceId is { } albumId && edition is not null
            ? DownloadArtwork.YouTubeAlbum(albumId, edition)
            : album ? new DownloadArtwork(owner.Source, owner.SourceId ?? owner.Url, TrackCount: entries.Count) : null;
        var tracks = new List<DownloadItem>();
        foreach (var e in entries)
        {
            var id = e.Text("id");
            var name = e.Text("title");
            var index = (int?)e.Number("playlist_index") ?? tracks.Count + 1;
            var missing = id is null || name is "[Deleted video]" or "[Private video]"
                || e.Text("availability") is "private" or "needs_auth" or "subscriber_only" or "premium_only";
            var duration = (long?)(e.Number("duration") * 1000);
            var expected = edition?.Tracks.ElementAtOrDefault(index - 1);
            var mismatch = expected?.DurationMs is { } ms && duration is { } actual && Math.Abs(actual - ms) > 3000;
            var url = e.Text("webpage_url") ?? e.Text("url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
                url = owner.Source is "YouTube" or "YouTubeMusic" && id is not null ? "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(id) : null;
            tracks.Add(new DownloadItem(owner.Source!, id, url, name ?? Untitled(index), Artist(e) ?? artist, album ? title : null, index, duration)
            {
                Artwork = WithThumbnails(e),
                Link = new(LinkType.Track, album ? artist : null, album ? year : null, album ? index : null, EditionMismatch: mismatch),
                InitialReason = e.Text("availability") is "subscriber_only" or "premium_only" ? DownloadReason.Protected
                    : missing ? DownloadReason.Private : DownloadReason.None,
            });
        }
        var available = tracks.Count(t => t.InitialReason == DownloadReason.None);
        return new(new DownloadItem(owner.Source!, owner.SourceId, owner.Url, album && artist is not null ? artist + " · " + title : title, artist, album ? title : null)
        {
            Artwork = artwork,
            Link = new(album ? LinkType.Album : LinkType.Playlist, artist, year, Available: available, Total: tracks.Count),
        }, tracks);
    }

    public static ItemStarted Started(string json, DownloadJob? owner)
    {
        using var doc = JsonDocument.Parse(json);
        var e = doc.RootElement;
        var bitrate = e.Number("abr") ?? e.Number("tbr");
        var music = e.Text("track") is not null && (owner?.Source == "YouTubeMusic" || e.Text("album") is not null);
        var officiality = owner?.Source is "YouTube" or "YouTubeMusic"
            ? music ? "music_track" : e.Text("channel")?.EndsWith(" - Topic", StringComparison.Ordinal) == true ? "topic"
                : e.TryGetProperty("channel_is_verified", out var verified) && verified.ValueKind == JsonValueKind.True ? "official_channel" : "video"
            : null;
        var soundCloud = owner?.Source == Sources.SoundCloud.SoundCloudParser.SourceName;
        if (soundCloud)
            officiality = SoundCloudOfficiality(e);
        return new(e.Text("format_id") ?? "", e.Text("ext") ?? "", (long?)(e.Number("filesize") ?? e.Number("filesize_approx")),
            (long?)(e.Number("duration") * 1000), YtDlpProtocol.QualityLabel(e.Text("acodec"), (long?)Math.Round(bitrate ?? 0)))
        {
            Index = (int?)e.Number("playlist_index"), SourceId = e.Text("id"), Title = e.Text("track") ?? e.Text("title"),
            Artist = Artist(e), Album = e.Text("album"), Url = e.Text("webpage_url"),
            Artwork = WithThumbnails(e),
            Metadata = owner?.Link is null ? null : new LinkMetadata(LinkType.Track, e.Text("album_artist"), (int?)e.Number("release_year"), (int?)e.Number("track_number"), officiality,
                Container: e.Text("ext"), Bitrate: bitrate)
            {
                Account = soundCloud ? e.Text("uploader") : null,
                Delivery = soundCloud ? "stream" : null,
            },
        };
    }

    private static DownloadArtwork? WithThumbnails(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object)
            return null;
        var thumbnails = new List<DownloadThumbnail>();
        if (source.TryGetProperty("thumbnails", out var entries) && entries.ValueKind == JsonValueKind.Array)
            foreach (var entry in entries.EnumerateArray())
                if (entry.Text("url") is { } url)
                    thumbnails.Add(new(url, (int?)entry.Number("width"), (int?)entry.Number("height")));
        if (source.Text("thumbnail") is { } preferred && !thumbnails.Any(t => t.Url == preferred))
            thumbnails.Add(new(preferred));
        return thumbnails.Count == 0 ? null : new(Thumbnails: thumbnails);
    }

    // The uploader of a SoundCloud link is the account of the artist when it is verified or its name is the artist of the title.
    private static string SoundCloudOfficiality(JsonElement e)
    {
        var uploader = e.Text("uploader") ?? e.Text("channel");
        var verified = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("channel_is_verified", out var v) && v.ValueKind == JsonValueKind.True;
        var account = uploader is null ? null : new Sources.SoundCloud.SoundCloudUser(0, uploader, null, verified, null, null);
        var title = e.Text("title") ?? "";
        var dash = title.IndexOf(" - ", StringComparison.Ordinal);
        string[] artists = e.Text("artist") is { Length: > 0 } artist ? [artist] : dash > 0 ? [title[..dash]] : [];
        return Sources.SoundCloud.SoundCloudOfficiality.Label(Sources.SoundCloud.SoundCloudOfficiality.Of(account, artists));
    }

    /// <summary>
    /// Why no audio format of the video can be taken, from the format list the process printed (<c>PMCHECK</c>), or
    /// <see langword="null"/> when a regular audio-only stream exists.
    /// </summary>
    /// <param name="e">
    /// The printed object: <c>id</c>, <c>live_status</c> and <c>formats</c> with <c>format_id</c>, <c>acodec</c>, <c>vcodec</c>.
    /// </param>
    /// <returns>
    /// <see cref="EngineError.Live"/>, <see cref="EngineError.NoAudio"/> (no audio at all), <see cref="EngineError.DrcOnly"/>
    /// (every format with audio is <c>-drc</c>), <see cref="EngineError.MuxedOnly"/> (regular audio only inside video), or
    /// <see langword="null"/>.
    /// </returns>
    public static EngineError? FormatProblem(JsonElement e)
    {
        if (e.Text("live_status") is "is_live" or "is_upcoming") return EngineError.Live;
        if (!e.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array) return null;
        var streams = formats.EnumerateArray().Where(f => f.Text("acodec") is not (null or "none")).ToList();
        if (streams.Count == 0) return EngineError.NoAudio;
        // Every format with audio, inside a video too, is a «stable volume» one: there is no regular audio at all.
        if (streams.All(IsDrc)) return EngineError.DrcOnly;
        // Regular audio only inside a video stays the previous error, whatever -drc audio-only streams exist.
        return streams.Where(f => !IsDrc(f)).All(f => f.Text("vcodec") != "none") ? EngineError.MuxedOnly : null;

        // An older print has no format_id: without it nothing is known to be -drc, and the error stays the previous one.
        static bool IsDrc(JsonElement f) => f.Text("format_id")?.Contains("-drc", StringComparison.OrdinalIgnoreCase) == true;
    }
}
