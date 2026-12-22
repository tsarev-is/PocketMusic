using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// Finds the groups «Возможные дубликаты»: pairs of tracks whose primary files have durations within
/// <see cref="DurationWindowMs"/> (a sorted pass), then whose Chromaprint fingerprints agree in at least <see cref="DuplicateSimilarity"/>
/// of the bits on the aligned part. Tracks of two known different editions are never paired, nor a pair the owner marked «Это разные
/// треки». The groups are the connected components of the pairs. A file without a fingerprint (not analysed yet) is in no group.
/// </summary>
public static class DuplicateFinder
{
    /// <summary>
    /// The share of equal fingerprint bits from which two files are offered as one recording. Tuned on the owner's collection.
    /// </summary>
    public const double DuplicateSimilarity = 0.85;

    /// <summary>
    /// The largest difference of durations of a pair, in milliseconds.
    /// </summary>
    public const long DurationWindowMs = 2000;

    /// <summary>
    /// The SQL of the files that take part: the primary published file of every visible track, with its fingerprint.
    /// </summary>
    internal const string CandidateSql =
        """
        SELECT t.id, f.id, coalesce(t.title_override, rec.title), coalesce(ar.name, ''), coalesce(r.title, ''), f.codec,
            coalesce(a.effective_bitrate_kbps, f.bitrate), coalesce(p.source, 'local_scan'), f.path, f.sha256,
            coalesce(f.duration_ms, a.fp_duration_ms), a.fingerprint, r.mbid
        FROM v_track_visible t
        JOIN recording rec ON rec.id = t.recording_id
        JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
        JOIN file f ON f.id = tf.file_id AND f.publish_state = 'published'
        JOIN file_analysis a ON a.file_id = f.id AND a.state = 'done' AND a.fingerprint IS NOT NULL
        LEFT JOIN release r ON r.id = t.release_id
        LEFT JOIN artist ar ON ar.id = (SELECT ra.artist_id FROM recording_credit ra
            WHERE ra.recording_id = rec.id AND ra.role = 'primary' ORDER BY ra.position LIMIT 1)
        LEFT JOIN provenance p ON p.id = (SELECT max(id) FROM provenance WHERE file_id = f.id)
        """;

    /// <summary>
    /// The key of «Это разные треки» for two files: their SHA-256 in order, so that a move keeps the choice.
    /// </summary>
    /// <param name="a">
    /// One copy.
    /// </param>
    /// <param name="b">
    /// The other.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    public static string PairKey(DuplicateCopy a, DuplicateCopy b)
    {
        var first = a.Sha256 ?? "file:" + a.FileId;
        var second = b.Sha256 ?? "file:" + b.FileId;
        return string.CompareOrdinal(first, second) <= 0 ? first + "|" + second : second + "|" + first;
    }

    /// <summary>
    /// The key of «Это разные треки» for two files by their library IDs, kept next to <see cref="PairKey"/>: it holds while a hash is not
    /// known yet and after it becomes known.
    /// </summary>
    /// <param name="a">
    /// One copy.
    /// </param>
    /// <param name="b">
    /// The other.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    public static string FilePairKey(DuplicateCopy a, DuplicateCopy b) =>
        "file:" + Math.Min(a.FileId, b.FileId) + "|file:" + Math.Max(a.FileId, b.FileId);

    /// <summary>
    /// Finds the groups on a reading connection.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <returns>
    /// The groups, each with its best copy first.
    /// </returns>
    public static IReadOnlyList<DuplicateGroup> Find(SqliteConnection c)
    {
        var rows = c.Query(CandidateSql, r => new Candidate(
            new DuplicateCopy(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.GetInt32OrNull(6), r.GetString(7), r.GetString(8)) { Sha256 = r.GetStringOrNull(9) },
            r.GetInt64OrNull(10) ?? 0, r.GetString(11), r.GetStringOrNull(12)));
        var dismissed = c.Query("SELECT subject_key FROM health_dismissal WHERE kind = 'duplicate_pair'", r => r.GetString(0))
            .ToHashSet(StringComparer.Ordinal);
        return Group(rows, dismissed);
    }

