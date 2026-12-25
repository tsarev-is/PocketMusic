using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// Resolves explicit credits immediately. Inferred matches wait until all credits in the batch are visible,
/// so that neither their order nor the first track decides an ambiguous match.
/// </summary>
internal static class ArtistMerge
{
    // Publication recovery also exercises the writer on a pre-upgrade schema.
    internal static bool Available(SqliteConnection c) =>
        c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE name='artist_name')") != 0;

    /// <summary>
    /// Whether this schema knows the spellings the owner joined to another artist.
    /// </summary>
    internal static bool Joins(SqliteConnection c) =>
        c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM pragma_table_info('artist_name') WHERE name='joined_at')") != 0;

    /// <summary>
    /// Whether the owner said whose spelling this is.
    /// </summary>
    internal static bool IsJoined(SqliteConnection c, string norm) => Joins(c)
        && c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM artist_name WHERE name_norm=@n AND joined_at IS NOT NULL)", ("@n", norm)) != 0;

    // Whether the owner took this spelling out of an artist: no identifier brings it back there.
    private static bool IsSeparated(SqliteConnection c, string norm) => Joins(c)
        && c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM artist_name WHERE name_norm=@n AND separated_at IS NOT NULL)", ("@n", norm)) != 0;

    /// <summary>
    /// Whether the owner put this artist together and chose its name: a guess of the app neither divides it nor gives it another name.
    /// </summary>
    internal static bool IsChosen(SqliteConnection c, long id) => Joins(c)
        && c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM artist_name WHERE artist_id=@id AND joined_at IS NOT NULL)", ("@id", id)) != 0;

    internal static long Resolve(SqliteConnection c, ArtistRef credit)
    {
        var norm = credit.NameNorm;
        var byId = credit.Mbid is null ? null : c.Scalar<long?>(
            "SELECT id FROM artist WHERE kind='normal' AND mbid=@m ORDER BY id LIMIT 1", ("@m", credit.Mbid));
        var exact = c.Query("""
            SELECT a.id,a.mbid,n.basis FROM artist_name n JOIN artist a ON a.id=n.artist_id WHERE n.name_norm=@n
            """, r => (Id: r.GetInt64(0), Mbid: r.GetStringOrNull(1), Basis: r.GetString(2)), ("@n", norm)).SingleOrDefault();

        if (exact.Basis != null)
        {
            if (credit.Mbid is null || IsJoined(c, norm)) return exact.Id;
            if (byId is { } former && former != exact.Id && IsSeparated(c, norm)) return exact.Id;
            if (exact.Mbid is null)
            {
                if (!IsChosen(c, exact.Id))
                {
                    // It can be the minority spelling that acquired the first MBID.
                    Promote(c, exact.Id, norm, credit.Name);
                }
                else if (exact.Basis is "translit" or "alias")
                    return Split(c, exact.Id, norm, credit.Name, credit.Mbid, byId);

                if (byId is not null && IsChosen(c, exact.Id))
                {
                    // The other one may have been given to the album of this very file: it goes when the transaction ends, with the match by identifier.
                    c.Execute("INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist-match',@id)", ("@id", exact.Id));
                }
                else if (byId is { } target)
                {
                    Merge(c, exact.Id, target, "mbid", credit.Mbid);
                    c.Execute("INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist-match',@id)", ("@id", target));
                    return target;
                }
                c.Execute("UPDATE artist SET mbid=@m WHERE id=@id", ("@m", credit.Mbid), ("@id", exact.Id));
                return exact.Id;
            }
            if (credit.Mbid == exact.Mbid)
            {
                if (exact.Basis is "translit" or "alias")
                    c.Execute("UPDATE artist_name SET basis='mbid' WHERE name_norm=@n", ("@n", norm));
                return exact.Id;
            }
            if (exact.Basis is "translit" or "alias")
                return Split(c, exact.Id, norm, credit.Name, credit.Mbid, byId);
        }

        if (byId is { } known)
        {
            c.Execute("""
                INSERT OR IGNORE INTO artist_name(name_norm,artist_id,name,basis,translit_key) VALUES(@n,@id,@name,'mbid',@key)
                """, ("@n", norm), ("@id", known), ("@name", credit.Name), ("@key", TranslitKey.Compute(norm)));
            return known;
        }

        return Create(c, credit.Name, norm, credit.Mbid);
    }

    internal static long Create(SqliteConnection c, string name, string norm, string? mbid) => c.Insert("""
        INSERT INTO artist(name,name_norm,sort_name,mbid) VALUES(@name,@n,@sort,@m)
        """, ("@name", name), ("@n", norm), ("@sort", SortName.Compute(name)), ("@m", mbid));

    internal static IReadOnlyList<long> Flush(SqliteConnection c, ILogger? logger)
    {
        if (c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM search_dirty WHERE kind IN ('artist-match','artist-changed','artist-credit'))") == 0)
            return [];
        Match(c);
        // An artist a joint credit names may be another spelling of a known one.
        var credited = new HashSet<long>();
        for (var round = 0; round < 5 && JointCredits.Flush(c, credited); round++) Match(c);
        if (c.Execute("DELETE FROM search_dirty WHERE kind='artist-split'") > 0)
            logger?.LogInformation("{Code} Conflicting artist credits separated.", "LIB-ARTIST-SPLIT");
        var tracks = c.Query("""
            SELECT t.id FROM search_dirty d JOIN recording_artist ra ON ra.artist_id=d.id
            JOIN track t ON t.recording_id=ra.recording_id WHERE d.kind='artist-changed'
            UNION SELECT t.id FROM search_dirty d JOIN release r ON r.album_artist_id=d.id
            JOIN track t ON t.release_id=r.id WHERE d.kind='artist-changed'
            """, r => r.GetInt64(0));
        c.Execute("DELETE FROM search_dirty WHERE kind='artist-changed'");
        return credited.Count == 0 ? tracks : tracks.Union(credited).ToList();
    }

    internal static void Match(SqliteConnection c)
    {
        var changed = c.Query("SELECT id FROM search_dirty WHERE kind='artist-match'", r => r.GetInt64(0));
        if (changed.Count == 0) return;

        var keys = new HashSet<string>();
        foreach (var (norm, key) in c.Query("""
            SELECT name_norm,translit_key FROM artist_name WHERE artist_id IN (SELECT id FROM search_dirty WHERE kind='artist-match')
            """, r => (r.GetString(0), r.GetString(1))))
        {
            var folded = key.Length == 0 ? TranslitKey.Compute(norm) : key;
            if (key.Length == 0)
                c.Execute("UPDATE artist_name SET translit_key=@key WHERE name_norm=@n", ("@key", folded), ("@n", norm));
            if (folded.Count(char.IsLetter) >= 3 && norm.Count(char.IsLetter) >= 3) keys.Add(folded);
        }

        foreach (var id in changed)
        {
            var mbid = c.Scalar<string>("SELECT mbid FROM artist WHERE id=@id AND kind='normal'", ("@id", id));
            if (mbid is null) continue;
            var same = c.Query("SELECT id FROM artist WHERE mbid=@m AND kind='normal' ORDER BY id", r => r.GetInt64(0), ("@m", mbid));
            if (same.Count > 1) same = [.. same.OrderByDescending(artist => IsChosen(c, artist))];
            var keep = same[0];
            foreach (var other in same.Skip(1)) Merge(c, other, keep, "mbid", mbid);
            MoveNode(c, keep, keep, mbid);
            if (c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM artist_alias WHERE mbid=@m)", ("@m", mbid)) == 0)
                continue;

            foreach (var (norm, name, confirmed) in c.Query("""
                SELECT n.name_norm,n.name,
                    EXISTS(SELECT 1 FROM artist_alias WHERE mbid=@m AND name_norm=n.name_norm)
                    AND NOT EXISTS(SELECT 1 FROM artist_alias al JOIN artist a ON a.mbid=al.mbid
                        WHERE al.name_norm=n.name_norm AND a.kind='normal' AND a.id<>@id)
                FROM artist_name n WHERE n.artist_id=@id AND basis IN ('translit','alias')
                """, r => (r.GetString(0), r.GetString(1), r.GetBoolean(2)), ("@m", mbid), ("@id", keep)))
            {
                if (confirmed) c.Execute("UPDATE artist_name SET basis='alias' WHERE name_norm=@n", ("@n", norm));
                else Split(c, keep, norm, name, null, null);
            }
        }

        var joins = Joins(c);

        // Include previously indexed spellings when a new MBID appears with aliases already on the phone.
        var candidates = c.Query($"""
            SELECT n.artist_id,n.name_norm,a.id,a.name_norm,a.mbid,n.name
            FROM artist_name n JOIN artist local ON local.id=n.artist_id
            JOIN artist_alias al ON al.name_norm=n.name_norm JOIN artist a ON a.mbid=al.mbid
            WHERE local.mbid IS NULL AND a.kind='normal' {(joins ? "AND n.separated_at IS NULL AND NOT EXISTS(SELECT 1 FROM artist_name j WHERE j.artist_id=n.artist_id AND j.joined_at IS NOT NULL)" : "")} AND n.artist_id IN
                (SELECT id FROM search_dirty WHERE kind='artist-match'
                 UNION SELECT n2.artist_id FROM artist_name n2 JOIN artist_alias al2 ON al2.name_norm=n2.name_norm
                 JOIN artist a2 ON a2.mbid=al2.mbid WHERE a2.id IN (SELECT id FROM search_dirty WHERE kind='artist-match'))
            """, r => (From: r.GetInt64(0), Norm: r.GetString(1), To: r.GetInt64(2), Target: r.GetString(3), Mbid: r.GetString(4), Name: r.GetString(5)));
        foreach (var group in candidates.GroupBy(x => x.From))
        {
            if (group.Select(x => x.To).Distinct().Count() != 1) continue;
            var match = group.FirstOrDefault(x => DifferentScripts(x.Norm, x.Target));
            if (match.Norm is null) continue;
            Promote(c, match.From, match.Norm, match.Name);
            // An alias confirms this spelling only. Keep an unconfirmed transliteration separate.
            foreach (var other in c.Query("""
                SELECT name_norm,name FROM artist_name WHERE artist_id=@id AND basis='translit'
                """, r => (Norm: r.GetString(0), Name: r.GetString(1)), ("@id", match.From)))
                Split(c, match.From, other.Norm, other.Name, null, null);
            Merge(c, match.From, match.To, "alias", match.Mbid);
        }

        foreach (var key in keys)
        {
            var names = c.Query($"""
                SELECT n.artist_id,n.name_norm,n.name,n.basis FROM artist_name n JOIN artist a ON a.id=n.artist_id
                WHERE n.translit_key=@key AND a.mbid IS NULL {(joins ? "AND n.separated_at IS NULL" : "")} ORDER BY n.artist_id,n.rowid
                """, r => (Id: r.GetInt64(0), Norm: r.GetString(1), Name: r.GetString(2), Basis: r.GetString(3)), ("@key", key));
            if (names.Count > 2)
            {
                // A third spelling makes a match of two of them a guess: each is its own artist again, as when all had come together.
                foreach (var guess in names.Where(n => n.Basis == "translit")) Split(c, guess.Id, guess.Norm, guess.Name, null, null);
                continue;
            }
            if (names.Count != 2 || !DifferentScripts(names[0].Norm, names[1].Norm)
                || names.Any(n => n.Norm.Count(char.IsLetter) < 3)) continue;
            var first = names[0];
            var second = names[1];
            long Tracks(string norm) => c.Scalar<long>("""
                SELECT count(*) FROM recording_artist ra JOIN track t ON t.recording_id=ra.recording_id
                WHERE ra.artist_id IN (@a,@b) AND ra.credit_norm=@n AND t.state='active'
                """, ("@a", first.Id), ("@b", second.Id), ("@n", norm));
            var difference = Tracks(second.Norm) - Tracks(first.Norm);
            var (chosen, other) = (IsChosen(c, first.Id), IsChosen(c, second.Id));
            // The owner named both, so the two alphabets are no reason to make them one.
            if (chosen && other && first.Id != second.Id) continue;
            if (chosen == other ? difference > 0 : other) (first, second) = (second, first);
            if (first.Id != second.Id) Merge(c, second.Id, first.Id, "translit", null);
            else if (first.Basis == "translit" && !chosen) Promote(c, first.Id, first.Norm, first.Name);
        }

        c.Execute("DELETE FROM search_dirty WHERE kind='artist-match'");
    }

    private static bool DifferentScripts(string a, string b) => TranslitKey.HasCyrillic(a) != TranslitKey.HasCyrillic(b);

    private static void Promote(SqliteConnection c, long id, string norm, string name)
    {
        c.Execute($"""
            UPDATE artist_name SET basis=CASE WHEN name_norm=@n THEN 'own' {(Joins(c) ? "WHEN joined_at IS NOT NULL THEN basis" : "")} ELSE 'translit' END WHERE artist_id=@id;
            UPDATE artist SET name=@name,name_norm=@n,sort_name=@sort WHERE id=@id AND name_norm<>@n;
            """, ("@id", id), ("@n", norm), ("@name", name), ("@sort", SortName.Compute(name)));
    }

    internal static long Split(SqliteConnection c, long from, string norm, string name, string? mbid, long? existing)
    {
        var before = JointCredits.Available(c) ? c.Scalar<long?>("SELECT never_at FROM artist_name WHERE name_norm=@n", ("@n", norm)) : null;
        c.Execute("DELETE FROM artist_name WHERE name_norm=@n", ("@n", norm));
        var to = existing ?? Create(c, name, norm, mbid);
        c.Execute("""
            INSERT OR IGNORE INTO artist_name(name_norm,artist_id,name,basis,translit_key) VALUES(@n,@to,@name,'mbid',@key);
            UPDATE artist_name SET translit_key=@key WHERE name_norm=@n;
            INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist-split',@from),('artist-match',@to),
                ('artist-changed',@from),('artist-changed',@to);
            """, ("@from", from), ("@to", to), ("@n", norm), ("@name", name), ("@key", TranslitKey.Compute(norm)));
        ArtistAlbums.Separate(c, from, to, norm);
        MoveCredits(c, from, to, norm);
        if (JointCredits.Available(c)) JointCredits.AfterSplit(c, from, to, norm);
        MoveSignals(c, from, to, before);
        return to;
    }

    // What was said about the artist while a track of the other one played is about the other one. «Никогда» without a track goes to the
    // spelling it was said about before the match, and to both when it was said about the two together.
    private static void MoveSignals(SqliteConnection c, long from, long to, long? neverBefore)
    {
        if (!JointCredits.Available(c)) return;
        const string ofOther = """
            target_type='artist' AND target_id=@from AND context_track_id IN (SELECT t.id FROM track t JOIN recording_artist ra ON ra.recording_id=t.recording_id WHERE ra.artist_id=@to)
                AND context_track_id NOT IN (SELECT t.id FROM track t JOIN recording_artist ra ON ra.recording_id=t.recording_id WHERE ra.artist_id=@from)
            """;
        c.Execute($"UPDATE taste_signal SET target_id=@to WHERE {ofOther}", ("@from", from), ("@to", to));
        if (c.Execute($"UPDATE OR IGNORE feedback SET target_id=@to WHERE {ofOther}", ("@from", from), ("@to", to)) > 0) return;
        var keeps = c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM artist_name WHERE artist_id=@from AND never_at IS NOT NULL)", ("@from", from)) != 0;
        if (neverBefore is null && (keeps || OfThis() != 0)) return;
        c.Execute("""
            INSERT OR IGNORE INTO feedback(target_type,target_id,kind,created_at_utc,surface)
                SELECT target_type,@to,kind,coalesce(@at,created_at_utc),surface FROM feedback WHERE target_type='artist' AND target_id=@from AND kind='never'
            """, ("@from", from), ("@to", to), ("@at", neverBefore));
        if (!keeps && neverBefore is not null && OfThis() == 0)
            c.Execute("DELETE FROM feedback WHERE target_type='artist' AND target_id=@from AND kind='never'", ("@from", from));

        // The track that played tells that the artist who stays was meant.
        long OfThis() => c.Scalar<long>("""
            SELECT EXISTS(SELECT 1 FROM feedback WHERE target_type='artist' AND target_id=@from AND kind='never'
                AND context_track_id IN (SELECT t.id FROM track t JOIN recording_artist ra ON ra.recording_id=t.recording_id WHERE ra.artist_id=@from)
                AND context_track_id NOT IN (SELECT t.id FROM track t JOIN recording_artist ra ON ra.recording_id=t.recording_id WHERE ra.artist_id=@to))
            """, ("@from", from), ("@to", to));
    }

    private static void MoveCredits(SqliteConnection c, long from, long to, string? norm)
    {
        var credit = JointCredits.Available(c) ? ",credit_id,credit_lead" : "";
        c.Execute($"""
            INSERT OR IGNORE INTO recording_artist(recording_id,artist_id,role,position,credit_norm{credit})
                SELECT recording_id,@to,role,position,credit_norm{credit} FROM recording_artist
                WHERE artist_id=@from AND (@n IS NULL OR credit_norm=@n);
            DELETE FROM recording_artist WHERE artist_id=@from AND (@n IS NULL OR credit_norm=@n);
            UPDATE OR IGNORE release_download_origin SET album_artist_id=@to WHERE album_artist_id=@from AND
                (@n IS NULL OR release_id IN (SELECT id FROM release WHERE album_credit_norm=@n));
            UPDATE release SET album_artist_id=@to WHERE album_artist_id=@from AND (@n IS NULL OR album_credit_norm=@n);
            UPDATE release_group SET artist_id=@to WHERE artist_id=@from AND
                (@n IS NULL OR id IN (SELECT release_group_id FROM release WHERE album_artist_id=@to AND album_credit_norm=@n));
            """, ("@from", from), ("@to", to), ("@n", norm));
        ArtistAlbums.RekeyGroups(c, from, to);
    }

    internal static void Merge(SqliteConnection c, long from, long to, string basis, string? mbid)
    {
        var joint = JointCredits.Available(c);
        if (joint)
        {
            JointCredits.BeforeMerge(c, from, to);
            // The two artists may be told apart again, and «Никогда» with them.
            c.Execute("""
                UPDATE artist_name SET never_at=(SELECT created_at_utc FROM feedback WHERE target_type='artist' AND target_id=artist_id AND kind='never')
                WHERE artist_id IN (@from,@to) AND never_at IS NULL
                """, ("@from", from), ("@to", to));
        }
        ArtistAlbums.Combine(c, from, to);
        Acquisition.Discography.DiscographyStore.MergeArtistPreferences(c, from, to);
        MoveReferences(c, "artist", from, to);
        MoveCredits(c, from, to, null);
        c.Execute("""
            UPDATE artist_name SET artist_id=@to,basis=CASE WHEN basis='own' THEN @basis ELSE basis END WHERE artist_id=@from;
            INSERT INTO feedback(target_type,target_id,kind,created_at_utc,surface,context_track_id)
                SELECT 'artist',@to,kind,created_at_utc,surface,context_track_id FROM feedback
                WHERE target_type='artist' AND target_id=@from
                ON CONFLICT(target_type,target_id,kind) DO UPDATE SET created_at_utc=min(created_at_utc,excluded.created_at_utc);
            """, ("@from", from), ("@to", to), ("@basis", basis));
        foreach (var kind in new[] { "like", "never" })
            Sync.SyncChanges.Carry(c, Sync.SyncChanges.Feedback, $"artist:{kind}:{from}", $"artist:{kind}:{to}");
        c.Execute("""
            DELETE FROM feedback WHERE target_type='artist' AND target_id=@from;
            UPDATE taste_signal SET target_id=@to WHERE target_type='artist' AND target_id=@from;
            UPDATE artist AS dst SET followed=1,follow_auto_download=src.follow_auto_download,follow_types=src.follow_types,
                follow_since_date=src.follow_since_date,follow_since_title=src.follow_since_title,followed_at=src.followed_at,
                follow_source=src.follow_source,follow_source_id=src.follow_source_id,follow_last_check_at=src.follow_last_check_at,
                follow_last_check_ok=src.follow_last_check_ok,follow_last_ok_at=src.follow_last_ok_at
                FROM artist src WHERE dst.id=@to AND src.id=@from AND src.followed=1 AND
                (dst.followed=0 OR src.followed_at<dst.followed_at);
            UPDATE OR IGNORE follow_release SET artist_id=@to WHERE artist_id=@from;
            UPDATE OR IGNORE transfer_follow_channel SET artist_id=@to WHERE artist_id=@from;
            UPDATE transfer_item SET related_artist_id=@to WHERE related_artist_id=@from;
            INSERT OR IGNORE INTO search_dirty(kind,id) VALUES('artist',@to),('artist-changed',@to);
            DELETE FROM artist WHERE id=@from;
            """, ("@from", from), ("@to", to), ("@basis", basis));
        MoveNode(c, from, to, mbid);
        if (joint)
        {
            c.Execute("UPDATE network_artist SET artist_id=@to WHERE artist_id=@from", ("@from", from), ("@to", to));
            JointCredits.AfterMerge(c, to);
        }
    }

    internal static void MoveReferences(SqliteConnection c, string surface, long from, long to)
    {
        c.Execute("""
            DELETE FROM pin WHERE target_type=@type AND target_id IN (@from,@to) AND position >
                (SELECT min(position) FROM pin WHERE target_type=@type AND target_id IN (@from,@to));
            UPDATE pin SET target_id=@to WHERE target_type=@type AND target_id=@from;
            UPDATE transfer_item SET local_ref=@to WHERE kind=@surface AND local_ref=@from;
            UPDATE play_event SET surface_id=CAST(@to AS TEXT) WHERE surface_type=@surface AND surface_id=CAST(@from AS TEXT);
            UPDATE queue_entry SET origin_surface_id=CAST(@to AS TEXT)
                WHERE origin_surface_type=@surface AND origin_surface_id=CAST(@from AS TEXT);
            DELETE FROM search_recent_object WHERE object_type=@surface AND object_id IN (CAST(@from AS TEXT),CAST(@to AS TEXT))
                AND rowid < (SELECT max(rowid) FROM search_recent_object WHERE object_type=@surface
                    AND object_id IN (CAST(@from AS TEXT),CAST(@to AS TEXT)));
            UPDATE search_recent_object SET object_id=CAST(@to AS TEXT)
                WHERE object_type=@surface AND object_id=CAST(@from AS TEXT);
            """, ("@surface", surface), ("@type", surface == "album" ? "release" : surface), ("@from", from), ("@to", to));
        Recommendations.Recaps.RecapStore.MoveReferences(c, surface, from, to);
    }

    private static void MoveNode(SqliteConnection c, long from, long to, string? mbid)
    {
        c.Execute("""
            UPDATE OR IGNORE artist_edge SET a=@to WHERE a=@from AND b<>@to;
            UPDATE OR IGNORE artist_edge SET b=@to WHERE b=@from AND a<>@to;
            DELETE FROM artist_edge WHERE a=@from OR b=@from;
            UPDATE OR IGNORE graph_artist SET key=@to,mbid=@m WHERE key=@from;
            DELETE FROM graph_artist WHERE key=@from;
            """, ("@from", ArtistGraph.Node(from, null)), ("@to", ArtistGraph.Node(to, mbid)), ("@m", mbid));
    }
}
