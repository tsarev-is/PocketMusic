using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.SmartPlaylists;

namespace PocketMusic.Core.Library.Ui;

/// <summary>
/// Builds a parameterized SQLite projection and display order for a list specification.
/// </summary>
/// <remarks>
/// Only catalogue-defined identifiers and expressions are interpolated. User input is bound as parameters.
/// </remarks>
internal sealed class ListQuery
{
    private readonly List<(string, object?)> parameters = [];
    private readonly List<string> conditions = [];
    private string order = "";
    private string body = "";
    internal (string, object?)[] Parameters => parameters.ToArray();
    internal string From => $" FROM ({body}) rows";
    // Counts and playback can use the selection directly when the page adds no further filter or sort.
    internal SmartSelection? DirectSelection { get; }
    internal string Order => " ORDER BY " + order;

    internal ListQuery(ListSpec spec, SmartSelection? smart = null, Recommendations.Editions.MixNumbers? mixes = null)
    {
        if (smart != null && spec.State.Sort == ListSort.Position && spec.State.Active.Count == 0 &&
            string.IsNullOrWhiteSpace(spec.Query) && spec.Limit == null && spec.Album == null && spec.Artist == null &&
            spec.Genre == null && spec.Folder == null && !spec.Favorites)
            DirectSelection = smart;
        switch (spec.Section)
        {
            case Section.Tracks: Tracks(spec, smart); break;
            case Section.Albums: Albums(spec); break;
            case Section.Artists: Artists(spec); break;
            case Section.Playlists: Playlists(spec); break;
            case Section.Folders: Folders(spec); break;
            case Section.History: History(spec, mixes); break;
        }
        if (spec.Limit is int limit)
            body = "SELECT * FROM (" + body + ")" + Order + " LIMIT " + Param(limit);
    }

    private string Where => conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
    private string Param(object? value)
    {
        var key = "@p" + parameters.Count;
        parameters.Add((key, value));
        return key;
    }

    // The filter of a list asks the same index as the Search tab (see LibrarySearch).
    private bool Search(ListSpec spec, string idExpression)
    {
        var plan = PocketMusic.Core.Search.QueryPlanner.Plan(spec.Query);
        if (plan.IsEmpty) return false;
        conditions.Add(LibrarySearch.Condition(spec.Section, plan, value => Param(value), idExpression));
        return true;
    }

    private string Formats(FilterSet filters) => string.Join(",", filters.Formats!.Select(f => Param(f.ToLowerInvariant())));
    private void Sort(ListSpec spec, string? custom = null)
    {
        var field = spec.State.Sort switch
        {
            ListSort.Artist => "artist_key",
            ListSort.Album => "album_key",
            ListSort.Year => "date",
            ListSort.LastPlayed => "last_played",
            ListSort.PlayCount => "plays",
            ListSort.Duration => "duration",
            ListSort.Quality => "quality",
            ListSort.Modified or ListSort.Added or ListSort.Liked => "stamp",
            _ => "sort_key",
        };
        var dir = spec.State.Descending ? " DESC" : "";
        order = custom ?? $"{field}{dir} NULLS LAST, " + (field == "sort_key" ? "" : "sort_key, ") + "id";
    }

