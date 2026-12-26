using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// Finds the groups «Возможные дубликаты»: pairs of tracks whose primary files have durations within
/// <see cref="DurationWindowMs"/> (a sorted pass), then whose Chromaprint fingerprints agree in at least <see cref="DuplicateSimilarity"/>
/// of the bits on the aligned part. Two songs of one name, one artist and about one length are a pair as well: a fingerprint, when both files have one,
/// only has to say that the sound is the same at some speed. Tracks of two known different editions are never paired, nor a pair the owner marked
/// «Это разные треки». The groups are the connected components of the pairs.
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
    /// The share of equal bits from which two files of one name are one recording at another speed.
    /// </summary>
    internal const double SameSoundAtAnySpeed = 0.72;

    // Two files of one name: a cut of the silence or a changed speed, not another version.
    private const long NamedWindowMs = 7000;
    private const double NamedWindowShare = 0.04;

    private const double SureSimilarity = 0.95;
    private const long SureWindowMs = 1000;
    private const long SureWindowOfAlbumMs = 3000;
    private const long ShortMs = 60_000;

    /// <summary>
    /// The SQL of the files that take part: the primary published file of every visible track, with its fingerprint when it has one.
    /// </summary>
    internal const string CandidateSql =
        """
        SELECT t.id, f.id, coalesce(t.title_override, rec.title), coalesce(ar.name, ''), coalesce(r.title, ''), f.codec,
            coalesce(a.effective_bitrate_kbps, f.bitrate), coalesce(p.source, 'local_scan'), f.path, f.sha256,
            coalesce(f.duration_ms, a.fp_duration_ms), CASE WHEN a.state = 'done' THEN a.fingerprint END, r.mbid, t.recording_id, t.release_id,
            (SELECT count(*) FROM track o WHERE o.release_id = t.release_id AND +o.state = 'active'), coalesce(t.disc_no, 1), t.track_no, t.uid, f.bitrate,
            EXISTS (SELECT 1 FROM owner_edit e WHERE e.file_id = f.id AND e.revision > 0), r.source_edition,
            EXISTS (SELECT 1 FROM restored_track x WHERE x.track_id = t.id)
        FROM v_track_visible t
        JOIN recording rec ON rec.id = t.recording_id
        JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
        JOIN file f ON f.id = tf.file_id AND f.publish_state = 'published'
        LEFT JOIN file_analysis a ON a.file_id = f.id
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
        return PairKey(a.Sha256 ?? "file:" + a.FileId, b.Sha256 ?? "file:" + b.FileId);
    }

    internal static string PairKey(string first, string second) =>
        string.CompareOrdinal(first, second) <= 0 ? first + "|" + second : second + "|" + first;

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
    public static IReadOnlyList<DuplicateGroup> Find(SqliteConnection c) => FindAll(c).Groups;

    /// <summary>
    /// Finds the groups, and the pairs in them that may be merged without the owner.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <returns>
    /// The groups and the sure pairs; every track is in one pair at most.
    /// </returns>
    internal static (IReadOnlyList<DuplicateGroup> Groups, IReadOnlyList<SureCopy> Sure) FindAll(SqliteConnection c) => FindAmong(c, "");

    /// <summary>
    /// Finds the groups among the tracks the owner was asked about: only these are compared, so it is cheap enough for Home.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <returns>
    /// The groups that are still a question.
    /// </returns>
    internal static IReadOnlyList<DuplicateGroup> FindOffered(SqliteConnection c) => c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM duplicate_offer)") == 0 ? []
        : [.. FindAmong(c, " WHERE t.id IN (SELECT track_id FROM duplicate_offer)").Groups.Where(group => group.IsQuestion)];

    private static (IReadOnlyList<DuplicateGroup> Groups, IReadOnlyList<SureCopy> Sure) FindAmong(SqliteConnection c, string condition)
    {
        var credits = c.Query("SELECT ra.recording_id, a.name FROM recording_credit ra JOIN artist a ON a.id = ra.artist_id WHERE a.kind <> 'unknown' ORDER BY ra.position",
            r => (Recording: r.GetInt64(0), Name: r.GetString(1))).ToLookup(r => r.Recording, r => r.Name);
        var rows = c.Query(CandidateSql + condition, r => new Candidate(
            new DuplicateCopy(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.GetInt32OrNull(6), r.GetString(7), r.GetString(8)) { Sha256 = r.GetStringOrNull(9) },
            r.GetInt64OrNull(10) ?? 0, r.GetStringOrNull(11), r.GetStringOrNull(12))
        {
            Song = SongName.Of(r.GetString(2), [.. credits[r.GetInt64(13)]]), ReleaseId = r.GetInt64OrNull(14), ReleaseTracks = r.GetInt64(15), Disc = r.GetInt32(16),
            Number = r.GetInt32OrNull(17), Uid = r.GetStringOrNull(18), FileBitrate = r.GetInt32OrNull(19) ?? 0, IsOwners = r.GetBoolean(20) || r.GetBoolean(22), SourceEdition = r.GetStringOrNull(21), IsRestored = r.GetBoolean(22),
        });
        var dismissed = c.Query("SELECT subject_key FROM health_dismissal WHERE kind = 'duplicate_pair'", r => r.GetString(0))
            .ToHashSet(StringComparer.Ordinal);
        return Group(rows, dismissed);
    }

    private static (IReadOnlyList<DuplicateGroup> Groups, IReadOnlyList<SureCopy> Sure) Group(List<Candidate> rows, HashSet<string> dismissed)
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

        // The fingerprints are compared first, on every core the interface leaves free: the comparisons are the cost of the report (5 000 files make about
        // 275 000 pairs within the window). The groups are then built in the order of the durations, as one pass would build them.
        var quiet = new ParallelOptions { TaskScheduler = QuietThreads.Scheduler };
        var decoded = new uint[rows.Count][];
        Parallel.For(0, rows.Count, quiet, i => decoded[i] = ChromaprintCodec.Decode(rows[i].Fingerprint) ?? []);
        var similar = new List<int>?[rows.Count];
        Parallel.For(0, rows.Count, quiet, i => similar[i] = SimilarAfter(rows, decoded, i, Apart));
        var sure = Named(rows, decoded, similar, Apart);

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

        var groups = Enumerable.Range(0, rows.Count).Where(i => linked[i])
            .GroupBy(i => Find(parent, i))
            .Select(group => new DuplicateGroup(group.Select(i => rows[i].Copy)
                .OrderByDescending(copy => Rank(copy.Codec)).ThenByDescending(copy => copy.BitrateKbps ?? 0).ThenBy(copy => copy.TrackId).ToList())
            {
                IsQuestion = group.Any(x => group.Any(y => x < y && IsQuestion(rows[x], rows[y]))),
            })
            .Where(group => group.Copies.Count > 1)
            .OrderBy(group => group.Copies[0].Artist, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(group => group.Copies[0].Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return (groups, sure);
    }

    // The pairs of one name join the pairs of one sound. What is sure among them is returned.
    private static List<SureCopy> Named(List<Candidate> rows, uint[][] decoded, List<int>?[] similar, Func<Candidate, Candidate, bool> apart)
    {
        var sure = new List<(Candidate Kept, Candidate Dropped)>();
        var repeated = new List<(Candidate A, Candidate B)>();
        foreach (var same in Enumerable.Range(0, rows.Count).Where(i => rows[i].Song is not null).GroupBy(i => rows[i].Song!.Title, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var members = same.ToList();
            for (var x = 0; x < members.Count; x++)
            {
                for (var y = x + 1; y < members.Count; y++)
                {
                    var (i, j) = (members[x], members[y]);
                    var (a, b) = (rows[i], rows[j]);
                    var difference = Math.Abs(a.DurationMs - b.DurationMs);
                    // «Clean» and «Explicit» are two songs; a copy without a mark may be either.
                    if (!a.Song!.IsBySameArtist(b.Song!) || a.Song.Words is { } words && b.Song!.Words is { } others && words != others || apart(a, b) || difference > Math.Min(NamedWindowMs, Math.Max(a.DurationMs, b.DurationMs) * NamedWindowShare))
                    {
                        continue;
                    }

                    var heard = decoded[i].Length > 0 && decoded[j].Length > 0;
                    var isLinked = similar[i]?.Contains(j) == true;
                    if (!isLinked && !IsQuestion(a, b))
                    {
                        continue;
                    }

                    if (!isLinked && heard && ChromaprintCodec.SimilarityAtAnySpeed(decoded[i], decoded[j]) < SameSoundAtAnySpeed)
                    {
                        continue;
                    }

                    if (!isLinked)
                    {
                        (similar[i] ??= []).Add(j);
                    }

                    var isSound = a.Copy.Sha256 is { } sha && sha == b.Copy.Sha256
                        || a.Song.Words == b.Song!.Words && (heard ? difference <= DurationWindowMs && Similarity(a, b, decoded[i], decoded[j]) >= SureSimilarity
                            : a.DurationMs >= ShortMs && difference <= (a.ReleaseId == b.ReleaseId ? SureWindowOfAlbumMs : SureWindowMs));
                    if (isSound && Kept(a, b) is var (kept, dropped))
                    {
                        sure.Add((kept, dropped));
                    }
                    else if (isSound && a.ReleaseId != b.ReleaseId && Math.Min(a.ReleaseTracks, b.ReleaseTracks) > 1 && IsSameFile(a, b))
                    {
                        repeated.Add((a, b));
                    }
                }
            }
        }

        sure.AddRange(OfRepeatedAlbums(repeated));

        // A third copy waits for the next look: by then one of the two is gone.
        var used = new HashSet<long>();
        return [.. sure.OrderBy(p => p.Kept.Uid, StringComparer.Ordinal).ThenBy(p => p.Kept.Copy.TrackId).ThenBy(p => p.Dropped.Uid, StringComparer.Ordinal)
            .Where(p => !used.Contains(p.Kept.Copy.TrackId) && !used.Contains(p.Dropped.Copy.TrackId))
            .Where(p => used.Add(p.Kept.Copy.TrackId) && used.Add(p.Dropped.Copy.TrackId)).Select(p => new SureCopy(p.Kept.Copy, p.Dropped.Copy))];
    }

    // The same recording from the same source: only the names in the file differ.
    private static bool IsSameFile(Candidate a, Candidate b) => a.Copy.Sha256 is { } sha && sha == b.Copy.Sha256
        || Math.Abs(a.DurationMs - b.DurationMs) <= 1 && a.FileBitrate == b.FileBitrate && string.Equals(a.Copy.Codec, b.Copy.Codec, StringComparison.OrdinalIgnoreCase);

    // A song on its album and on a collection of the best is no copy, and neither are two songs an album itself has under one name.
    // What was taken back from the trash is wanted.
    private static bool IsQuestion(Candidate a, Candidate b) => !a.IsRestored && !b.IsRestored && (
        a.ReleaseId is not null && a.ReleaseId == b.ReleaseId ? a.Disc == b.Disc && a.Number == b.Number || IsSameFile(a, b)
        : Math.Min(a.ReleaseTracks, b.ReleaseTracks) <= 1 || IsSameFile(a, b) && !(a.IsKnownEdition && b.IsKnownEdition));

    // An album of no known edition whose every song is in another album too: a copy of that album, or of a part of it, with other names in the files.
    private static IEnumerable<(Candidate Kept, Candidate Dropped)> OfRepeatedAlbums(List<(Candidate A, Candidate B)> repeated)
    {
        foreach (var album in repeated.SelectMany(p => new[] { (Own: p.A, Other: p.B), (Own: p.B, Other: p.A) }).GroupBy(p => (Own: p.Own.ReleaseId, Other: p.Other.ReleaseId)))
        {
            var songs = album.GroupBy(p => p.Own.Copy.TrackId).ToList();
            var (own, other) = album.First();
            var isLess = own.ReleaseTracks != other.ReleaseTracks ? own.ReleaseTracks < other.ReleaseTracks
                : other.IsKnownEdition || string.CompareOrdinal(album.Min(p => p.Own.Uid), album.Min(p => p.Other.Uid)) > 0;
            if (songs.Count == own.ReleaseTracks && !own.IsKnownEdition && isLess && !songs.Exists(s => s.First().Own.IsOwners))
            {
                foreach (var pair in album)
                {
                    yield return (pair.Other, pair.Own);
                }
            }
        }
    }

    // Which copy stays is decided by what two paired devices know alike: both may look at the same time. No album loses a song by it, and no song gets worse.
    private static (Candidate Kept, Candidate Dropped)? Kept(Candidate a, Candidate b)
    {
        if (a.ReleaseId is not null && a.ReleaseId == b.ReleaseId)
        {
            if (a.Disc != b.Disc || a.Number != b.Number)
            {
                return null;
            }
        }
        else if (Math.Min(a.ReleaseTracks, b.ReleaseTracks) > 1)
        {
            return null;
        }
        else if (a.ReleaseTracks > 1 || b.ReleaseTracks > 1)
        {
            var (inAlbum, alone) = a.ReleaseTracks > 1 ? (a, b) : (b, a);
            return !alone.IsOwners && inAlbum.Quality * 1.1 >= alone.Quality ? (inAlbum, alone) : null;
        }

        var (kept, dropped) = a.Quality > b.Quality || a.Quality == b.Quality && string.CompareOrdinal(a.Uid, b.Uid) <= 0 ? (a, b) : (b, a);
        return dropped.IsOwners ? null : (kept, dropped);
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

    private sealed record Candidate(DuplicateCopy Copy, long DurationMs, string? Fingerprint, string? ReleaseMbid)
    {
        public int FingerprintHash { get; } = StringComparer.Ordinal.GetHashCode(Fingerprint ?? string.Empty);

        public SongName? Song { get; init; }

        public long? ReleaseId { get; init; }

        public long ReleaseTracks { get; init; }

        public int Disc { get; init; }

        public int? Number { get; init; }

        public string? Uid { get; init; }

        public int FileBitrate { get; init; }

        public bool IsOwners { get; init; }

        public bool IsRestored { get; init; }

        public string? SourceEdition { get; init; }

        public bool IsKnownEdition => ReleaseMbid is not null || SourceEdition is not null;

        // Bits of a newer codec say more.
        public double Quality => Copy.Codec.ToLowerInvariant() switch
        {
            "flac" or "alac" or "pcm" or "wav" => 10_000,
            "opus" => FileBitrate * 1.3,
            "aac" or "vorbis" => FileBitrate * 1.15,
            _ => FileBitrate,
        };
    }

    /// <summary>
    /// The name of a song and who sings it, as two copies are compared by them.
    /// </summary>
    private sealed record SongName(string Title, string First, IReadOnlySet<string> Artists)
    {
        /// <summary>
        /// The mark of its words, «explicit» or «clean version».
        /// </summary>
        public string? Words { get; private init; }

        public static SongName? Of(string title, IReadOnlyList<string> credits)
        {
            var artists = credits.SelectMany(name => CreditText.Names(name).Append(name)).ToList();
            var clean = TagNoise.WithoutArtist(TagNoise.WithoutNoise(title), credits);
            var (main, guests) = CreditText.SplitGuests(clean);
            if (clean.Length > main.Length && clean.StartsWith(main, StringComparison.Ordinal) && clean.IndexOf(" - ", main.Length, StringComparison.Ordinal) >= 0)
            {
                // «Artist ft. Guest - Song»: what stands before the guest is not the song.
                (main, guests) = (clean, []);
            }

            var name = NameNormalizer.Normalize(main);
            return artists.Count == 0 || name.Length == 0 || TagNoise.IsGenericTitle(main) ? null
                : new SongName(name, TranslitKey.Compute(NameNormalizer.Normalize(CreditText.Names(credits[0]).FirstOrDefault() ?? credits[0])),
                    artists.Concat(guests.SelectMany(CreditText.Names)).Select(a => TranslitKey.Compute(NameNormalizer.Normalize(a))).ToHashSet(StringComparer.Ordinal))
                {
                    Words = TagNoise.ExplicitMark(title) is { } mark ? NameNormalizer.Normalize(mark.Trim('(', ')', '[', ']')) : null,
                };
        }

        public bool IsBySameArtist(SongName other) => First == other.First || Artists.IsSubsetOf(other.Artists) || other.Artists.IsSubsetOf(Artists);
    }
}
