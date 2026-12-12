using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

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
            DELETE FROM resume_point WHERE object_type='album' AND object_id IN (@s,@t) AND updated_at_utc <
                (SELECT max(updated_at_utc) FROM resume_point WHERE object_type='album' AND object_id IN (@s,@t));
            UPDATE OR IGNORE resume_point SET object_id=@t WHERE object_type='album' AND object_id=@s;
            DELETE FROM resume_point WHERE object_type='album' AND object_id=@s;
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
