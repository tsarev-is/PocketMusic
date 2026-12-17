using System.Globalization;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// A file of the library whose tag facts are not read yet.
/// </summary>
/// <param name="Id">
/// <c>file.id</c>.
/// </param>
/// <param name="Path">
/// Absolute path.
/// </param>
/// <param name="Size">
/// Size the row holds.
/// </param>
/// <param name="Mtime">
/// Modification time the row holds.
/// </param>
internal sealed record PendingFile(long Id, string Path, long Size, long Mtime);

/// <summary>
/// Where a new file of the rule is laid out.
/// </summary>
/// <param name="Choice">
/// The album artist the rule chose.
/// </param>
/// <param name="Album">
/// The album title of the folder for «Various Artists»: one spelling for every file of the album, so that equivalent spellings do
/// not make two folders; <see langword="null"/> to use the file's own.
/// </param>
internal sealed record NewFileChoice(AlbumArtistChoice Choice, string? Album);

/// <summary>
/// The database side of <see cref="CompilationRule"/>: every pass derives, from the tag facts kept
/// in the <c>file</c> rows, the album each track of the rule belongs in, and moves the tracks that are elsewhere. Nothing is
/// remembered about earlier passes, so the files and their tags alone decide, whatever order they came in. Files are never
/// opened and never moved.
/// </summary>
internal static class CompilationAssembly
{
    /// <summary>
    /// A file whose facts let the rule apply (the alias of the file is <c>f</c>).
    /// </summary>
    internal const string CandidateFile =
        "f.facts_read_at IS NOT NULL AND f.fact_album_artist = 0 AND f.fact_compilation = 0 AND f.fact_release_mbid = 0 "
        + "AND f.fact_album_norm IS NOT NULL AND f.fact_artist IS NOT NULL";

    /// <summary>
    /// Re-derives the albums of the rule's tracks and moves the tracks that are not where the rule puts them, inside the caller's
    /// write transaction. Only tracks with a file in the library vote; a track whose files are all missing keeps its ID and follows
    /// the decision of its album. A track keeps its ID, recording, ♥, history and playlists; the «Продолжить» position of an album
    /// follows its track, and the ♥ of an album goes with it into the album it merges into. A track of a hidden album stays where
    /// it is (and so stays hidden) until the album is shown again, and a visible track never goes into a hidden album.
    /// </summary>
    /// <param name="c">
    /// The writer's connection, inside a transaction.
    /// </param>
    /// <param name="albums">
    /// Normalised album titles to look at, or <see langword="null"/> for the whole library.
    /// </param>
    /// <param name="now">
    /// Unix milliseconds.
    /// </param>
    /// <returns>
    /// The tracks that changed their album.
    /// </returns>
    internal static IReadOnlyList<long> Assemble(SqliteConnection c, IReadOnlyCollection<string>? albums, long now)
    {
        if (albums is { Count: 0 })
        {
            return [];
        }

        var blocked = LoadBlocked(c);
        var members = LoadMembers(c, albums).Where(m => !blocked.Contains(m.AlbumNorm)).ToList();
        if (members.Count == 0)
        {
            return [];
        }

        var choices = Choose(members);
        var targets = new Dictionary<TargetKey, long>();
        var moves = new List<(Member Member, long Target)>();
        foreach (var member in members)
        {
            var choice = choices.GetValueOrDefault(member.TrackId);
            if (member.ReleaseHiddenAt is not null || IsInPlace(member, choice))
            {
                continue;
            }

            var key = TargetKey.For(member, choice);
            if (!targets.TryGetValue(key, out var target))
            {
                target = FindOrCreateTarget(c, key, members, choices, now);
                targets[key] = target;
            }

            if (target != member.ReleaseId)
            {
                moves.Add((member, target));
            }
        }

        if (moves.Count == 0)
        {
            return [];
        }

        foreach (var (member, target) in moves)
        {
            c.Execute("UPDATE track SET release_id = @r WHERE id = @t", ("@r", target), ("@t", member.TrackId));
            c.Execute(
                "UPDATE release SET disc_count = max(disc_count, @dc), date = coalesce(date, @date) WHERE id = @r",
                ("@dc", Math.Max(1, member.Disc ?? 1)), ("@date", YearText(member.Year)), ("@r", target));
        }

        FollowResumePoints(c, moves.Select(m => (m.Member.TrackId, m.Member.ReleaseId, m.Target)).ToList());
        var sources = moves.Where(m => m.Member.ReleaseId is not null)
            .GroupBy(m => m.Member.ReleaseId!.Value)
            .OrderBy(g => g.Key)
            .ToList();
        foreach (var source in sources)
        {
            var sent = source.Select(m => m.Target).Distinct().ToList();
            if (sent.Count == 1 && c.Scalar<long>("SELECT count(*) FROM track WHERE release_id = @r AND state <> 'deleted'", ("@r", source.Key)) == 0)
            {
                PassReleaseGroup(c, source.Key, sent[0]);
            }
        }

        foreach (var release in moves.Select(m => m.Target).Concat(sources.Select(s => s.Key)).Distinct())
        {
            LibraryIndexer.RecomputeReleaseArtwork(c, release);
        }

        foreach (var source in sources)
        {
            c.Execute(
                "DELETE FROM release WHERE id = @r AND hidden_at IS NULL AND NOT EXISTS (SELECT 1 FROM track WHERE release_id = @r)",
                ("@r", source.Key));
        }

        LibraryIndexer.Cleanup(c, null);
        return moves.Select(m => m.Member.TrackId).ToList();
    }

