using System.Text.Json;

namespace PocketMusic.Core.Metadata.MusicBrainz;

/// <summary>
/// Reads the JSON of MusicBrainz web service 2 (<c>fmt=json</c>) by hand, so that nothing depends on reflection.
/// </summary>
public static class MusicBrainzParser
{
    /// <summary>
    /// Reads the recordings of <c>recording?query=</c>.
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The recordings in the order of their score.
    /// </returns>
    public static IReadOnlyList<MbRecording> ParseRecordingSearch(string json)
    {
        using var document = JsonDocument.Parse(json);
        return List(document.RootElement, "recordings").Select(Recording).ToList();
    }

    /// <summary>
    /// Reads <c>recording/&lt;mbid&gt;</c>.
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The recording.
    /// </returns>
    public static MbRecording ParseRecording(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Recording(document.RootElement);
    }

    /// <summary>
    /// Reads <c>release/&lt;mbid&gt;</c>.
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The release.
    /// </returns>
    public static MbRelease ParseRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Release(document.RootElement);
    }

    /// <summary>
    /// Reads the artists of <c>artist?query=</c>.
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The artists in the order of their score.
    /// </returns>
    public static IReadOnlyList<MbArtist> ParseArtistSearch(string json)
    {
        using var document = JsonDocument.Parse(json);
        return List(document.RootElement, "artists").Select(a =>
        {
            var span = a.TryGetProperty("life-span", out var life) ? life : default;
            return new MbArtist(Text(a, "id") ?? string.Empty, Text(a, "name") ?? string.Empty, Text(a, "sort-name"), Text(a, "type"), Text(a, "country"),
                Text(a, "disambiguation"), span.ValueKind == JsonValueKind.Object ? Text(span, "begin") : null, span.ValueKind == JsonValueKind.Object ? Text(span, "end") : null,
                Number(a, "score"));
        }).ToList();
    }

    /// <summary>
    /// Reads a page of <c>release-group?artist=</c>.
    /// </summary>
    /// <param name="json">
    /// The answer.
    /// </param>
    /// <returns>
    /// The groups of the page and the total number of groups of the artist.
    /// </returns>
    public static (IReadOnlyList<MbReleaseGroup> Groups, int Total) ParseReleaseGroupPage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var groups = List(document.RootElement, "release-groups").Select(ReleaseGroup).ToList();
        return (groups, Number(document.RootElement, "release-group-count") ?? groups.Count);
    }

    internal static (IReadOnlyList<MbRelease> Releases, int Total) ParseReleasePage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var releases = List(document.RootElement, "releases").Select(Release).ToList();
        return (releases, Number(document.RootElement, "release-count") ?? releases.Count);
    }

    internal static MbArtistDetails ParseArtistRelations(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = new List<MbArtistRelation>();
        foreach (var relation in List(document.RootElement, "relations"))
        {
            if (!relation.TryGetProperty("artist", out var artist) || Text(artist, "id") is not { Length: > 0 } id || Text(artist, "name") is not { Length: > 0 } name)
            {
                continue;
            }

            var forward = Text(relation, "direction") != "backward";
            MbArtistRelationKind? kind = Text(relation, "type") switch
            {
                "member of band" or "subgroup" => forward ? MbArtistRelationKind.MemberOf : MbArtistRelationKind.HasMember,
                "collaboration" or "supporting musician" or "instrumental supporting musician" or "vocal supporting musician" => MbArtistRelationKind.WorkedWith,
                _ => null,
            };

            // A member who left and came back, or plays several instruments, is listed once for each.
            if (kind is { } known && !result.Any(r => r.ArtistId == id && r.Kind == known))
            {
                result.Add(new MbArtistRelation(id, name, known));
            }
        }

        var root = document.RootElement;
        var aliases = new List<MbArtistAlias>();
        foreach (var alias in List(root, "aliases"))
        {
            if (Text(alias, "name") is { Length: > 0 } name)
                aliases.Add(new(name, Text(alias, "locale"), Text(alias, "type")));
        }
        foreach (var field in new[] { "name", "sort-name" })
        {
            if (Text(root, field) is { Length: > 0 } name) aliases.Add(new(name, null, field));
        }
        return new(result, aliases);
    }

    internal static MbReleaseGroup ReleaseGroup(JsonElement element)
    {
        var secondary = element.TryGetProperty("secondary-types", out var types) && types.ValueKind == JsonValueKind.Array
            ? types.EnumerateArray().Select(t => t.GetString() ?? string.Empty).Where(t => t.Length > 0).ToList()
            : [];
        return new MbReleaseGroup(Text(element, "id") ?? string.Empty, Text(element, "title") ?? string.Empty, Text(element, "primary-type"), secondary, Text(element, "first-release-date"));
    }

    private static MbRecording Recording(JsonElement element)
    {
        return new MbRecording(
            Text(element, "id") ?? string.Empty,
            Text(element, "title") ?? string.Empty,
            Long(element, "length"),
            Text(element, "disambiguation"),
            Credits(element),
            List(element, "releases").Select(Release).ToList(),
            Number(element, "score"));
    }

    private static MbRelease Release(JsonElement element)
    {
        var group = element.TryGetProperty("release-group", out var g) && g.ValueKind == JsonValueKind.Object ? ReleaseGroup(g) : null;
        return new MbRelease(
            Text(element, "id") ?? string.Empty,
            Text(element, "title") ?? string.Empty,
            Text(element, "status"),
            Text(element, "date"),
            Text(element, "country"),
            group,
            Credits(element),
            List(element, "media").Select(Medium).ToList());
    }

    private static MbMedium Medium(JsonElement element)
    {
        // A search lists the searched track as "track"; a lookup with inc=recordings lists every track as "tracks".
        var tracks = List(element, "tracks").Concat(List(element, "track")).Select(Track).ToList();
        return new MbMedium(Number(element, "position") ?? 1, Number(element, "track-count") ?? tracks.Count, tracks);
    }

    private static MbTrack Track(JsonElement element)
    {
        var recording = element.TryGetProperty("recording", out var r) && r.ValueKind == JsonValueKind.Object ? r : default;
        var number = Number(element, "position") ?? (int.TryParse(Text(element, "number"), out var parsed) ? parsed : 0);
        return new MbTrack(
            Text(element, "id") ?? string.Empty,
            number,
            Text(element, "title") ?? string.Empty,
            Long(element, "length") ?? (recording.ValueKind == JsonValueKind.Object ? Long(recording, "length") : null),
            recording.ValueKind == JsonValueKind.Object ? Text(recording, "id") ?? string.Empty : string.Empty,
            recording.ValueKind == JsonValueKind.Object ? Credits(recording) : Credits(element), Long(recording, "length"));
    }

    private static List<MbCredit> Credits(JsonElement element)
    {
        return List(element, "artist-credit").Select(c =>
        {
            var artist = c.TryGetProperty("artist", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
            var name = Text(c, "name") ?? (artist.ValueKind == JsonValueKind.Object ? Text(artist, "name") : null) ?? string.Empty;
            return new MbCredit(name, artist.ValueKind == JsonValueKind.Object ? Text(artist, "id") : null, Text(c, "joinphrase") ?? string.Empty);
        }).ToList();
    }

    private static IEnumerable<JsonElement> List(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray()
            : [];
    }

    private static string? Text(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static long? Long(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;
    }

    private static int? Number(JsonElement element, string name)
    {
        return Long(element, name) is { } value and >= int.MinValue and <= int.MaxValue ? (int)value : null;
    }
}