    // Projection shared by the paged readers. Unused metadata is pruned by SQLite for counts, IDs and buckets.
    private const string FileJoin = """
        LEFT JOIN file f ON f.id=(SELECT tf.file_id FROM track_file tf JOIN file ff ON ff.id=tf.file_id
            WHERE tf.track_id=t.id ORDER BY (ff.publish_state='published') DESC, tf.is_primary DESC, tf.file_id LIMIT 1)
        """;
    private const string TrackArtists = """
        (SELECT group_concat(name, ', ') FROM (SELECT a.name FROM recording_credit ra JOIN artist a ON a.id=ra.artist_id
          WHERE ra.recording_id=t.recording_id ORDER BY ra.position))
        """;
    // The tracks (ra) of an artist, or of a joint credit that has a page of its own.
    private static string Credited(string artist) => $"(ra.artist_id={artist} OR ra.credit_id={artist})";
    private const string TrackLike = "fb.kind='like' AND fb.target_type='recording' AND fb.target_id=t.recording_id";
    private const string AlbumLike = "fb.kind='like' AND fb.target_type='release_group' AND fb.target_id=r.release_group_id";
    private void Tracks(ListSpec s, SmartSelection? smart)
    {
        var status = "CASE WHEN f.publish_state='published' THEN 'visible' ELSE 'missing' END";
        var joins = "";
        if (smart != null)
        {
            joins += $" JOIN {smart.Entries} pi ON pi.track_id=t.id";
            parameters.AddRange(smart.Parameters);
        }
        else if (s.Playlist is long playlist)
        {
            joins += " JOIN playlist_item pi ON pi.track_id=t.id AND pi.playlist_id=" + Param(playlist);
            joins += " JOIN v_track_status st ON st.track_id=t.id";
            conditions.Add(s.State.Active.ShowHidden ? "st.status<>'deleted'" : "st.status NOT IN ('deleted','hidden')");
            status = "st.status";

            // «Итоги» never show a hidden track, also not with «Показать скрытые» and after it went to the trash.
            conditions.Add("(t.hidden_at IS NULL AND r.hidden_at IS NULL OR NOT EXISTS (SELECT 1 FROM playlist rp WHERE rp.id=pi.playlist_id AND rp.kind='generated' AND rp.source LIKE '"
                + Recommendations.Recaps.RecapNames.SourcePrefix + "%'))");
        }
        else if (s.Hidden)
        {
            status = "'hidden'";
            conditions.Add("t.state='active' AND (t.hidden_at IS NOT NULL OR r.hidden_at IS NOT NULL)");
        }
        else if (s.Track == null) conditions.Add("t.state='active' AND t.hidden_at IS NULL AND r.hidden_at IS NULL");
        else
        {
            joins += " JOIN v_track_status st ON st.track_id=t.id";
            status = "st.status";
            conditions.Add("t.id=" + Param(s.Track));
        }
        var (disc, number) = ("t.disc_no", "t.track_no");
        if (s.Album != null)
        {
            // Files without a track number (a lone upload, untagged files) go on after the numbered ones of their disc, from 1 when there are none.
            var album = Param(s.Album);
            conditions.Add("t.release_id=" + album);
            joins += $"""
                 JOIN (SELECT id, CASE WHEN track_no>0 THEN track_no
                        ELSE max(0,coalesce(max(track_no) OVER (PARTITION BY coalesce(disc_no,1)),0))
                            + row_number() OVER (PARTITION BY coalesce(disc_no,1), coalesce(track_no,0)>0 ORDER BY id) END number
                    FROM track WHERE release_id={album} AND state='active'{(s.Hidden ? "" : " AND hidden_at IS NULL")}) place ON place.id=t.id
                """;
            (disc, number) = ("coalesce(t.disc_no,1)", "place.number");
        }
        // The same key as the genre tiles (pm_norm: Unicode-aware, SQLite lower() changes only ASCII).
        if (s.Genre != null) conditions.Add("EXISTS(SELECT 1 FROM track_genre g WHERE g.track_id=t.id AND pm_norm(g.genre)=" + Param(PocketMusic.Core.Search.Text.TextNormalizer.Normalize(s.Genre)) + ")");
        if (s.Artist != null) conditions.Add("t.recording_id IN (SELECT recording_id FROM recording_artist ra WHERE " + Credited(Param(s.Artist)) + ")");
        if (s.Folder != null)
        {
            var prefix = Param(s.Folder.TrimEnd('/') + "/");
            conditions.Add($"substr(f.path,1,length({prefix}))={prefix}");
            if (!s.Recursive) conditions.Add($"instr(substr(f.path,length({prefix})+1),'/')=0");
        }
        var like = s.Favorites || s.State.Active.OnlyFavorite;
        if (like) joins += " JOIN feedback fb ON " + TrackLike;
        if (s.Favorites)
        {
            conditions.Add("f.publish_state='published'");
            conditions.Add("t.id=" + FavoritesService.PreferredTrack);
        }
        if (s.State.Active.Formats?.Length > 0) conditions.Add($"lower(f.codec) IN ({Formats(s.State.Active)})");
        if (s.State.Active.WithLyrics) conditions.Add("EXISTS(SELECT 1 FROM lyrics WHERE recording_id=t.recording_id AND outcome IN ('synced','plain'))");
        Search(s, "t.id");
        var stamp = s.Favorites ? "fb.created_at_utc" : "t.added_at";
        body = $"""
            SELECT t.id, coalesce(t.title_override,rec.title) title, coalesce({TrackArtists},aa.name,'') subtitle,
                'Tracks' kind, coalesce(rec.duration_ms,f.duration_ms,0) duration, {status} status,
                r.id release_id, r.title album, aa.name album_artist, {disc} disc, {number} number, art.sha256 cover,
                0 tracks, 0 albums, f.path path, r.date date, {stamp} stamp, NULL release_type,
                t.sort_key, t.alpha_bucket, coalesce((SELECT a.sort_name FROM recording_credit ra JOIN artist a ON a.id=ra.artist_id
                    WHERE ra.recording_id=t.recording_id ORDER BY ra.position,a.id LIMIT 1),aa.sort_name) artist_key, r.sort_key album_key,
                ls.last_played_at_utc last_played, ls.play_count plays,
                (CASE WHEN f.id IS NULL THEN NULL WHEN lower(f.codec) IN ('flac','alac','wav','pcm','ape','wavpack') THEN 10000000 ELSE 0 END + coalesce(f.bitrate,0)) quality, {(s.Playlist is not null ? "pi.pos" : "t.track_no")} pos, {(s.Playlist is not null ? "pi.entry_id" : "NULL")} entry_id, {(like ? "fb.id" : "NULL")} like_id
            FROM track t JOIN recording rec ON rec.id=t.recording_id LEFT JOIN release r ON r.id=t.release_id
            LEFT JOIN artist aa ON aa.id=r.album_artist_id
            LEFT JOIN listen_stats ls ON ls.track_id=t.id {FileJoin}
            LEFT JOIN artwork art ON art.id=coalesce(f.artwork_id,r.artwork_id,f.folder_artwork_id) {joins} {Where}
            """;
        if (smart is null && s.Playlist is long missingPlaylist)
        {
            var missingId = Param(missingPlaylist);
            var video = Param(Resources.CoreStrings.Tracks_YouTubeVideo);
            var videoSlot = Param("{0}");
            var notInCollection = Param(Resources.CoreStrings.Tracks_NotInCollection);
            body += $"""
                 UNION ALL
                 SELECT -pi.entry_id, coalesce(nullif(pi.title, ''), replace({video}, {videoSlot}, pi.video_id), {notInCollection}),
                    coalesce(pi.artist, ''), 'Tracks', 0, 'not_in_library',
                    NULL, coalesce(pi.album, ''), '', 0, 0, NULL, 0, 0, pi.video_id, NULL, coalesce(pi.added_at, 0), NULL,
                    '9' || coalesce(pi.title, ''), '#', coalesce(pi.artist, ''), NULL, NULL, 0, 0, pi.pos, pi.entry_id, NULL
                 FROM playlist_item pi WHERE pi.playlist_id={missingId} AND pi.track_id IS NULL
                """;
        }

        Sort(s, s.State.Sort switch
        {
            ListSort.Liked when s.Favorites => "stamp DESC,like_id DESC",
            ListSort.Position when s.Playlist != null => "pos,id",
            ListSort.Position => "date IS NULL, date, release_id,disc,number,id",
            ListSort.Path => "pm_tree_order(path),id",
            _ => null,
        });
    }