    /// <summary>
    /// The album artist and folder a new file of the rule is laid out under: the rule over the tracks the library holds of its album,
    /// the other files that come with it and the file itself.
    /// </summary>
    /// <param name="c">
    /// A connection.
    /// </param>
    /// <param name="libraryRoot">
    /// Absolute path of <c>Library/</c>.
    /// </param>
    /// <param name="file">
    /// Facts of the new file.
    /// </param>
    /// <param name="peers">
    /// Facts of the other files of its batch that are not published yet.
    /// </param>
    /// <returns>
    /// The choice of the rule; <see langword="null"/> when the file stays under its own album artist.
    /// </returns>
    internal static NewFileChoice? ChooseForNewFile(SqliteConnection c, string libraryRoot, TagFacts file, IReadOnlyList<TagFacts>? peers)
    {
        if (!file.IsCandidate)
        {
            return null;
        }

        var album = file.AlbumNorm;
        const long self = -1;
        var group = new Dictionary<(int, int?, string, string), (CompilationMember Member, string Album)>();
        void Add(long id, string titleNorm, string artist, string spelling, int? year, int? disc, int? track)
        {
            // Two copies of one track count once, wherever they are: in the library, in the batch or both.
            group.TryAdd(
                (disc ?? 1, track, titleNorm, NameNormalizer.Normalize(artist)),
                (new CompilationMember(id, album, year, artist, disc, track), spelling));
        }

        Add(self, file.TitleNorm, file.Artist!, file.Album!, file.Year, file.DiscNo, file.TrackNo);
        var known = LoadMembers(c, [album]).Where(m => m.AlbumNorm == album && m.Available).ToList();
        foreach (var member in known)
        {
            Add(member.TrackId, member.TitleNorm, member.Artist, member.Album, member.Year, member.Disc, member.Track);
        }

        var next = self;
        foreach (var peer in peers ?? [])
        {
            if (peer.IsCandidate && peer.AlbumNorm == album)
            {
                Add(--next, peer.TitleNorm, peer.Artist!, peer.Album!, peer.Year, peer.DiscNo, peer.TrackNo);
            }
        }

        var choice = CompilationRule.Evaluate(group.Values.Select(v => v.Member).ToList()).GetValueOrDefault(self);
        if (choice is not { IsVarious: true })
        {
            return choice is null ? null : new NewFileChoice(choice, null);
        }

        var sameYear = group.Values.Where(v => v.Member.Year == file.Year).ToList();
        var folder = ExistingFolder(c, libraryRoot, known.Where(m => m.Year == file.Year).Select(m => m.TrackId).ToList(), file.Year);
        return new NewFileChoice(choice, folder ?? sameYear.Select(v => v.Album).Order(StringComparer.Ordinal).First());
    }

