using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Enrichment;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Persists artist and edition choices and reads available collection tracks for presence checks.
/// </summary>
public sealed class DiscographyStore(LibraryDbWriter writer, LibraryEvents changes, FileRewriter rewriter)
{
    public LibraryEvents Changes => changes;

    // This value belongs to the catalog preference, not the library's MBID columns.
    private const string YouTubeChoice = "youtube";

    // The orders of the releases the owner can choose in place of the default one, the newest first.
    private const int ByName = 1;
    private const int OldestFirst = 2;

    /// <summary>
    /// The release group whose preferred edition was changed by the listener.
    /// </summary>
    public event Action<string>? EditionChanged;

    public async Task<DiscographyOptions> OptionsAsync(DiscographyArtist artist)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            var name = Text.NameNormalizer.Normalize(artist.Name);
            var shared = name.Length == 0 ? null : ReadOptions(c, "choice:" + name);
            var own = ReadOptions(c, artist.Key);
            var filters = shared ?? own ?? new();
            var choice = own is { ArtistMbid: not null } or { UseYouTube: true } ? own : RelatedChoice(c, artist, name, shared);
            return filters with { ArtistMbid = choice?.ArtistMbid, UseYouTube = choice?.UseYouTube == true };
        }).ConfigureAwait(false);
    }

    private static DiscographyOptions? RelatedChoice(SqliteConnection c, DiscographyArtist artist, string name, DiscographyOptions? shared)
    {
        var locals = c.Query("""
            SELECT id,mbid,follow_source,follow_source_id FROM artist
            WHERE id IN (SELECT artist_id FROM artist_spelling WHERE name_norm=@name) LIMIT 2
            """, r => (Id: r.GetInt64(0), Mbid: r.GetStringOrNull(1), Source: r.GetStringOrNull(2), Page: r.GetStringOrNull(3)),
            ("@name", name));
        var pages = c.Query("""
            SELECT artist_key FROM discography_preference WHERE network_name=@name AND artist_mbid IS NOT NULL LIMIT 2
            """, r => r.GetString(0), ("@name", name));
        if (artist.LocalId is null && artist.NetworkId is { Length: > 0 })
        {
            // A name alone cannot tell which page an old choice belonged to.
            if (locals.Count != 1)
                return null;
            var local = locals[0];
            var saved = ReadOptions(c, new DiscographyArtist(artist.Name, local.Id).Key);
            if (local.Page is not null)
                return local.Page == artist.NetworkId && local.Source == artist.Source ? saved ?? new(local.Mbid) : null;
            return pages.Count == 0 ? saved : null;
        }

        if (locals.Count == 1 && locals[0] is { Source: { } source, Page: { } page } linked
            && (artist.LocalId is null || linked.Id == artist.LocalId))
        {
            var network = new DiscographyArtist(artist.Name, NetworkId: page, Source: source);
            return ReadOptions(c, network.Key) ?? new(linked.Mbid);
        }
        if (locals.Count <= 1 && shared is { ArtistMbid: not null } or { UseYouTube: true })
            return shared;
        var mbid = artist.LocalId is { } id
            ? c.Scalar<string>("SELECT mbid FROM artist WHERE id=@id", ("@id", id))
            : locals.Count == 1 ? locals[0].Mbid : null;
        if (mbid is not null)
            return new(mbid);
        // A single untagged library artist can inherit the one page chosen before the first download.
        return locals.Count == 1 && pages.Count == 1 ? ReadOptions(c, pages[0]) : null;
    }

    private static DiscographyOptions? ReadOptions(SqliteConnection c, string key) => c.Query("""
        SELECT artist_mbid, sort_by_name, include_unofficial, types FROM discography_preference WHERE artist_key=@key
        """, r => new DiscographyOptions(r.GetStringOrNull(0) is YouTubeChoice ? null : r.GetStringOrNull(0),
            r.GetInt32(1) == ByName, r.GetBoolean(2), (ReleaseTypes)r.GetInt32(3), r.GetStringOrNull(0) == YouTubeChoice, r.GetInt32(1) == OldestFirst),
        ("@key", key)).FirstOrDefault();

    public async Task SaveOptionsAsync(DiscographyArtist artist, DiscographyOptions options)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c =>
        {
            var name = Text.NameNormalizer.Normalize(artist.Name);
            var network = artist.LocalId is null && artist.NetworkId is { Length: > 0 };
            c.Execute("""
                INSERT INTO discography_preference(artist_key,artist_mbid,sort_by_name,include_unofficial,types,network_name)
                VALUES(@key,@mbid,@sort,@all,@types,@name)
                ON CONFLICT(artist_key) DO UPDATE SET artist_mbid=excluded.artist_mbid, sort_by_name=excluded.sort_by_name,
                    include_unofficial=excluded.include_unofficial, types=excluded.types, network_name=excluded.network_name
                """, ("@key", artist.Key), ("@mbid", options.UseYouTube ? YouTubeChoice : options.ArtistMbid), ("@sort", Sort(options)),
                ("@all", options.IncludeUnofficial), ("@types", (int)options.Types), ("@name", network ? name : null));
            if (name.Length > 0)
                c.Execute("""
                    INSERT INTO discography_preference(artist_key,sort_by_name,include_unofficial,types)
                    VALUES(@key,@sort,@all,@types)
                    ON CONFLICT(artist_key) DO UPDATE SET sort_by_name=excluded.sort_by_name,
                        include_unofficial=excluded.include_unofficial, types=excluded.types
                    """, ("@key", "choice:" + name), ("@sort", Sort(options)), ("@all", options.IncludeUnofficial), ("@types", (int)options.Types));
        }).ConfigureAwait(false);
    }

    private static int Sort(DiscographyOptions options) => options.ByName ? ByName : options.OldestFirst ? OldestFirst : 0;

    internal static void RemoveOrphanPreferences(SqliteConnection c)
    {
        if (c.Scalar<long>("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE name='discography_preference')") == 0)
            return;
        c.Execute("""
            DELETE FROM discography_preference WHERE artist_key GLOB 'artist:*'
                AND NOT EXISTS (SELECT 1 FROM artist WHERE id=CAST(substr(artist_key,8) AS INTEGER))
            """);
    }

    internal static void MergeArtistPreferences(SqliteConnection c, long from, long to) => c.Execute("""
        INSERT INTO discography_preference(artist_key,artist_mbid,sort_by_name,include_unofficial,types)
            SELECT @to,artist_mbid,sort_by_name,include_unofficial,types FROM discography_preference WHERE artist_key=@from
            ON CONFLICT(artist_key) DO UPDATE SET artist_mbid=excluded.artist_mbid WHERE discography_preference.artist_mbid IS NULL;
        DELETE FROM discography_preference WHERE artist_key=@from;
        """, ("@from", "artist:" + from), ("@to", "artist:" + to));

    public async Task<string?> SelectedEditionAsync(string group)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Scalar<string>(
            "SELECT selected_release_mbid FROM release_group WHERE mbid=@group", ("@group", group))).ConfigureAwait(false);
    }

    public async Task ChooseEditionAsync(DiscographyEdition edition)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c =>
        {
            EnsureGroup(c, edition);
            return c.Execute("UPDATE release_group SET selected_release_mbid=@edition WHERE mbid=@group",
                ("@edition", edition.Id), ("@group", edition.GroupId));
        }).ConfigureAwait(false);
        EditionChanged?.Invoke(edition.GroupId);
    }

    internal async Task<string?> LegacyBrowseIdAsync(DiscographyEdition edition, CancellationToken token)
    {
        // Older album downloads stored only the browse ID. A playlist without a link back to its album
        // can still identify it from the ordered recording IDs in the original download plan.
        var ids = edition.Tracks.Select(t => t.VideoId ?? "").ToList();
        if (ids.Count == 0 || ids.Contains("")) return null;
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var matches = await writer.Database.ReadAsync(c => c.Query("""
            WITH legacy AS (
                SELECT al.id,substr(al.source_edition,length('YouTubeMusic:')+1) AS browse
                FROM release al JOIN artist a ON a.id=al.album_artist_id
                WHERE al.source_edition GLOB 'YouTubeMusic:MPREb*' AND al.title_norm=@title AND a.id IN (SELECT artist_id FROM artist_spelling WHERE name_norm=@artist)
            ), plans AS (
                SELECT legacy.*, (SELECT j.discography_json FROM download_job j WHERE j.kind='album' AND j.superseded=0
                    AND coalesce(json_extract(j.discography_json,'$.edition.playlistId'),json_extract(j.discography_json,'$.edition.id'))=legacy.browse
                    ORDER BY j.id DESC LIMIT 1) AS plan FROM legacy
            )
            SELECT browse FROM plans WHERE CASE WHEN json_array_length(plan,'$.edition.tracks')>0 THEN
                (SELECT json_group_array(json_extract(t.value,'$.videoId')) FROM json_each(plan,'$.edition.tracks') t)=@ids
            ELSE
                EXISTS (SELECT 1 FROM track WHERE release_id=plans.id AND state='active') AND NOT EXISTS (
                    SELECT 1 FROM track t WHERE t.release_id=plans.id AND t.state='active' AND NOT EXISTS (
                        SELECT 1 FROM track_file tf JOIN provenance p ON p.file_id=tf.file_id
                        WHERE tf.track_id=t.id AND t.track_no>0 AND coalesce(t.disc_no,1)=1 AND p.source='download'
                          AND p.source_id='YouTubeMusic:'||json_extract(@ids,'$['||(t.track_no-1)||']')))
            END
            LIMIT 2
            """, r => r.GetString(0), ("@title", Text.NameNormalizer.Normalize(edition.Title)),
            ("@artist", Text.NameNormalizer.Normalize(edition.Artist)),
            ("@ids", System.Text.Json.JsonSerializer.Serialize(ids, DiscographyJson.Default.IReadOnlyListString))), token).ConfigureAwait(false);
        return matches is [var id] ? id : null;
    }

    public Task<bool> BindAsync(OwnedAlbum album, DiscographyEdition edition) =>
        rewriter.ApplyAlbumBindingAsync(album.Id, new TagEdit
        {
            ReleaseMbid = edition.Id,
            ReleaseGroupMbid = edition.GroupId,
            ReleaseType = edition.PrimaryType?.ToLowerInvariant(),
        }, EnrichmentStore.Summary(edition.Title, edition.Date));

    private static void EnsureGroup(SqliteConnection c, DiscographyEdition edition) => c.Execute("""
        INSERT OR IGNORE INTO release_group(mbid,title) VALUES(@group,@title)
        """, ("@group", edition.GroupId), ("@title", edition.Title));

    public async Task<IReadOnlyList<OwnedAlbum>> CollectionAsync(string artist, string? mbid = null, string? group = null, IReadOnlyList<string>? additionalArtists = null)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => Collection(c, artist, mbid, group, additionalArtists)).ConfigureAwait(false);
    }

    /// <summary>
    /// The albums of the artist or of the release group: the tracks that have a file, and the hidden ones also without it.
    /// </summary>
    internal static IReadOnlyList<OwnedAlbum> Collection(SqliteConnection c, string artist, string? mbid, string? group, IReadOnlyList<string>? additionalArtists = null)
    {
        // An album of several artists is owned by each of them.
        var rows = c.Query("""
            WITH named(id) AS (
                SELECT id FROM artist WHERE mbid=@mbid UNION SELECT artist_id FROM artist_spelling
                WHERE name_norm=@name OR name_norm IN (SELECT value FROM json_each(@artists)))
            SELECT al.id,a.name,al.title,al.mbid,g.mbid,t.id,coalesce(t.title_override,r.title),
                   coalesce(f.duration_ms,r.duration_ms),r.mbid,f.codec,
                   CASE WHEN f.codec='opus' AND f.duration_ms>0 AND f.bitrate<32
                        THEN CAST(round(8.0*f.size/f.duration_ms) AS INTEGER) ELSE f.bitrate END,
                   (SELECT p.source_id FROM provenance p WHERE p.file_id=f.id AND p.source='download' LIMIT 1), al.source_edition, coalesce(t.disc_no,1),t.track_no,
                   t.hidden_at IS NOT NULL OR al.hidden_at IS NOT NULL, f.publish_state='published'
            FROM artist a JOIN release al ON al.album_artist_id=a.id JOIN track t ON t.release_id=al.id
            JOIN recording r ON r.id=t.recording_id
            LEFT JOIN release_group g ON g.id=al.release_group_id
            JOIN track_file tf ON tf.track_id=t.id JOIN file f ON f.id=tf.file_id
            WHERE (g.mbid=@group OR al.album_artist_id IN (
                    SELECT id FROM named UNION SELECT credit_id FROM credit_part WHERE artist_id IN (SELECT id FROM named)))
                  AND t.state='active' AND (f.publish_state='published'
                      OR f.publish_state='missing' AND (t.hidden_at IS NOT NULL OR al.hidden_at IS NOT NULL))
            ORDER BY f.publish_state='published' DESC, tf.is_primary DESC, f.bitrate DESC, t.id, f.id
            """, r => (Id: r.GetInt64(0), Artist: r.GetString(1), Title: r.GetString(2), Release: r.GetStringOrNull(3), Group: r.GetStringOrNull(4), SourceEdition: r.GetStringOrNull(12),
            Track: new OwnedTrack(r.GetInt64(5), r.GetString(6), r.GetInt64OrNull(7), r.GetStringOrNull(8),
                Format(r.GetString(9), r.GetInt32OrNull(10)), r.GetStringOrNull(11), r.GetInt32(13), r.GetInt32OrNull(14)) { Hidden = r.GetBoolean(15), HasFile = r.GetBoolean(16) }),
            ("@name", Text.NameNormalizer.Normalize(artist)), ("@mbid", mbid), ("@group", group),
            ("@artists", additionalArtists is null ? null : System.Text.Json.JsonSerializer.Serialize(
                additionalArtists.Select(Text.NameNormalizer.Normalize).Distinct().ToList(), DiscographyJson.Default.IReadOnlyListString)));
        return rows.GroupBy(r => (r.Id, r.Artist, r.Title, r.Release, r.Group, r.SourceEdition))
            .Select(g => new OwnedAlbum(g.Key.Id, g.Key.Artist, g.Key.Title, g.Key.Release, g.Key.Group,
                g.Select(r => r.Track).DistinctBy(t => t.Id).ToList(), g.Key.SourceEdition)).ToList();
    }

    private static string Format(string codec, int? bitrate)
    {
        var label = codec.Equals("opus", StringComparison.OrdinalIgnoreCase) ? "Opus" : codec.ToUpperInvariant();
        return bitrate is > 0 && label != "FLAC" ? label + " " + bitrate : label;
    }
}
