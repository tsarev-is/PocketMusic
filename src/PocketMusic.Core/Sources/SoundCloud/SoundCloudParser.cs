using System.Globalization;
using System.Text.Json;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// The answer of SoundCloud has a shape the adapter does not understand.
/// </summary>
/// <param name="message">
/// What is missing.
/// </param>
public sealed class SoundCloudFormatException(string message) : FormatException(message);

/// <summary>
/// Reads the answers of api-v2: tracks, accounts, playlists and pages of them. Unknown fields are ignored; a missing field of an item
/// skips the item, a missing list fails the answer.
/// </summary>
public static class SoundCloudParser
{
    /// <summary>
    /// The source name of SoundCloud in references of copies and jobs.
    /// </summary>
    public const string SourceName = "SoundCloud";

    /// <summary>
    /// Reads a page of a list.
    /// </summary>
    /// <typeparam name="T">
    /// The item.
    /// </typeparam>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <param name="item">
    /// Reads one item, or gives <see langword="null"/> for an item of another kind.
    /// </param>
    /// <returns>
    /// The page.
    /// </returns>
    /// <exception cref="SoundCloudFormatException">
    /// The answer has no list.
    /// </exception>
    public static SoundCloudPage<T> Page<T>(string json, Func<JsonElement, T?> item) where T : class
    {
        using var doc = Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("collection", out var collection) || collection.ValueKind != JsonValueKind.Array)
            throw new SoundCloudFormatException("The answer has no collection.");
        var items = collection.EnumerateArray().Select(item).OfType<T>().ToList();
        var total = root.TryGetProperty("total_results", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var n) ? n : (int?)null;
        return new SoundCloudPage<T>(items, Text(root, "next_href"), total);
    }

    /// <summary>
    /// Reads one track answer (<c>tracks/{id}</c>).
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The track.
    /// </returns>
    /// <exception cref="SoundCloudFormatException">
    /// The answer is not a track.
    /// </exception>
    public static SoundCloudTrack Track(string json)
    {
        using var doc = Parse(json);
        return Track(doc.RootElement) is { IsStub: false } track ? track : throw new SoundCloudFormatException("The answer is not a track.");
    }

    /// <summary>
    /// Reads one account answer (<c>users/{id}</c>).
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The account.
    /// </returns>
    /// <exception cref="SoundCloudFormatException">
    /// The answer is not an account.
    /// </exception>
    public static SoundCloudUser User(string json)
    {
        using var doc = Parse(json);
        return User(doc.RootElement) ?? throw new SoundCloudFormatException("The answer is not an account.");
    }

    /// <summary>
    /// Reads the address of a stream from the answer of a transcoding URL.
    /// </summary>
    /// <param name="json">
    /// The answer: <c>{"url": "..."}</c>.
    /// </param>
    /// <returns>
    /// The address.
    /// </returns>
    /// <exception cref="SoundCloudFormatException">
    /// The answer has no address.
    /// </exception>
    public static string StreamUrl(string json)
    {
        using var doc = Parse(json);
        return Text(doc.RootElement, "url") is { Length: > 0 } url ? url : throw new SoundCloudFormatException("The answer has no stream address.");
    }

    /// <summary>
    /// Reads a track, or gives <see langword="null"/> for another kind.
    /// </summary>
    /// <param name="e">
    /// The element.
    /// </param>
    /// <returns>
    /// The track; the tail of a long playlist is a stub with the ID only.
    /// </returns>
    public static SoundCloudTrack? Track(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || Text(e, "kind") is { } kind && kind != "track" || Long(e, "id") is not { } id)
            return null;
        var title = Text(e, "title");
        var policy = Text(e, "policy") switch
        {
            "ALLOW" => SoundCloudPolicy.Allow,
            "MONETIZE" => SoundCloudPolicy.Monetize,
            "SNIP" => SoundCloudPolicy.Snip,
            "BLOCK" => SoundCloudPolicy.Block,
            _ => SoundCloudPolicy.Unknown,
        };
        if (title is null)
            return new SoundCloudTrack(id, "", null, null, null, null, policy, false, false, []) { IsStub = true };
        var transcodings = new List<SoundCloudTranscoding>();
        if (e.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object &&
            media.TryGetProperty("transcodings", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in list.EnumerateArray())
            {
                if (Text(t, "url") is not { Length: > 0 } url)
                    continue;
                var format = t.TryGetProperty("format", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
                transcodings.Add(new SoundCloudTranscoding(url, Text(t, "preset") ?? "", Text(format, "protocol") ?? "", Text(format, "mime_type"),
                    Bool(t, "snipped")));
            }
        }

        var publisher = e.TryGetProperty("publisher_metadata", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        var duration = Long(e, "full_duration") ?? Long(e, "duration");
        return new SoundCloudTrack(id, title.Trim(), e.TryGetProperty("user", out var u) ? User(u) : null, duration is > 0 ? duration : null,
            Text(e, "permalink_url"), Text(e, "artwork_url"), policy, Bool(e, "downloadable"), Bool(e, "has_downloads_left"), transcodings)
        {
            PublisherArtist = NonEmpty(Text(publisher, "artist")),
            PublisherAlbum = NonEmpty(Text(publisher, "album_title")),
            Plays = Long(e, "playback_count"),
            TrackAuthorization = Text(e, "track_authorization"),
            Year = Year(Text(e, "release_date")) ?? Year(Text(e, "display_date")) ?? Year(Text(e, "created_at")),
        };
    }

    /// <summary>
    /// Reads an account, or gives <see langword="null"/> for another kind.
    /// </summary>
    /// <param name="e">
    /// The element.
    /// </param>
    /// <returns>
    /// The account.
    /// </returns>
    public static SoundCloudUser? User(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || Text(e, "kind") is { } kind && kind != "user" || Long(e, "id") is not { } id ||
            NonEmpty(Text(e, "username")) is not { } name)
            return null;
        return new SoundCloudUser(id, name.Trim(), NonEmpty(Text(e, "full_name"))?.Trim(), Bool(e, "verified"), Text(e, "permalink_url"), Text(e, "avatar_url"),
            (int?)Long(e, "track_count"), (int?)Long(e, "playlist_count"));
    }

    /// <summary>
    /// Reads a playlist or an album, or gives <see langword="null"/> for another kind.
    /// </summary>
    /// <param name="e">
    /// The element.
    /// </param>
    /// <returns>
    /// The playlist.
    /// </returns>
    public static SoundCloudPlaylist? Playlist(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || Text(e, "kind") is { } kind && kind != "playlist" || Long(e, "id") is not { } id ||
            NonEmpty(Text(e, "title")) is not { } title)
            return null;
        var tracks = e.TryGetProperty("tracks", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(Track).OfType<SoundCloudTrack>().ToList()
            : [];
        var setType = NonEmpty(Text(e, "set_type"));
        return new SoundCloudPlaylist(id, title.Trim(), e.TryGetProperty("user", out var u) ? User(u) : null, Bool(e, "is_album") || setType is not null,
            setType, (int?)Long(e, "track_count") ?? tracks.Count, Long(e, "duration"), Text(e, "permalink_url"),
            // An album of a label often has no picture of its own: SoundCloud shows the one of its first track.
            Text(e, "artwork_url") ?? tracks.Select(track => track.ArtworkUrl).FirstOrDefault(url => url is not null),
            Year(Text(e, "release_date")) ?? Year(Text(e, "display_date")) ?? Year(Text(e, "created_at")), tracks);
    }

    /// <summary>
    /// Reads one playlist answer (<c>playlists/{id}</c>, or <c>resolve</c> of a set).
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The playlist.
    /// </returns>
    /// <exception cref="SoundCloudFormatException">
    /// The answer is not a playlist.
    /// </exception>
    public static SoundCloudPlaylist Playlist(string json)
    {
        using var doc = Parse(json);
        return Playlist(doc.RootElement) ?? throw new SoundCloudFormatException("The answer is not a playlist.");
    }

    /// <summary>
    /// Reads a list of tracks given by their IDs (<c>tracks?ids=</c>).
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The whole tracks of the list.
    /// </returns>
    /// <exception cref="SoundCloudFormatException">
    /// The answer is not a list.
    /// </exception>
    public static IReadOnlyList<SoundCloudTrack> Tracks(string json)
    {
        using var doc = Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new SoundCloudFormatException("The answer is not a list of tracks.");
        return doc.RootElement.EnumerateArray().Select(Track).OfType<SoundCloudTrack>().Where(t => !t.IsStub).ToList();
    }

    /// <summary>
    /// The kind of the item an answer of <c>resolve</c> is.
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// <c>track</c>, <c>playlist</c>, <c>user</c>, or <see langword="null"/>.
    /// </returns>
    public static string? KindOf(string json)
    {
        using var doc = Parse(json);
        return Text(doc.RootElement, "kind");
    }

    private static JsonDocument Parse(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new SoundCloudFormatException("The answer is not JSON: " + ex.Message);
        }
    }

    private static string? Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static long? Long(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var n) ? n : null;

    private static bool Bool(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.True;

    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static int? Year(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year > 1900 ? year : null;
}