    /// <summary>
    /// The albums a batch of index requests may change: the album of each file's new tags and of the facts its row had before.
    /// Read before the requests are indexed.
    /// </summary>
    /// <param name="c">
    /// The writer's connection.
    /// </param>
    /// <param name="requests">
    /// The requests.
    /// </param>
    /// <returns>
    /// Normalised album titles.
    /// </returns>
    internal static HashSet<string> AlbumsOf(SqliteConnection c, IEnumerable<IndexRequest> requests)
    {
        var albums = new HashSet<string>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            if (!string.IsNullOrWhiteSpace(request.Tags.Album))
            {
                albums.Add(NameNormalizer.Normalize(request.Tags.Album));
            }

            foreach (var before in c.Query(
                "SELECT fact_album_norm FROM file WHERE (path = @p OR id = @id) AND fact_album_norm IS NOT NULL",
                r => r.GetString(0),
                ("@p", request.Facts.Path), ("@id", request.ReplacesFileId)))
            {
                albums.Add(before);
            }
        }

        return albums;
    }

    /// <summary>
    /// The published files without facts whose tracks are in albums of the given title: the album waits for them.
    /// </summary>
    /// <param name="c">
    /// A connection.
    /// </param>
    /// <param name="albumNorm">
    /// Normalised album title.
    /// </param>
    /// <returns>
    /// The files.
    /// </returns>
    internal static List<PendingFile> PendingFilesOf(SqliteConnection c, string albumNorm)
    {
        return c.Query(
            """
            SELECT DISTINCT f.id, f.path, f.size, f.mtime FROM file f
            JOIN track_file tf ON tf.file_id = f.id
            JOIN track t ON t.id = tf.track_id
            JOIN release r ON r.id = t.release_id
            WHERE f.facts_read_at IS NULL AND f.publish_state = 'published' AND t.state <> 'deleted' AND r.title_norm = @a
            ORDER BY f.id
            """,
            r => new PendingFile(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3)),
            ("@a", albumNorm));
    }

    /// <summary>
    /// Saves the facts read from a file whose row had none, unless the file changed since its row was read (the scan that indexes
    /// it writes them then).
    /// </summary>
    /// <param name="c">
    /// The writer's connection.
    /// </param>
    /// <param name="fileId">
    /// The file row.
    /// </param>
    /// <param name="size">
    /// The size the row held when the file was read.
    /// </param>
    /// <param name="mtime">
    /// The modification time the row held when the file was read.
    /// </param>
    /// <param name="facts">
    /// The facts.
    /// </param>
    /// <param name="now">
    /// Unix milliseconds.
    /// </param>
    /// <returns>
    /// The albums the facts change: the album of the facts and of the releases of the file's tracks; empty when nothing was saved.
    /// </returns>
    internal static IReadOnlyCollection<string> WriteFacts(SqliteConnection c, long fileId, long size, long mtime, TagFacts facts, long now)
    {
        var written = c.Execute(
            $"UPDATE file SET {TagFacts.SetColumns} WHERE id = @id AND size = @size AND mtime = @mtime AND facts_read_at IS NULL",
            [.. facts.Parameters(now), ("@id", fileId), ("@size", size), ("@mtime", mtime)]);
        if (written == 0)
        {
            return [];
        }

        var albums = c.Query(
            "SELECT r.title_norm FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN release r ON r.id = t.release_id WHERE tf.file_id = @f",
            r => r.GetString(0),
            ("@f", fileId)).ToHashSet(StringComparer.Ordinal);
        if (facts.AlbumNorm.Length > 0)
        {
            albums.Add(facts.AlbumNorm);
        }

        return albums;
    }

    /// <summary>
    /// Whether a track whose tags changed may stay in the album it is in: the album the rule put it in that still fits its new tags.
    /// The pass that follows checks it again; keeping the album spares it the release ID and «Продолжить» position of a compilation
    /// whose files all got new tags at once.
    /// </summary>
    internal static bool FitsRuleRelease(SqliteConnection c, long? releaseId, TagFacts facts)
    {
        if (releaseId is null || !facts.IsCandidate)
        {
            return false;
        }

        var release = c.Query(
            """
            SELECT a.kind, a.name_norm, r.title_norm, coalesce(r.mbid, ''), r.date FROM release r JOIN artist a ON a.id = r.album_artist_id
            WHERE r.id = @r
            """,
            r => (Kind: r.GetString(0), ArtistNorm: r.GetString(1), TitleNorm: r.GetString(2), Mbid: r.GetString(3), Date: r.GetStringOrNull(4)),
            ("@r", releaseId)).FirstOrDefault();
        if (release == default || release.TitleNorm != facts.AlbumNorm || release.Mbid.Length > 0)
        {
            return false;
        }

        return release.Kind == "various"
            ? YearOf(release.Date) == facts.Year
            : release.Kind == "normal" && release.ArtistNorm == CompilationRule.MainArtist(facts.Artist)
                && release.ArtistNorm != NameNormalizer.Normalize(facts.Artist);
    }

    internal static int? YearOf(string? date)
    {
        return date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : null;
    }

    /// <summary>
    /// The decision of the rule for every member: the tracks with a file in the library decide; a track whose files are all missing
    /// goes where its album goes.
    /// </summary>
    private static Dictionary<long, AlbumArtistChoice> Choose(IReadOnlyList<Member> members)
    {
        var voters = members.Where(m => m.Available).ToList();
        var choices = CompilationRule.Evaluate(voters.Select(m => m.ToRuleMember()).ToList()).ToDictionary();
        var various = voters.Where(m => choices.GetValueOrDefault(m.TrackId) is { IsVarious: true })
            .Select(m => (m.AlbumNorm, m.Year))
            .ToHashSet();
        foreach (var follower in members.Where(m => !m.Available))
        {
            if (various.Contains((follower.AlbumNorm, follower.Year)))
            {
                choices[follower.TrackId] = new AlbumArtistChoice(true, TrackDescriptor.VariousArtistsName);
                continue;
            }

            var main = CompilationRule.MainArtist(follower.Artist);
            var owner = main == NameNormalizer.Normalize(follower.Artist)
                ? null
                : voters.Where(v => v.AlbumNorm == follower.AlbumNorm && v.Year == follower.Year && NameNormalizer.Normalize(v.Artist) == main)
                    .Select(v => v.Artist.Trim())
                    .Order(StringComparer.Ordinal)
                    .FirstOrDefault();
            if (owner is not null)
            {
                choices[follower.TrackId] = new AlbumArtistChoice(false, owner);
            }
        }

        return choices;
    }

    /// <summary>
    /// The folder under <c>Various Artists/</c> the files of the album already lie in, as an album title for <c>LibraryLayout</c>:
    /// a new file joins them instead of making a folder of its own spelling.
    /// </summary>
    private static string? ExistingFolder(SqliteConnection c, string libraryRoot, IReadOnlyList<long> trackIds, int? year)
    {
        if (trackIds.Count == 0)
        {
            return null;
        }

        var various = Path.Combine(libraryRoot, TrackDescriptor.VariousArtistsName) + Path.DirectorySeparatorChar;
        var (list, parameters) = Sql.InList(trackIds);
        var folder = c.Query(
                $"SELECT f.path FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id IN {list} AND f.publish_state = 'published'",
                r => r.GetString(0),
                parameters)
            .Where(p => p.StartsWith(various, StringComparison.Ordinal))
            .Select(p => p[various.Length..].Split(Path.DirectorySeparatorChar))
            .Where(parts => parts.Length == 2)
            .Select(parts => parts[0])
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
        if (folder is null)
        {
            return null;
        }

        var prefix = YearText(year) + " - ";
        return year is not null && folder.StartsWith(prefix, StringComparison.Ordinal) && folder.Length > prefix.Length
            ? folder[prefix.Length..]
            : year is null ? folder : null;
    }

    /// <summary>
    /// Albums whose membership is not known yet: some published file of a track there has no facts (read by the background pass).
    /// </summary>
    private static HashSet<string> LoadBlocked(SqliteConnection c)
    {
        return c.Query(
            """
            SELECT DISTINCT r.title_norm FROM file f
            JOIN track_file tf ON tf.file_id = f.id
            JOIN track t ON t.id = tf.track_id
            JOIN release r ON r.id = t.release_id
            WHERE f.facts_read_at IS NULL AND f.publish_state = 'published' AND t.state <> 'deleted'
            """,
            r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The tracks of the rule with their facts. A track is in the rule when every file of it with facts is a candidate; its facts
    /// are taken over all those files, so it does not matter which copy came first. A track votes when one of its files is in the
    /// library.
    /// </summary>
    private static List<Member> LoadMembers(SqliteConnection c, IReadOnlyCollection<string>? albums)
    {
        var filter = "";
        (string, object?)[] parameters = [];
        if (albums is not null)
        {
            var (list, listParameters) = Sql.InList(albums.ToList(), "al");
            filter = $"AND t.id IN (SELECT tf2.track_id FROM track_file tf2 JOIN file f2 ON f2.id = tf2.file_id WHERE f2.fact_album_norm IN {list})";
            parameters = listParameters;
        }

        return c.Query(
            $"""
            SELECT t.id, t.release_id, t.title_norm, min(f.fact_album_norm), max(f.fact_album_norm), min(f.fact_album), min(f.fact_year),
                min(f.fact_disc), min(f.fact_track), min(f.fact_artist), min(CASE WHEN {CandidateFile} THEN 1 ELSE 0 END),
                r.hidden_at, a.kind, a.name_norm, r.title_norm, coalesce(r.mbid, ''), r.date, max(f.publish_state = 'published')
            FROM track t
            JOIN track_file tf ON tf.track_id = t.id
            JOIN file f ON f.id = tf.file_id AND f.facts_read_at IS NOT NULL
            LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN artist a ON a.id = r.album_artist_id
            WHERE t.state <> 'deleted'
              AND NOT ((r.mbid IS NOT NULL OR coalesce(r.date,'') GLOB '????-??-??') AND EXISTS (
                  SELECT 1 FROM track_file received JOIN provenance p ON p.file_id=received.file_id
                  WHERE received.track_id=t.id AND p.source='download'
              )) {filter}
            GROUP BY t.id
            ORDER BY t.id
            """,
            r => r.GetInt64(10) == 1 && !r.IsDBNull(3) && r.GetString(3) == r.GetString(4)
                ? new Member(
                    r.GetInt64(0), r.GetInt64OrNull(1), r.GetString(2), r.GetString(3), r.GetString(5), r.GetInt32OrNull(6), r.GetInt32OrNull(7),
                    r.GetInt32OrNull(8), r.GetString(9), r.GetInt64OrNull(11), r.GetStringOrNull(12), r.GetStringOrNull(13), r.GetStringOrNull(14),
                    r.GetStringOrNull(15), r.GetStringOrNull(16), r.GetInt64(17) == 1)
                : null,
            parameters)
            .OfType<Member>()
            .ToList();
    }

    private static bool IsInPlace(Member member, AlbumArtistChoice? choice)
    {
        if (member.ReleaseId is null || member.ReleaseTitleNorm != member.AlbumNorm || member.ReleaseMbid is not { Length: 0 })
        {
            return false;
        }

        return choice is { IsVarious: true }
            ? member.ReleaseArtistKind == "various" && YearOf(member.ReleaseDate) == member.Year
            : member.ReleaseArtistKind == "normal" && member.ReleaseArtistNorm == NameNormalizer.Normalize(choice?.Name ?? member.Artist);
    }

    /// <summary>
    /// The release of an album the rule puts tracks in: the shown release of that key the library has (as the indexer finds it), or a
    /// new one titled after the spelling of the album its tracks share. A hidden release is never a target: the tracks that move are
    /// visible and stay visible.
    /// </summary>
    private static long FindOrCreateTarget(
        SqliteConnection c, TargetKey key, IReadOnlyList<Member> members, IReadOnlyDictionary<long, AlbumArtistChoice> choices, long now)
    {
        var artistId = LibraryIndexer.FindOrCreateArtist(
            c, key.IsVarious ? new ArtistRef(TrackDescriptor.VariousArtistsName, ArtistKind.Various) : new ArtistRef(key.ArtistName, ArtistKind.Normal));
        var existing = c.Query(
                "SELECT id, date FROM release WHERE album_artist_id = @a AND title_norm = @t AND coalesce(mbid, '') = '' AND hidden_at IS NULL ORDER BY id",
                r => (Id: r.GetInt64(0), Date: r.GetStringOrNull(1)),
                ("@a", artistId), ("@t", key.AlbumNorm))
            .Where(r => !key.IsVarious || YearOf(r.Date) == key.Year)
            .Select(r => (long?)r.Id)
            .FirstOrDefault();
        if (existing is { } found)
        {
            return found;
        }

        var going = members.Where(m => TargetKey.For(m, choices.GetValueOrDefault(m.TrackId)) == key).ToList();
        var title = going.Select(m => m.Album).Order(StringComparer.Ordinal).First();
        var group = key.IsVarious ? null : LocalReleaseGroup(c, artistId, key.AlbumNorm);
        var release = c.Insert(
            """
            INSERT INTO release (mbid, release_group_id, title, title_norm, album_artist_id, date, disc_count, created_at)
            VALUES (NULL, @g, @t, @tn, @a, @date, @dc, @now)
            """,
            ("@g", group), ("@t", title), ("@tn", key.AlbumNorm), ("@a", artistId), ("@date", YearText(key.Year)),
            ("@dc", Math.Max(1, going.Max(m => m.Disc ?? 1))), ("@now", now));
        if (ArtistMerge.Available(c))
            c.Execute("UPDATE release SET album_credit_norm=@n WHERE id=@id", ("@n", key.ArtistNorm), ("@id", release));
        return release;
    }

    /// <summary>
    /// The release group a new release of an artist's album joins, as the indexer finds it: the group of another release of the album,
    /// or the local group the ♥ of the album made.
    /// </summary>
    private static long? LocalReleaseGroup(SqliteConnection c, long artistId, string titleNorm)
    {
        return c.Scalar<long?>(
                "SELECT release_group_id FROM release WHERE album_artist_id = @a AND title_norm = @t AND release_group_id IS NOT NULL ORDER BY id LIMIT 1",
                ("@a", artistId), ("@t", titleNorm))
            ?? (c.Scalar<long>("SELECT count(*) FROM pragma_table_info('release_group') WHERE name = 'local_key'") > 0
                ? c.Scalar<long?>("SELECT id FROM release_group WHERE local_key = @lk", ("@lk", LibraryIndexer.LocalReleaseGroupKey(artistId, titleNorm)))
                : null);
    }

    /// <summary>
    /// Leaves the release group of an album that merged entirely into another one to that album, so that its ♥ is still found from
    /// the album: the target takes the group when it has none; otherwise the reactions move to the target's group, unless another
    /// album still shares the source group.
    /// </summary>
    internal static void PassReleaseGroup(SqliteConnection c, long sourceId, long targetId)
    {
        var from = c.Scalar<long?>("SELECT release_group_id FROM release WHERE id = @r", ("@r", sourceId));
        if (from is not { } fromGroup)
        {
            return;
        }

        var to = c.Scalar<long?>("SELECT release_group_id FROM release WHERE id = @r", ("@r", targetId));
        if (to is null)
        {
            c.Execute("UPDATE release SET release_group_id = @g WHERE id = @r", ("@g", fromGroup), ("@r", targetId));
            return;
        }

        var shared = c.Scalar<long>(
            "SELECT count(*) FROM release WHERE release_group_id = @g AND id <> @r", ("@g", fromGroup), ("@r", sourceId)) > 0;
        if (to != fromGroup && !shared)
        {
            LibraryIndexer.MoveReactions(c, fromGroup, to.Value);
        }
    }

    /// <summary>
    /// Points the «Продолжить» positions of the albums the moves touch at the albums their tracks are in now, all at once: each album
    /// ends with the newest position whose track is in it.
    /// </summary>
    internal static void FollowResumePoints(SqliteConnection c, IReadOnlyList<(long Track, long? From, long Target)> moves)
    {
        if (c.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'resume_point'") == 0)
        {
            return;
        }

        var moved = moves.ToDictionary(m => m.Track, m => m.Target);
        var releases = moves.Select(m => m.Target).Concat(moves.Where(m => m.From is not null).Select(m => m.From!.Value))
            .Distinct().ToList();
        var (trackList, trackParameters) = Sql.InList(moved.Keys.ToList(), "t");
        var (releaseList, releaseParameters) = Sql.InList(releases, "r");
        var points = c.Query(
            $"""
            SELECT object_id, track_id, source_index, position_ms, finished, source_track_ids, updated_at_utc FROM resume_point
            WHERE object_type = 'album' AND (track_id IN {trackList} OR object_id IN {releaseList})
            """,
            r => new ResumeRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetStringOrNull(5), r.GetInt64(6)),
            [.. trackParameters, .. releaseParameters]);
        var changed = points.Where(p => moved.ContainsKey(p.Track) && moved[p.Track] != p.Album).ToList();
        if (changed.Count == 0)
        {
            return;
        }

        // A position stays with the album of its track; where two meet, the newer one wins (the one that did not move on a tie).
        var winners = points
            .Select(p => (Point: p, Destination: moved.GetValueOrDefault(p.Track, p.Album), Moved: moved.ContainsKey(p.Track) && moved[p.Track] != p.Album))
            .GroupBy(p => p.Destination)
            .Select(g => g.OrderByDescending(p => p.Point.Updated).ThenBy(p => p.Moved).First())
            .ToList();
        foreach (var point in points)
        {
            c.Execute("DELETE FROM resume_point WHERE object_type = 'album' AND object_id = @r", ("@r", point.Album));
        }

        foreach (var (point, destination, wasMoved) in winners)
        {
            var index = wasMoved
                ? c.Scalar<long>(
                    """
                    SELECT count(*) FROM track o, track t
                    WHERE t.id = @t AND o.release_id = @r AND o.state <> 'deleted' AND o.id <> t.id
                        AND (coalesce(o.disc_no, 1), o.track_no IS NULL, coalesce(o.track_no, 0), o.id)
                            < (coalesce(t.disc_no, 1), t.track_no IS NULL, coalesce(t.track_no, 0), t.id)
                    """,
                    ("@t", point.Track), ("@r", destination))
                : point.SourceIndex;
            c.Execute(
                """
                INSERT INTO resume_point (object_type, object_id, track_id, source_index, position_ms, finished, source_track_ids, updated_at_utc)
                VALUES ('album', @r, @t, @i, @p, @f, @ids, @u)
                """,
                ("@r", destination), ("@t", point.Track), ("@i", index), ("@p", point.Position), ("@f", point.Finished),
                ("@ids", wasMoved ? null : point.SourceTrackIds), ("@u", point.Updated));
        }
    }

    private static string? YearText(int? year)
    {
        return year?.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A saved «Продолжить» position of an album.
    /// </summary>
    private sealed record ResumeRow(long Album, long Track, long SourceIndex, long Position, long Finished, string? SourceTrackIds, long Updated);

    /// <summary>
    /// The album a track of the rule belongs in.
    /// </summary>
    private sealed record TargetKey(bool IsVarious, string ArtistName, string ArtistNorm, string AlbumNorm, int? Year)
    {
        public static TargetKey For(Member member, AlbumArtistChoice? choice)
        {
            if (choice is { IsVarious: true })
            {
                return new TargetKey(true, TrackDescriptor.VariousArtistsName, "", member.AlbumNorm, member.Year);
            }

            var name = (choice?.Name ?? member.Artist).Trim();
            return new TargetKey(false, name, NameNormalizer.Normalize(name), member.AlbumNorm, null);
        }

        // The spelling of the artist does not make another album.
        public bool Equals(TargetKey? other)
        {
            return other is not null && IsVarious == other.IsVarious && ArtistNorm == other.ArtistNorm && AlbumNorm == other.AlbumNorm && Year == other.Year;
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(IsVarious, ArtistNorm, AlbumNorm, Year);
        }
    }

    /// <summary>
    /// A track of the rule: its facts, whether one of its files is in the library, and the album it is in now.
    /// </summary>
    private sealed record Member(
        long TrackId,
        long? ReleaseId,
        string TitleNorm,
        string AlbumNorm,
        string Album,
        int? Year,
        int? Disc,
        int? Track,
        string Artist,
        long? ReleaseHiddenAt,
        string? ReleaseArtistKind,
        string? ReleaseArtistNorm,
        string? ReleaseTitleNorm,
        string? ReleaseMbid,
        string? ReleaseDate,
        bool Available)
    {
        public CompilationMember ToRuleMember()
        {
            return new CompilationMember(TrackId, AlbumNorm, Year, Artist, Disc, Track);
        }
    }
}
