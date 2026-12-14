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

    /// <summary>
    /// The release group whose preferred edition was changed by the listener.
    /// </summary>
    public event Action<string>? EditionChanged;

    public async Task<DiscographyOptions> OptionsAsync(DiscographyArtist artist)
    {
        await writer.Ready.ConfigureAwait(false);
        return await writer.Database.ReadAsync(c =>
        {
            var choice = ReadOptions(c, PreferenceKey(c, artist)) ?? ReadOptions(c, artist.Key) ?? new();
            if (choice.ArtistMbid is not null || choice.UseYouTube)
                return choice;

            var name = Text.NameNormalizer.Normalize(artist.Name);
            var ids = c.Query("""
                SELECT mbid FROM artist WHERE (@id IS NOT NULL AND id=@id) OR
                    (@id IS NULL AND id IN (SELECT artist_id FROM artist_spelling WHERE name_norm=@name)) LIMIT 2
                """, r => r.GetStringOrNull(0), ("@id", artist.LocalId), ("@name", name));
            return ids.Count == 1 && ids[0] is { } mbid ? choice with { ArtistMbid = mbid } : choice;
        }).ConfigureAwait(false);
    }

    private static string PreferenceKey(SqliteConnection c, DiscographyArtist artist)
    {
        var name = Text.NameNormalizer.Normalize(artist.Name);
        var ambiguous = c.Scalar<long>("SELECT count(*) FROM artist_spelling WHERE name_norm=@name", ("@name", name)) > 1;
        return name.Length == 0 || ambiguous ? artist.Key : "choice:" + name;
    }

    private static DiscographyOptions? ReadOptions(SqliteConnection c, string key) => c.Query("""
        SELECT artist_mbid, sort_by_name, include_unofficial, types FROM discography_preference WHERE artist_key=@key
        """, r => new DiscographyOptions(r.GetStringOrNull(0) is YouTubeChoice ? null : r.GetStringOrNull(0),
            r.GetBoolean(1), r.GetBoolean(2), (ReleaseTypes)r.GetInt32(3), r.GetStringOrNull(0) == YouTubeChoice),
        ("@key", key)).FirstOrDefault();

    public async Task SaveOptionsAsync(DiscographyArtist artist, DiscographyOptions options)
    {
        await writer.Ready.ConfigureAwait(false);
        await writer.ExecuteAsync(c => WriteOptions(c, PreferenceKey(c, artist), options)).ConfigureAwait(false);
    }

    private static int WriteOptions(SqliteConnection c, string key, DiscographyOptions options) => c.Execute("""
        INSERT INTO discography_preference(artist_key, artist_mbid, sort_by_name, include_unofficial, types)
        VALUES(@key,@mbid,@sort,@all,@types)
        ON CONFLICT(artist_key) DO UPDATE SET artist_mbid=excluded.artist_mbid, sort_by_name=excluded.sort_by_name,
            include_unofficial=excluded.include_unofficial, types=excluded.types
        """, ("@key", key), ("@mbid", options.UseYouTube ? YouTubeChoice : options.ArtistMbid), ("@sort", options.ByName),
        ("@all", options.IncludeUnofficial), ("@types", (int)options.Types));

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
        var rows = c.Query("""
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
            WHERE (a.mbid=@mbid OR g.mbid=@group OR a.id IN (SELECT artist_id FROM artist_spelling
                WHERE name_norm=@name OR name_norm IN (SELECT value FROM json_each(@artists))))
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