    private const string VisibleAlbum = "EXISTS (SELECT 1 FROM v_track_visible v WHERE v.release_id=r.id)";
    private const string Type = "CASE WHEN aa.kind='various' THEN 'compilation' WHEN lower(rg.primary_type) IN ('ep','single','compilation') THEN lower(rg.primary_type) ELSE 'album' END";
    private void Albums(ListSpec s)
    {
        conditions.Add(s.Hidden ? "EXISTS (SELECT 1 FROM track t WHERE t.release_id=r.id AND t.state='active')" : VisibleAlbum);
        if (s.State.Active.SavedInServices)
            conditions.Add("""
                EXISTS (SELECT 1 FROM transfer_item i WHERE i.kind='album' AND i.local_ref=r.id AND i.state IN ('applied','observed'))
                """);
        if (s.Album != null) conditions.Add("r.id=" + Param(s.Album));
        if (s.Artist != null)
        {
            // An album of several artists stands on the page of each of them.
            var artist = Param(s.Artist);
            conditions.Add($"(aa.id={artist} OR aa.id IN (SELECT credit_id FROM credit_part WHERE artist_id={artist}))");
        }

        if (s.ReleaseType != null) conditions.Add(Type + "=" + Param(s.ReleaseType));
        var joins = "";
        if (s.Favorites || s.State.Active.OnlyFavorite) joins = " JOIN feedback fb ON " + AlbumLike;
        if (s.Favorites) conditions.Add("r.id=" + FavoritesService.PreferredAlbum);
        if (s.State.Active.Formats?.Length > 0) conditions.Add($"""
            EXISTS(SELECT 1 FROM v_track_visible t JOIN v_track_playable_file pf ON pf.track_id=t.id
            JOIN file f ON f.id=pf.file_id WHERE t.release_id=r.id AND lower(f.codec) IN ({Formats(s.State.Active)}))
            """);
        Search(s, "r.id");
        var stamp = s.Favorites ? "fb.created_at_utc" : "(SELECT max(added_at) FROM v_track_visible WHERE release_id=r.id)";
        body = $"""
            SELECT r.id,r.title,aa.name subtitle,'Albums' kind,0 duration,{(s.Hidden ? $"CASE WHEN {VisibleAlbum} THEN 'visible' ELSE 'hidden' END" : "'visible'")} status,r.id release_id,
                r.title album,aa.name album_artist,0 disc,0 number,art.sha256 cover,
                (SELECT count(*) FROM v_track_visible WHERE release_id=r.id) tracks,0 albums,NULL path,r.date,
                {stamp} stamp,{(s.Favorites ? "fb.id" : "NULL")} like_id,{Type} release_type,r.sort_key,r.alpha_bucket, aa.sort_name artist_key,
                (SELECT max(last_played_at_utc) FROM listen_stats ls JOIN v_track_visible t ON t.id=ls.track_id WHERE t.release_id=r.id) last_played
            FROM release r JOIN artist aa ON aa.id=r.album_artist_id LEFT JOIN artwork art ON art.id=r.artwork_id
            LEFT JOIN release_group rg ON rg.id=r.release_group_id {joins} {Where}
            """;
        Sort(s, s.Favorites ? "stamp DESC,like_id DESC" : s.State.Sort == ListSort.Added
            ? (s.State.Descending ? "stamp DESC,id DESC" : "stamp,id")
            : null);
    }