    private static IReadOnlyList<DuplicateGroup> Group(List<Candidate> rows, HashSet<string> dismissed)
    {
        rows.Sort((x, y) => x.DurationMs.CompareTo(y.DurationMs));
        var parent = Enumerable.Range(0, rows.Count).ToArray();
        var members = Enumerable.Range(0, rows.Count).ToDictionary(i => i, i => new List<int> { i });
        var linked = new bool[rows.Count];

        // Two copies that may never be one group: two known editions, a pair the owner separated, or one track.
        bool Apart(Candidate a, Candidate b) =>
            a.Copy.TrackId == b.Copy.TrackId
            || (a.ReleaseMbid is not null && b.ReleaseMbid is not null && !string.Equals(a.ReleaseMbid, b.ReleaseMbid, StringComparison.OrdinalIgnoreCase))
            || (dismissed.Count > 0 && (dismissed.Contains(PairKey(a.Copy, b.Copy)) || dismissed.Contains(FilePairKey(a.Copy, b.Copy))));

        // The fingerprints are compared first, on every core: the comparisons are the cost of the report (5 000 files make about
        // 275 000 pairs within the window). The groups are then built in the order of the durations, as one pass would build them.
        var decoded = new uint[rows.Count][];
        Parallel.For(0, rows.Count, i => decoded[i] = ChromaprintCodec.Decode(rows[i].Fingerprint) ?? []);
        var similar = new List<int>?[rows.Count];
        Parallel.For(0, rows.Count, i => similar[i] = SimilarAfter(rows, decoded, i, Apart));

        for (var i = 0; i < rows.Count; i++)
        {
            foreach (var j in similar[i] ?? [])
            {
                var ra = Find(parent, i);
                var rb = Find(parent, j);
                if (ra == rb)
                {
                    continue;
                }

                // A third copy must not join what may never be one group: every member of one side is checked against the other.
                if (members[ra].Any(x => members[rb].Any(y => Apart(rows[x], rows[y]))))
                {
                    continue;
                }

                var root = Math.Min(ra, rb);
                var other = Math.Max(ra, rb);
                parent[other] = root;
                members[root].AddRange(members[other]);
                members.Remove(other);
                linked[i] = linked[j] = true;
            }
        }

        return Enumerable.Range(0, rows.Count).Where(i => linked[i])
            .GroupBy(i => Find(parent, i))
            .Select(group => new DuplicateGroup(group.Select(i => rows[i].Copy)
                .OrderByDescending(copy => Rank(copy.Codec)).ThenByDescending(copy => copy.BitrateKbps ?? 0).ThenBy(copy => copy.TrackId).ToList()))
            .Where(group => group.Copies.Count > 1)
            .OrderBy(group => group.Copies[0].Artist, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(group => group.Copies[0].Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The later rows within the duration window whose fingerprints reach the bar against the row <paramref name="i"/>. Compiled optimized
    /// at once: the report runs it a few times per process, too few for the tiered compilation to catch up.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static List<int>? SimilarAfter(List<Candidate> rows, uint[][] decoded, int i, Func<Candidate, Candidate, bool> apart)
    {
        List<int>? similar = null;
        var a = rows[i];
        for (var j = i + 1; j < rows.Count && rows[j].DurationMs - a.DurationMs <= DurationWindowMs; j++)
        {
            var b = rows[j];
            if (apart(a, b))
            {
                continue;
            }

            // The same bytes in two folders are the surest copy of all: there is nothing to compare.
            if ((a.Copy.Sha256 is { } sha && sha == b.Copy.Sha256) || ChromaprintCodec.Reaches(decoded[i], decoded[j], DuplicateSimilarity)
                && Similarity(a, b, decoded[i], decoded[j]) >= DuplicateSimilarity)
            {
                (similar ??= []).Add(j);
            }
        }

        return similar;
    }

    // The full comparisons of files whose fingerprints did not change are kept for the next read of the report.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(long, int, long, int), double> Similarities = new();
    private const int MaxRemembered = 500_000;

    private static double Similarity(Candidate a, Candidate b, uint[] left, uint[] right)
    {
        var (first, second) = a.Copy.FileId <= b.Copy.FileId ? (a, b) : (b, a);
        var key = (first.Copy.FileId, first.FingerprintHash, second.Copy.FileId, second.FingerprintHash);
        if (Similarities.TryGetValue(key, out var known))
        {
            return known;
        }

        if (Similarities.Count >= MaxRemembered)
        {
            Similarities.Clear();
        }

        var value = ChromaprintCodec.Similarity(left, right);
        Similarities[key] = value;
        return value;
    }

    private static int Rank(string codec) => codec == "flac" ? 1 : 0;

    private static int Find(int[] parent, int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }

        return i;
    }

    private sealed record Candidate(DuplicateCopy Copy, long DurationMs, string Fingerprint, string? ReleaseMbid)
    {
        public int FingerprintHash { get; } = StringComparer.Ordinal.GetHashCode(Fingerprint);
    }
}
