using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// Reconciles albums across two artist IDs while both sets of releases are still identifiable.
/// </summary>
internal static class ArtistAlbums
{
    internal static void Combine(SqliteConnection c, long from, long to)
    {
        // Only pair releases across the two artists. Never collapse separate editions of the same artist.
        var pairs = c.Query("""
            WITH candidates AS (
                SELECT s.id AS source,d.id AS target,
                    coalesce(s.source_edition,s.download_source_key) AS sk,
                    coalesce(d.source_edition,d.download_source_key) AS dk
                FROM release s JOIN release d ON d.title_norm=s.title_norm
                LEFT JOIN release_group sg ON sg.id=s.release_group_id
                LEFT JOIN release_group dg ON dg.id=d.release_group_id
                WHERE s.album_artist_id=@from AND d.album_artist_id=@to
                    AND (s.hidden_at IS NULL)=(d.hidden_at IS NULL)
                    AND coalesce(s.mbid,'')=coalesce(d.mbid,'')
                    AND (sg.mbid IS NULL OR dg.mbid IS NULL OR sg.mbid=dg.mbid)
            ), compatible AS (
                SELECT *,count(*) OVER (PARTITION BY source) AS destinations,
                    count(*) OVER (PARTITION BY target) AS sources
                FROM candidates WHERE sk IS dk OR sk IS NULL AND dk NOT GLOB 'track:*'
                    OR dk IS NULL AND sk NOT GLOB 'track:*'
            )
            SELECT source,target FROM compatible
            WHERE sk IS dk OR (destinations=1 AND sources=1)
            ORDER BY source,target
            """, r => (Source: r.GetInt64(0), Target: r.GetInt64(1)), ("@from", from), ("@to", to));
        foreach (var pair in pairs.DistinctBy(p => p.Source))
            CombineRelease(c, pair.Source, pair.Target);
    }

    /// <summary>
    /// Gathers the albums that fell apart: every song of an album that was downloaded alone, with the name of the album in its file, became an
    /// album of its own under the same name.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <returns>
    /// The albums that have their songs together now.
    /// </returns>
    internal static IReadOnlyList<long> GatherSongs(SqliteConnection c)
    {
        // A song that is an album by itself has its own name, and keeps it as the name of the album when the owner renames the song: the album
        // of a part is the one its file names, and its download had another name. The albums of MusicBrainz and of a source page are told
        // apart by their IDs.
        var parts = c.Query("""
            SELECT r.id, r.album_artist_id, r.title_norm, coalesce(r.download_source_key GLOB 'track:*', 0),
                NOT EXISTS (SELECT 1 FROM track t WHERE t.release_id=r.id AND t.state<>'deleted' AND (t.title_norm=r.title_norm OR NOT EXISTS (
                    SELECT 1 FROM track_file tf JOIN file f ON f.id=tf.file_id WHERE tf.track_id=t.id AND f.fact_album_norm=r.title_norm))),
                g.mbid
            FROM release r LEFT JOIN release_group g ON g.id=r.release_group_id
            WHERE r.mbid IS NULL AND r.hidden_at IS NULL AND r.album_artist_id IS NOT NULL AND r.title_norm<>''
                AND EXISTS (SELECT 1 FROM track t WHERE t.release_id=r.id AND t.state='active')
                AND EXISTS (SELECT 1 FROM release o WHERE o.album_artist_id=r.album_artist_id AND o.title_norm=r.title_norm
                    AND o.download_source_key GLOB 'track:*' AND o.mbid IS NULL AND o.hidden_at IS NULL)
            ORDER BY r.id
            """, r => (Id: r.GetInt64(0), Artist: r.GetInt64(1), Title: r.GetString(2), IsSong: r.GetBoolean(3), IsPart: r.GetBoolean(4), Group: r.GetStringOrNull(5)));
        var downloads = c.Query("""
            SELECT t.release_id, j.title FROM download_job j JOIN track t ON t.id=j.track_id JOIN release r ON r.id=t.release_id
            WHERE r.download_source_key GLOB 'track:*' AND j.state='imported'
            """, r => (Release: r.GetInt64(0), Title: NameNormalizer.Normalize(r.GetString(1)))).ToLookup(j => j.Release, j => j.Title);
        var gathered = new List<long>();
        foreach (var album in parts.GroupBy(p => (p.Artist, p.Title)))
        {
            var songs = album.Where(p => p.IsSong && p.IsPart && !downloads[p.Id].Contains(p.Title)).Select(p => p.Id).ToList();
            var whole = album.Where(p => !p.IsSong).Select(p => p.Id).ToList();
            // Two albums of that name: nobody can tell to which one the song belongs.
            if (songs.Count == 0 || whole.Count > 1 || album.Select(p => p.Group).OfType<string>().Distinct().Count() > 1)
                continue;
            // One song without its download may be a renamed one: two of them under one name are not. One with it is the first of its album:
            // without the key the next songs find it.
            if (songs.Count == 1 && !downloads[songs[0]].Any())
                continue;
            var target = whole.Count == 1 ? whole[0] : songs[0];
            foreach (var song in songs.Where(id => id != target))
                CombineRelease(c, song, target);
            c.Execute("UPDATE release SET download_source_key=NULL WHERE id=@id AND download_source_key GLOB 'track:*'", ("@id", target));
            LibraryIndexer.RecomputeReleaseArtwork(c, target);
            gathered.Add(target);
        }

        return gathered;
    }