    private void Artists(ListSpec s)
    {
        // A joint credit is no artist of the list. It still opens from where it was kept: a pin, the history, the results of a year.
        // An artist named only beside others on an album has that album and no track.
        var joins = "JOIN recording_artist ra ON ra.artist_id=a.id JOIN v_track_visible t ON t.recording_id=ra.recording_id";
        var having = "";
        if (s.Artist != null)
        {
            conditions.Add("a.id=" + Param(s.Artist));
            joins = $"""
                LEFT JOIN recording_artist ra ON {Credited("a.id")} LEFT JOIN track t ON t.recording_id=ra.recording_id AND t.state='active'
                    AND t.hidden_at IS NULL AND NOT EXISTS(SELECT 1 FROM release hidden WHERE hidden.id=t.release_id AND hidden.hidden_at IS NOT NULL)
                """;
            having = """
                HAVING count(t.id)>0 OR EXISTS(SELECT 1 FROM credit_part p JOIN release r ON r.album_artist_id=p.credit_id
                    JOIN v_track_visible v ON v.release_id=r.id WHERE p.artist_id=a.id)
                """;
        }

        Search(s, "a.id");
        body = $"""
            SELECT a.id,a.name title,'' subtitle,'Artists' kind,0 duration,'visible' status,NULL release_id,NULL album,
                NULL album_artist,0 disc,0 number,NULL cover,count(distinct t.id) tracks,count(distinct t.release_id) albums,
                NULL path,NULL date,max(t.added_at) stamp,NULL release_type,a.sort_name sort_key,substr(a.sort_name,2,1) alpha_bucket,
                max(ls.last_played_at_utc) last_played,a.mbid artist_mbid
            FROM artist a {joins}
            LEFT JOIN listen_stats ls ON ls.track_id=t.id {Where} GROUP BY a.id {having}
            """;
        Sort(s);
    }

