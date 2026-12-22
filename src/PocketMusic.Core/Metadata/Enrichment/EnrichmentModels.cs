using System.Text.Json;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// A candidate the owner may choose when the identification needs a review.
/// </summary>
/// <param name="RecordingMbid">
/// The MBID of the recording.
/// </param>
/// <param name="ReleaseMbid">
/// The MBID of the edition, or <see langword="null"/> when the candidate came without one.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artists as credited.
/// </param>
/// <param name="Album">
/// The album of the edition.
/// </param>
/// <param name="Year">
/// The year of the edition.
/// </param>
/// <param name="DurationMs">
/// The duration of the recording.
/// </param>
/// <param name="Version">
/// The mark of the version (<c>live</c>, <c>remaster</c>), or <see langword="null"/>.
/// </param>
public sealed record EnrichmentCandidate(string RecordingMbid, string? ReleaseMbid, string Title, string Artist, string? Album, int? Year, long? DurationMs, string? Version)
{
    /// <summary>
    /// Gets the line of the candidate: <c>Artist, Album (1997), 4:23, live</c>.
    /// </summary>
    public string Label
    {
        get
        {
            var parts = new List<string> { Artist };
            if (!string.IsNullOrWhiteSpace(Album))
            {
                parts.Add(Year is { } year ? $"{Album} ({year})" : Album);
            }

            if (DurationMs is { } ms)
            {
                var time = TimeSpan.FromMilliseconds(ms);
                parts.Add(FormattableString.Invariant($"{(int)time.TotalMinutes}:{time.Seconds:00}"));
            }

            if (!string.IsNullOrWhiteSpace(Version))
            {
                parts.Add(Version);
            }

            return string.Join(", ", parts);
        }
    }

    internal static string ToJson(IReadOnlyList<EnrichmentCandidate> candidates)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var c in candidates)
            {
                writer.WriteStartObject();
                writer.WriteString("recording", c.RecordingMbid);
                writer.WriteString("release", c.ReleaseMbid);
                writer.WriteString("title", c.Title);
                writer.WriteString("artist", c.Artist);
                writer.WriteString("album", c.Album);
                if (c.Year is { } year)
                {
                    writer.WriteNumber("year", year);
                }

                if (c.DurationMs is { } ms)
                {
                    writer.WriteNumber("duration", ms);
                }

                writer.WriteString("version", c.Version);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static IReadOnlyList<EnrichmentCandidate> FromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return document.RootElement.EnumerateArray().Select(e => new EnrichmentCandidate(
            Text(e, "recording") ?? string.Empty, Text(e, "release"), Text(e, "title") ?? string.Empty, Text(e, "artist") ?? string.Empty, Text(e, "album"),
            e.TryGetProperty("year", out var y) && y.TryGetInt32(out var year) ? year : null,
            e.TryGetProperty("duration", out var d) && d.TryGetInt64(out var ms) ? ms : null, Text(e, "version"))).ToList();
    }
}

/// <summary>
/// What «Подробнее о треке» shows in the MusicBrainz row.
/// </summary>
/// <param name="FileId">
/// The file the state belongs to.
/// </param>
/// <param name="Outcome">
/// The state.
/// </param>
/// <param name="Summary">
/// The album and year of the identified edition, <c>OK Computer (1997)</c>.
/// </param>
/// <param name="Candidates">
/// The candidates to choose from when the identification needs a review.
/// </param>
/// <param name="CoverPending">
/// Whether the cover of the album was not asked for because Cover Art Archive is switched off.
/// </param>
/// <param name="RecordingMbid">
/// The MusicBrainz identifier of the recording once it is identified.
/// </param>
/// <param name="RecordingTitle">
/// The title of that recording.
/// </param>
public sealed record EnrichmentStatus(long FileId, EnrichmentOutcome Outcome, string? Summary, IReadOnlyList<EnrichmentCandidate> Candidates, bool CoverPending = false,
    string? RecordingMbid = null, string? RecordingTitle = null);

/// <summary>
/// One file waiting to be identified.
/// </summary>
/// <param name="FileId">
/// The file.
/// </param>
/// <param name="TrackId">
/// Its track.
/// </param>
/// <param name="Path">
/// Its path.
/// </param>
/// <param name="Outcome">
/// Where it stands.
/// </param>
/// <param name="KnownReleaseMbid">
/// The edition it was downloaded from, when that is known.
/// </param>
/// <param name="LyricsStep">
/// How the lyrics step of the file stands.
/// </param>
/// <param name="CreditsStep">
/// How the credits step of the file stands.
/// </param>
/// <param name="IsIdentified">
/// Whether the file is one MusicBrainz identifies on its own (a download, «Поделиться», Inbox); other imports only have the steps.
/// </param>
/// <param name="CoverPending">
/// Whether an already identified file has only the cover step left.
/// </param>
public sealed record EnrichmentSubject(long FileId, long? TrackId, string Path, EnrichmentOutcome Outcome, string? KnownReleaseMbid,
    EnrichmentStep LyricsStep = EnrichmentStep.Off, EnrichmentStep CreditsStep = EnrichmentStep.Off, bool IsIdentified = true, bool CoverPending = false);

/// <summary>
/// How the lyrics or the credits step of a file stands (<c>enrichment_step.lyrics_step</c>, <c>credits_step</c>).
/// </summary>
public enum EnrichmentStep
{
    /// <summary>
    /// The file has no such step. Its credits are asked for only by the owner when it was imported before 0023 or found by the scanner; its
    /// lyrics get their step with the next portion.
    /// </summary>
    Off,

    /// <summary>
    /// Waits for the next portion.
    /// </summary>
    Pending,

    /// <summary>
    /// The step is over.
    /// </summary>
    Done,

    /// <summary>
    /// Waits for a service that is switched off or did not answer.
    /// </summary>
    Waiting,
}

/// <summary>
/// The text form of <see cref="EnrichmentStep"/> in the database.
/// </summary>
public static class EnrichmentSteps
{
    /// <summary>
    /// Gets the value stored in the database.
    /// </summary>
    /// <param name="step">
    /// The state of the step.
    /// </param>
    /// <returns>
    /// The stored text.
    /// </returns>
    public static string Name(EnrichmentStep step) => step switch
    {
        EnrichmentStep.Pending => "pending",
        EnrichmentStep.Done => "done",
        EnrichmentStep.Waiting => "waiting",
        _ => "off",
    };

    /// <summary>
    /// Reads the stored value.
    /// </summary>
    /// <param name="name">
    /// The stored text.
    /// </param>
    /// <returns>
    /// The state; <see cref="EnrichmentStep.Off"/> for an unknown text.
    /// </returns>
    public static EnrichmentStep Parse(string? name) => name switch
    {
        "pending" => EnrichmentStep.Pending,
        "done" => EnrichmentStep.Done,
        "waiting" => EnrichmentStep.Waiting,
        _ => EnrichmentStep.Off,
    };
}