    private static void CombineRelease(SqliteConnection c, long source, long target)
    {
        var groups = c.Query("""
            SELECT g.id,g.local_key FROM release r JOIN release_group g ON g.id=r.release_group_id
            WHERE r.id IN (@s,@t) ORDER BY g.mbid IS NULL,r.id=@s
            """, r => (Id: r.GetInt64(0), Local: !r.IsDBNull(1)), ("@s", source), ("@t", target));
        if (groups.Count == 2 && groups[1].Local && groups[0].Id != groups[1].Id)
            CombineGroup(c, groups[1].Id, groups[0].Id);

        ArtistMerge.MoveReferences(c, "album", source, target);
        // The source edition is unique. Release it before passing it on.
        var edition = c.Scalar<string>("SELECT source_edition FROM release WHERE id=@s", ("@s", source));
        c.Execute("""
            UPDATE release SET source_edition=NULL WHERE id=@s;
            UPDATE release AS d SET release_group_id=coalesce(d.release_group_id,s.release_group_id),
                date=coalesce(d.date,s.date),label=coalesce(d.label,s.label),disc_count=max(d.disc_count,s.disc_count),
                artwork_id=coalesce(d.artwork_id,s.artwork_id),edition_artwork_id=coalesce(d.edition_artwork_id,s.edition_artwork_id),
                source_edition=coalesce(d.source_edition,@edition),download_source_key=coalesce(d.download_source_key,s.download_source_key)
                FROM release s WHERE d.id=@t AND s.id=@s;
            UPDATE track SET release_id=@t WHERE release_id=@s;
            UPDATE OR IGNORE release_download_origin SET release_id=@t WHERE release_id=@s;
            UPDATE OR IGNORE cover_origin SET release_id=@t WHERE release_id=@s
                AND artwork_id IS (SELECT artwork_id FROM release WHERE id=@t);
            DELETE FROM resume_point AS p WHERE object_type IN ('album','album_radio') AND object_id IN (@s,@t) AND updated_at_utc <
                (SELECT max(updated_at_utc) FROM resume_point WHERE object_type=p.object_type AND object_id IN (@s,@t));
            UPDATE OR IGNORE resume_point SET object_id=@t WHERE object_type IN ('album','album_radio') AND object_id=@s;
            DELETE FROM resume_point WHERE object_type IN ('album','album_radio') AND object_id=@s;
            UPDATE playback_state SET source_id=CAST(@t AS TEXT) WHERE source_type='album' AND source_id=CAST(@s AS TEXT);
            UPDATE playback_state SET source_id='album:' || @t WHERE source_type='radio' AND source_id='album:' || @s;
            UPDATE resume_point SET source_track_ids=NULL,source_index=(
                SELECT count(*) FROM track t JOIN track current ON current.id=resume_point.track_id
                WHERE t.release_id=@t AND t.state<>'deleted' AND
                  (coalesce(t.disc_no,1),t.track_no IS NULL,coalesce(t.track_no,0),t.id) <
                  (coalesce(current.disc_no,1),current.track_no IS NULL,coalesce(current.track_no,0),current.id)
            ) WHERE object_type='album' AND object_id=@t;
            DELETE FROM release WHERE id=@s;
            """, ("@s", source), ("@t", target), ("@edition", edition));
    }

    internal static void RekeyGroups(SqliteConnection c, long from, long to)
    {
        var groups = c.Query("""
            SELECT id,@to || substr(local_key,instr(local_key,':')) FROM release_group
            WHERE artist_id=@to AND local_key LIKE @from || ':%'
            """, r => (Id: r.GetInt64(0), Key: r.GetString(1)), ("@from", from), ("@to", to));
        foreach (var group in groups)
        {
            if (c.Scalar<long?>("SELECT id FROM release_group WHERE local_key=@key", ("@key", group.Key)) is { } existing)
                CombineGroup(c, group.Id, existing);
            else
                c.Execute("UPDATE release_group SET local_key=@key WHERE id=@id", ("@key", group.Key), ("@id", group.Id));
        }
    }

    private static void CombineGroup(SqliteConnection c, long source, long target)
    {
        LibraryIndexer.MoveReactions(c, source, target);
        c.Execute("""
            UPDATE release SET release_group_id=@t WHERE release_group_id=@s;
            UPDATE taste_signal SET target_id=@t WHERE target_type='release_group' AND target_id=@s;
            DELETE FROM release_group WHERE id=@s;
            """, ("@s", source), ("@t", target));
    }

    internal static void Separate(SqliteConnection c, long from, long to, string norm)
    {
        // A tentative merge may have combined two local albums. Keep the original group's reactions
        // with the existing artist, and reconstruct the other album from the individual credits.
        var mixed = c.Query("""
            SELECT r.id FROM release r WHERE r.album_artist_id=@from AND r.mbid IS NULL
                AND r.source_edition IS NULL AND r.download_source_key IS NULL
                AND EXISTS (SELECT 1 FROM track WHERE release_id=r.id AND album_credit_norm=@n)
                AND EXISTS (SELECT 1 FROM track WHERE release_id=r.id AND album_credit_norm<>@n)
            """, r => r.GetInt64(0), ("@from", from), ("@n", norm));
        foreach (var id in mixed)
        {
            var release = c.Insert("""
                INSERT INTO release(title,title_norm,album_artist_id,album_credit_norm,date,disc_count,artwork_id,hidden_at,created_at)
                SELECT title,title_norm,@to,@n,date,disc_count,artwork_id,hidden_at,created_at FROM release WHERE id=@id
                """, ("@to", to), ("@n", norm), ("@id", id));
            c.Execute("""
                UPDATE track SET release_id=@new WHERE release_id=@id AND album_credit_norm=@n;
                UPDATE release SET album_credit_norm=(SELECT name_norm FROM artist WHERE id=@from) WHERE id=@id;
                """, ("@new", release), ("@id", id), ("@n", norm), ("@from", from));
        }
    }
}