    private void Playlists(ListSpec s)
    {
        var searching = Search(s, "p.id");
        // A generated list never stands among the playlists of the owner; its own page finds it by its ID.
        if (s.Playlist != null) conditions.Add("p.id=" + Param(s.Playlist));
        else if (s.EditablePlaylists) conditions.Add("p.kind IN ('manual','imported')");
        else
        {
            conditions.Add("p.kind IN ('manual','imported','smart')");
            if (!searching)
                conditions.Add("p.folder_id IS " + Param(s.PlaylistFolder));
        }
        body = $"""
            SELECT p.id,p.name title,coalesce(p.description,'') subtitle,'Playlists' kind,0 duration,
                CASE WHEN p.kind IN ('generated','smart') THEN p.kind ELSE 'visible' END status,
                NULL release_id,NULL album,NULL album_artist,0 disc,0 number,p.cover_path cover,
                (SELECT count(*) FROM playlist_item pi
                    WHERE pi.playlist_id=p.id AND (
                        pi.track_id IS NULL
                        OR EXISTS (SELECT 1 FROM v_track_status st WHERE st.track_id=pi.track_id AND st.status IN ('visible','missing')))) tracks,
                0 albums,NULL path,NULL date,p.modified_at stamp,NULL release_type,p.sort_key,p.alpha_bucket
            FROM playlist p {Where}
            """;
        Sort(s);
    }

    private void Folders(ListSpec s)
    {
        var prefix = Param((s.Folder ?? "").TrimEnd('/') + "/");
        Search(s, prefix + "||title");
        body = $"""
            SELECT min(file_id) id, title,'' subtitle,'Folders' kind,0 duration,'visible' status,NULL release_id,NULL album,
                NULL album_artist,0 disc,0 number,NULL cover,count(distinct track_id) tracks,0 albums,{prefix}||title path,
                NULL date,0 stamp,NULL release_type,pm_sort_name(title) sort_key,substr(pm_sort_name(title),2,1) alpha_bucket
            FROM (SELECT file_id,track_id,substr(tail,1,instr(tail,'/')-1) title FROM (
                  SELECT f.id file_id,t.id track_id,substr(f.path,length({prefix})+1) tail FROM v_track_visible t
                  {FileJoin}
                  WHERE substr(f.path,1,length({prefix}))={prefix}) WHERE instr(tail,'/')>0) {Where} GROUP BY title
            """;
        Sort(s);
    }

