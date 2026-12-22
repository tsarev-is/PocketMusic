using System.Text.Json;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Metadata.Lrclib;

/// <summary>
/// Reads the answers of LRCLIB and decides what of a record fits a track: synchronized lyrics are taken only when the duration of
/// the record is within the tolerance of the duration of the track, because lyrics timed to another master would run ahead or behind.
/// </summary>
public static class LrclibParser
{
    /// <summary>
    /// Reads the answer of <c>/api/get</c>.
    /// </summary>
    /// <param name="json">
    /// The body of the answer.
    /// </param>
    /// <returns>
    /// The record, or <see langword="null"/> when the body is not one (the service answered something else than lyrics).
    /// </returns>
    public static LrclibRecord? ParseRecord(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? Record(document.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the answer of <c>/api/search</c>.
    /// </summary>
    /// <param name="json">
    /// The body of the answer.
    /// </param>
    /// <returns>
    /// The records in the order of LRCLIB; <see langword="null"/> when the body is not a list (the service answered something
    /// else than lyrics: that is «сервис недоступен», never «текста нет»).
    /// </returns>
    public static IReadOnlyList<LrclibRecord>? ParseSearch(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(Record).ToList()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Decides what of a record is taken for a track.
    /// </summary>
    /// <param name="record">
    /// The record of LRCLIB.
    /// </param>
    /// <param name="query">
    /// The track.
    /// </param>
    /// <param name="tolerance">
    /// How far the durations may be apart for the synchronized text.
    /// </param>
    /// <returns>
    /// The answer for the track.
    /// </returns>
    public static LyricsAnswer Evaluate(LrclibRecord record, LyricsQuery query, TimeSpan tolerance)
    {
        var synced = Clean(record.SyncedLyrics);
        var plain = Clean(record.PlainLyrics);
        if (synced is not null && !LrcParser.IsSynced(synced))
        {
            // A synchronized field without one time mark is a plain text.
            plain ??= synced;
            synced = null;
        }

        if (synced is null && plain is null)
        {
            return record.Instrumental ? LyricsAnswer.Instrumental : LyricsAnswer.None;
        }

        if (synced is not null && Fits(record, query, tolerance))
        {
            return new LyricsAnswer(LyricsAnswerKind.Synced, plain, synced);
        }

        // The timings do not fit this file: only the plain text LRCLIB gave is kept, when it gave one.
        return plain is null ? LyricsAnswer.None : new LyricsAnswer(LyricsAnswerKind.Plain, plain);
    }

    /// <summary>
    /// Picks the record of a search that is the track: the same title and artist, the synchronized text with a fitting duration first,
    /// then the nearest duration.
    /// </summary>
    /// <param name="records">
    /// The records of the search.
    /// </param>
    /// <param name="query">
    /// The track.
    /// </param>
    /// <param name="tolerance">
    /// How far the durations may be apart for the synchronized text.
    /// </param>
    /// <returns>
    /// The answer for the track; <see cref="LyricsAnswer.None"/> when no record is the track.
    /// </returns>
    public static LyricsAnswer Choose(IReadOnlyList<LrclibRecord> records, LyricsQuery query, TimeSpan tolerance)
    {
        var title = NameNormalizer.Normalize(query.Title);
        var artist = NameNormalizer.Normalize(query.Artist);
        var best = records
            .Where(r => NameNormalizer.Normalize(r.TrackName) == title && NameNormalizer.Normalize(r.ArtistName) == artist)
            .Select((record, index) => (Answer: Evaluate(record, query, tolerance), Fits: Fits(record, query, tolerance), Distance: Distance(record, query), index))
            // The tolerance of the duration is about timings, which an instrumental has none of: a record marked as instrumental
            // speaks for the track on another master too, but only when no record of the same title and artist has words.
            .Where(c => c.Answer.Kind != LyricsAnswerKind.None)
            .OrderBy(c => c.Answer.Kind switch
            {
                LyricsAnswerKind.Synced => 0,
                LyricsAnswerKind.Instrumental when c.Fits => 1,
                LyricsAnswerKind.Plain => 2,
                _ => 3,
            })
            .ThenBy(c => c.Distance)
            .ThenBy(c => c.index)
            .FirstOrDefault();
        return best.Answer ?? LyricsAnswer.None;
    }

    private static bool Fits(LrclibRecord record, LyricsQuery query, TimeSpan tolerance) =>
        query.DurationMs is not null && record.DurationSeconds is not null && Distance(record, query) <= tolerance.TotalSeconds;

    private static double Distance(LrclibRecord record, LyricsQuery query) =>
        query.DurationMs is { } ms && record.DurationSeconds is { } seconds ? Math.Abs(seconds - ms / 1000.0) : double.MaxValue;

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n', ' ');

    private static LrclibRecord Record(JsonElement element) => new(
        Text(element, "trackName") ?? Text(element, "name") ?? string.Empty,
        Text(element, "artistName") ?? string.Empty,
        Text(element, "albumName"),
        element.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number ? duration.GetDouble() : null,
        element.TryGetProperty("instrumental", out var instrumental) && instrumental.ValueKind == JsonValueKind.True,
        Text(element, "plainLyrics"),
        Text(element, "syncedLyrics"));

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
