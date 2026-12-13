using System.Text.Json;

namespace PocketMusic.Core.Metadata.MusicBrainz;

/// <summary>
/// The four groups the credits of a track are shown in.
/// </summary>
public enum CreditGroup
{
    /// <summary>
    /// «Авторы музыки и слов»: composer, lyricist, writer (through the work of the recording).
    /// </summary>
    Writers,

    /// <summary>
    /// «Исполнители»: instrument, vocal, performer.
    /// </summary>
    Performers,

    /// <summary>
    /// «Продюсеры».
    /// </summary>
    Producers,

    /// <summary>
    /// «Звукорежиссёры»: engineer, mix, mastering, recording.
    /// </summary>
    Engineers,
}

/// <summary>
/// One credit of a recording.
/// </summary>
/// <param name="Group">
/// The group it is shown in.
/// </param>
/// <param name="Role">
/// The relationship type of MusicBrainz: <c>composer</c>, <c>instrument</c>, <c>mix</c>...
/// </param>
/// <param name="Name">
/// The name of the person or group.
/// </param>
/// <param name="ArtistMbid">
/// The MBID of the artist.
/// </param>
/// <param name="Attributes">
/// The instruments or the kind of vocals, as MusicBrainz names them.
/// </param>
public sealed record MbRecordingCredit(CreditGroup Group, string Role, string Name, string? ArtistMbid, IReadOnlyList<string> Attributes);

/// <summary>
/// The credits of a recording.
/// </summary>
/// <param name="Credits">
/// The credits in the order of MusicBrainz, without repeats.
/// </param>
public sealed record MbRecordingCredits(IReadOnlyList<MbRecordingCredit> Credits)
{
    /// <summary>
    /// Gets the credits of a recording MusicBrainz knows nothing about.
    /// </summary>
    public static MbRecordingCredits Empty { get; } = new([]);

    /// <summary>
    /// Gets whether there is nothing to show.
    /// </summary>
    public bool IsEmpty => Credits.Count == 0;
}

/// <summary>
/// Credits read from the phone, with their age.
/// </summary>
/// <param name="Credits">
/// The credits.
/// </param>
/// <param name="IsExpired">
/// Whether their time is up; they are shown until new ones arrive.
/// </param>
public sealed record StoredCredits(MbRecordingCredits Credits, bool IsExpired);

/// <summary>
/// Reads the credits out of a recording looked up with <c>inc=artist-rels+work-rels+work-level-rels</c>.
/// </summary>
public static class MusicBrainzCreditsParser
{
    /// <summary>
    /// Reads the credits of a recording.
    /// </summary>
    /// <param name="json">
    /// The answer of MusicBrainz; <c>{}</c> for a recording it does not know.
    /// </param>
    /// <returns>
    /// The credits; empty when the recording has none.
    /// </returns>
    public static MbRecordingCredits Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var credits = new List<MbRecordingCredit>();
        var seen = new HashSet<(CreditGroup, string, string, string)>();
        void Add(JsonElement relation)
        {
            if (Text(relation, "type") is not { } role || Group(role) is not { } group
                || !relation.TryGetProperty("artist", out var artist) || artist.ValueKind != JsonValueKind.Object
                || Text(artist, "name") is not { Length: > 0 } name)
            {
                return;
            }

            // The artist's own name, not the one credited on this recording: «Rick» or «Aitken» alone says less than the name the
            // library and MusicBrainz know the person by.
            var attributes = relation.TryGetProperty("attributes", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).Where(a => a.Length > 0).ToList()
                : [];
            var mbid = Text(artist, "id");
            if (seen.Add((group, role, mbid ?? name, string.Join('\n', attributes))))
            {
                credits.Add(new MbRecordingCredit(group, role, name, mbid, attributes));
            }
        }

        foreach (var relation in Relations(document.RootElement))
        {
            if (relation.TryGetProperty("work", out var work) && work.ValueKind == JsonValueKind.Object)
            {
                // The authors are credited on the work the recording is a performance of.
                foreach (var workRelation in Relations(work))
                {
                    Add(workRelation);
                }
            }
            else
            {
                Add(relation);
            }
        }

        return new MbRecordingCredits(credits.OrderBy(c => c.Group).ToList());
    }

    private static CreditGroup? Group(string role) => role switch
    {
        "composer" or "lyricist" or "writer" => CreditGroup.Writers,
        "instrument" or "vocal" or "performer" => CreditGroup.Performers,
        "producer" => CreditGroup.Producers,
        "engineer" or "mix" or "mastering" or "recording" => CreditGroup.Engineers,
        _ => null,
    };

    private static IEnumerable<JsonElement> Relations(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("relations", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object)
            : [];

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