    private void History(ListSpec spec, Recommendations.Editions.MixNumbers? mixes)
    {
        // A track outside the collection that a radio played stands here under its artist, also after its download; one of a mix under the mix.
        conditions.Add("e.counted=1 AND coalesce(r.title,p.name,a.name,la.name,na.name) IS NOT NULL");
        Search(spec, $"coalesce(r.title_norm,{MixName(mixes)},a.name_norm,la.name_norm,na.key)");
        body = $"""
            SELECT coalesce(r.id,p.id,a.id,la.id,-na.num) id,coalesce(r.title,p.name,a.name,la.name,na.name) title,
                coalesce((SELECT name FROM artist WHERE id=r.album_artist_id),'') subtitle,
                CASE WHEN r.id IS NOT NULL THEN 'Albums' WHEN p.id IS NOT NULL THEN 'Playlists' ELSE 'Artists' END kind,
                0 duration,CASE WHEN p.kind='smart' THEN 'smart' WHEN e.excluded=1 THEN 'excluded' ELSE 'visible' END status,NULL release_id,NULL album,NULL album_artist,
                0 disc,0 number,art.sha256 cover,
                CASE
                    WHEN coalesce(a.id,la.id) IS NOT NULL THEN (SELECT count(DISTINCT t.id) FROM recording_artist ra JOIN v_track_visible t ON t.recording_id=ra.recording_id
                        WHERE {Credited("coalesce(a.id,la.id)")})
                    WHEN p.id IS NOT NULL THEN (SELECT count(*) FROM playlist_item pi WHERE pi.playlist_id=p.id AND (pi.track_id IS NULL
                        OR EXISTS (SELECT 1 FROM v_track_status st WHERE st.track_id=pi.track_id AND st.status IN ('visible','missing'))))
                    ELSE 0 END tracks,
                CASE WHEN coalesce(a.id,la.id) IS NOT NULL THEN (SELECT count(DISTINCT t.release_id) FROM recording_artist ra
                    JOIN v_track_visible t ON t.recording_id=ra.recording_id WHERE {Credited("coalesce(a.id,la.id)")}) ELSE 0 END albums,
                NULL path,r.date date,max(e.ended_at_utc) stamp,
                NULL release_type,'' sort_key,'' alpha_bucket,coalesce(a.mbid,la.mbid,na.mbid) artist_mbid
            FROM play_event e LEFT JOIN release r ON e.surface_type='album' AND r.id=cast(e.surface_id AS INTEGER)
              AND EXISTS(SELECT 1 FROM v_track_visible t WHERE t.release_id=r.id)
            LEFT JOIN generated_issue g ON e.surface_type IN ('playlist','continue')
              AND g.id=cast(substr(e.surface_id,7) AS INTEGER) AND e.surface_id='issue:'||g.id
            LEFT JOIN playlist p ON p.id=CASE WHEN g.id IS NOT NULL THEN g.playlist_id
                WHEN e.surface_type='playlist' THEN cast(e.surface_id AS INTEGER) END
              AND (g.id IS NULL OR (p.kind='generated' AND p.created_at=g.created_at))
            LEFT JOIN artist a ON e.surface_type='artist' AND a.id=cast(e.surface_id AS INTEGER)
              AND EXISTS(SELECT 1 FROM recording_artist ra JOIN v_track_visible t ON t.recording_id=ra.recording_id WHERE {Credited("a.id")})
            LEFT JOIN network_track n ON n.id=e.network_track_id
            LEFT JOIN network_track o ON o.owned_track_id=e.track_id AND e.surface_type IN ('my_radio','radio')
            LEFT JOIN network_artist na ON na.num=coalesce(n.artist_num,o.artist_num) AND coalesce(r.id,p.id,a.id) IS NULL
            LEFT JOIN artist la ON la.id=na.artist_id AND la.kind='normal'
              AND EXISTS(SELECT 1 FROM recording_artist ra JOIN v_track_visible t ON t.recording_id=ra.recording_id WHERE ra.artist_id=la.id)
            LEFT JOIN artwork art ON art.id=r.artwork_id
            {Where} GROUP BY r.id,p.id,coalesce(a.id,la.id,-na.num)
            """;
        // e.excluded is the one of the last listen: SQLite takes a bare column from the row of max().
        order = "stamp DESC,kind,id";
    }

    // A mix is stored with the number of its slot and shown by its place among the mixes of Home: the search looks for the name it is shown by.
    private string MixName(Recommendations.Editions.MixNumbers? mixes)
    {
        var renamed = (mixes?.Shown ?? []).Where(slot => mixes!.Of(slot) != slot).ToList();
        if (renamed.Count == 0) return "p.name_norm";
        var list = Recommendations.Editions.EditionCatalog.Mix;
        var cases = string.Join(" ", renamed.Select(slot => $"WHEN {slot} THEN {Param(Text.NameNormalizer.Normalize(list.TitleOf(mixes!.Of(slot))))}"));
        return $"""
            CASE WHEN p.kind='generated' THEN CASE (SELECT g2.slot FROM generated_issue g2 WHERE g2.playlist_id=p.id AND g2.created_at=p.created_at
                AND g2.generator={Param(list.Generator)} AND g2.slot>0) {cases} ELSE p.name_norm END ELSE p.name_norm END
            """;
    }
}
