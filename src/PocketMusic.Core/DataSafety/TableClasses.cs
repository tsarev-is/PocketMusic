using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.DataSafety;

/// <summary>
/// Which backup part a table goes to.
/// </summary>
public enum TableClass
{
    /// <summary>
    /// The open part <c>library-&lt;date&gt;.pmbak</c>: what is also in the file tags and the playlists.
    /// </summary>
    Open,

    /// <summary>
    /// The encrypted part <c>private-&lt;date&gt;.pmenc</c>: listening history, search history, resume positions.
    /// </summary>
    Private,

    /// <summary>
    /// Neither: caches, secrets, the state of this phone.
    /// </summary>
    Excluded,
}

/// <summary>
/// The rows of an open table that stay in the backup: <c>DELETE ... WHERE NOT (KeepWhere)</c> removes the others.
/// </summary>
/// <param name="Table">
/// Table name.
/// </param>
/// <param name="KeepWhere">
/// SQL condition on the table's own columns that holds for the rows to keep.
/// </param>
public sealed record RowFilter(string Table, string KeepWhere);

/// <summary>
/// The registry of table classes. A table that is not listed here is treated as excluded and a test
/// fails until the change that added it classifies it: new data never reaches the open part by default.
/// </summary>
public static class TableClasses
{
    private static readonly Dictionary<string, TableClass> Known = new(StringComparer.Ordinal)
    {
        // the library foundation
        ["artist"] = TableClass.Open,
        ["artist_name"] = TableClass.Open,
        ["artist_alias"] = TableClass.Open,
        ["credit_part"] = TableClass.Open,
        ["credit_name"] = TableClass.Open,
        ["credit_pending"] = TableClass.Open,
        ["recording"] = TableClass.Open,
        ["recording_artist"] = TableClass.Open,
        ["release_group"] = TableClass.Open,
        ["artwork"] = TableClass.Open,
        ["release"] = TableClass.Open,
        ["track"] = TableClass.Open,
        ["file"] = TableClass.Open,
        ["track_file"] = TableClass.Open,
        ["provenance"] = TableClass.Open,
        ["track_genre"] = TableClass.Open,
        ["app_state"] = TableClass.Excluded,
        ["scan_skip"] = TableClass.Excluded,

        // A restored library knows no sync, so its next one removes nothing. The times of the corrections, likes and playlists go along: without
        // them an older correction of the other device could not be told from a newer one.
        ["sync_change"] = TableClass.Open,
        ["sync_peer"] = TableClass.Excluded,
        ["sync_pair"] = TableClass.Excluded,
        ["sync_removed"] = TableClass.Excluded,
        ["sync_removed_item"] = TableClass.Excluded,
        ["sync_sound"] = TableClass.Excluded,
        ["sync_words"] = TableClass.Excluded,
        // Without the time of its change a restored setting is not told to the other device, and an older one of that device takes its place.
        ["sync_setting"] = TableClass.Open,
        ["sync_heard"] = TableClass.Excluded,
        ["sync_podcast"] = TableClass.Excluded,
        ["sync_waiting"] = TableClass.Excluded,
        // Without it the listens of the other device would come a second time after a restore.
        ["sync_play"] = TableClass.Private,

        // data safety
        ["publish_job"] = TableClass.Excluded,
        ["file_swap"] = TableClass.Excluded,
        ["backup_status"] = TableClass.Excluded,

        // The state of imports in progress on this phone.
        ["import_batch"] = TableClass.Excluded,
        ["import_item"] = TableClass.Excluded,

        // The audit stays on this phone, and backups keep only the account's sign-in status.
        ["outbound_log"] = TableClass.Excluded,
        ["source_account"] = TableClass.Open,

        // ♥ and 'never' go to the open part (filtered below); listening history, stats and Continue positions are private.
        ["feedback"] = TableClass.Open,
        ["play_event"] = TableClass.Private,
        ["resume_point"] = TableClass.Private,
        ["listen_stats"] = TableClass.Private,

        // Tables of the features that come later.
        ["playlist_folder"] = TableClass.Open,
        ["playlist"] = TableClass.Open,
        ["playlist_item"] = TableClass.Open,
        ["transfer_batch"] = TableClass.Open,
        ["transfer_playlist"] = TableClass.Open,
        ["transfer_playlist_alias"] = TableClass.Open,
        ["transfer_entry"] = TableClass.Open,
        ["transfer_item"] = TableClass.Open,
        ["transfer_removed_batch"] = TableClass.Open,
        ["transfer_follow_channel"] = TableClass.Open,
        ["pin"] = TableClass.Open,
        ["ui_list_state"] = TableClass.Open,
        ["app_setting"] = TableClass.Open,
        ["lyrics"] = TableClass.Open,
        ["lyrics_probe"] = TableClass.Excluded,
        ["search_history"] = TableClass.Private,
        ["search_recent_object"] = TableClass.Private,

        // The index is rebuilt from the library, so its bookkeeping never goes into a backup.
        ["search_meta"] = TableClass.Excluded,
        ["search_folder"] = TableClass.Excluded,
        ["search_name"] = TableClass.Excluded,
        ["search_dirty"] = TableClass.Excluded,
        ["playback_state"] = TableClass.Excluded,
        ["queue_entry"] = TableClass.Excluded,

        // Downloads in progress on this phone (staging paths, partial data, JobScheduler state).
        ["download_job"] = TableClass.Excluded,
        ["source_health"] = TableClass.Excluded,

        // Screen state and the preview snapshot belong to this phone.
        ["search_session"] = TableClass.Excluded,
        ["preview_snapshot"] = TableClass.Excluded,

        // The work state and the answers cached on this phone; the identifiers are in the open tables and in the tags.
        ["enrichment_item"] = TableClass.Excluded,
        ["schema_migration"] = TableClass.Open,
        ["file_analysis"] = TableClass.Open,
        ["track_transition"] = TableClass.Open,
        ["lyrics_offset"] = TableClass.Open,
        ["metadata_cache"] = TableClass.Excluded,
        ["cover_origin"] = TableClass.Open,
        ["download_cover"] = TableClass.Excluded,
        ["operation_grant"] = TableClass.Excluded,

        // The steps of the files imported on this phone are work state.
        ["enrichment_step"] = TableClass.Excluded,

        // Imported listening history is private.
        ["history_import"] = TableClass.Private,
        ["history_listen"] = TableClass.Private,
        ["history_choice"] = TableClass.Private,

        // Preferences and wishlist items are kept in the open part.
        ["discography_preference"] = TableClass.Open,
        ["external_item"] = TableClass.Open,

        // The download's original folder is specific to this collection location.
        ["release_download_origin"] = TableClass.Excluded,

        // The owner's choices («Не показывать», «Это разные треки», refused candidates) and the link of a clip to
        // its album track go with the library; the files the scanner saw, the undo of a merge and the batches belong to this phone.
        ["health_dismissal"] = TableClass.Open,
        ["replacement_rejection"] = TableClass.Open,
        ["clip_counterpart"] = TableClass.Open,
        ["unsupported_file"] = TableClass.Excluded,
        ["duplicate_merge"] = TableClass.Excluded,
        ["duplicate_merge_move"] = TableClass.Excluded,
        ["duplicate_offer"] = TableClass.Excluded,
        ["restored_track"] = TableClass.Excluded,
        ["health_batch_item"] = TableClass.Excluded,
        ["health_recognize"] = TableClass.Excluded,
        // The downloads, album groups, held imports and tag backups of «Найти копию лучше» and «Исправить теги» are work of this phone.
        ["better_copy_job"] = TableClass.Excluded,
        ["album_replacement"] = TableClass.Excluded,
        ["import_hold"] = TableClass.Excluded,
        ["legacy_tags_fix"] = TableClass.Excluded,
        // What the owner decided about names, covers and albums («Изменить теги», «Оставить как есть», «Вернуть как было») goes with the library: no
        // automatic work touches these files after a restore either. The fixes themselves, their undo and the journals are filtered out below. What the owner
        // wrote and no file has yet goes along with its pictures (OwnerEditBackup).
        ["owner_edit"] = TableClass.Open,
        ["tidy_name"] = TableClass.Open,
        ["tidy_cover"] = TableClass.Open,
        ["album_change"] = TableClass.Open,
        ["album_change_member"] = TableClass.Open,
        ["album_cohort"] = TableClass.Excluded,
        // An original on its way to the previous copies: without its row nobody would know the hidden file it waits in.
        ["displaced_file"] = TableClass.Open,
        // Legacy 0.4.0 tables, dropped by migration 0040. Classify them before migrating old backups.
        ["telegram_feed_item"] = TableClass.Excluded,
        ["telegram_feed_state"] = TableClass.Excluded,
        // The subscriptions are columns of artist; the snapshot of a followed artist's catalog goes with them, so that a
        // restored phone neither takes the whole catalog for new releases nor downloads what came out before the last known release.
        ["follow_release"] = TableClass.Open,

        // Everything that tells the owner's taste goes only to the encrypted part. A style has a row only for
        // its «Никогда» (filtered below), which the open part keeps like the other exclusions.
        ["style"] = TableClass.Open,
        ["taste_signal"] = TableClass.Private,
        ["affinity_cache"] = TableClass.Private,
        ["artist_edge"] = TableClass.Private,
        ["graph_artist"] = TableClass.Private,
        ["exposure"] = TableClass.Private,
        ["popularity_bucket"] = TableClass.Private,
        ["rec_metric"] = TableClass.Private,
        ["rec_baseline"] = TableClass.Private,
        ["rec_guess"] = TableClass.Private,
        ["taste_state"] = TableClass.Private,
        ["release_language"] = TableClass.Open,
        // The editions, the candidates and what the search for them spent follow from the taste; the common feed of
        // new releases is a cache of this phone.
        ["generated_issue"] = TableClass.Private,
        ["generated_issue_item"] = TableClass.Private,
        ["release_offer"] = TableClass.Private,
        ["discovery_shelf"] = TableClass.Private,
        ["discovery_search"] = TableClass.Private,
        ["discovery_candidate"] = TableClass.Private,
        ["fresh_release"] = TableClass.Excluded,
        ["affinity_dirty"] = TableClass.Excluded,
        ["graph_stale"] = TableClass.Excluded,

        // The marks and what is known of a track («Не улучшать») are the owner's; the budget of the day, the pilot
        // and its measurements, the searches and the copies they found belong to this phone.
        ["upgrade_state"] = TableClass.Open,
        ["upgrade_mark"] = TableClass.Open,
        ["upgrade_mark_search"] = TableClass.Excluded,
        ["upgrade_mark_find"] = TableClass.Excluded,
        ["upgrade_budget"] = TableClass.Excluded,
        ["upgrade_pilot"] = TableClass.Excluded,
        ["upgrade_pilot_track"] = TableClass.Excluded,
        ["upgrade_pilot_candidate"] = TableClass.Excluded,
        ["upgrade_pilot_route"] = TableClass.Excluded,
        ["download_latency"] = TableClass.Excluded,

        // The refused copies go with the wishlist; the budget of the day and the passes belong to this phone.
        ["wishlist_rejection"] = TableClass.Open,
        ["wishlist_recheck_budget"] = TableClass.Excluded,
        ["wishlist_recheck_run"] = TableClass.Excluded,

        // The better copies of albums and single tracks and what the owner answered go with the library; without the offers a checked album
        // would lose its own for a month. An album or a track whose files are others on the restored phone is checked again.
        ["album_quality_check"] = TableClass.Open,
        ["album_quality_offer"] = TableClass.Open,
        ["track_quality_check"] = TableClass.Open,
        ["track_quality_offer"] = TableClass.Open,
        // The automatic replacements and their day belong to this phone, as the journal of the replaced files and the previous copies do.
        ["quality_replacement"] = TableClass.Excluded,
        ["quality_replacement_budget"] = TableClass.Excluded,

        // A digest of the listening history, as private as the history itself.
        ["recap"] = TableClass.Private,

        // How the owner's music sounds; the vectors and the basis they are packed in go together.
        ["track_vec"] = TableClass.Private,
        ["sound_basis"] = TableClass.Private,

        // The favourite stations go with the library; the recent ones tell what was listened to, like the history; the
        // station the player holds belongs to this phone.
        ["radio_station"] = TableClass.Open,
        ["radio_recent"] = TableClass.Private,
        ["radio_session"] = TableClass.Excluded,
        ["podcast"] = TableClass.Open,
        ["podcast_episode"] = TableClass.Excluded,
        ["podcast_progress"] = TableClass.Private,
        ["podcast_download"] = TableClass.Excluded,
        ["podcast_session"] = TableClass.Excluded,

        // The candidates outside the collection follow from the taste, the listens and the answers about
        // them are the history itself. The cache of the streams is a folder, not a table, and goes nowhere.
        ["network_track"] = TableClass.Private,
        ["network_artist"] = TableClass.Private,
        ["network_search"] = TableClass.Private,
        ["network_pool_night"] = TableClass.Private,

        // The taste in groups by the sound.
        ["taste_facet"] = TableClass.Private,
    };

    /// <summary>
    /// Rows of open tables that are kept, in the order they are applied (a child table is filtered after its parent).
    /// Playlists of kind <c>generated</c> (подборки) and files that are not published never reach a backup.
    /// </summary>
    public static IReadOnlyList<RowFilter> OpenFilters { get; } =
    [
        new("file", "publish_state <> 'publishing' OR id IN (SELECT file_id FROM displaced_file)"),
        new("file_analysis", "file_id IN (SELECT id FROM file)"),
        new("track_transition", "file_id IN (SELECT id FROM file)"),
        new("lyrics_offset", "file_id IN (SELECT id FROM file)"),
        new("track_file", "file_id IN (SELECT id FROM file)"),
        new("provenance", "file_id IN (SELECT id FROM file)"),
        new("clip_counterpart", "file_id IN (SELECT id FROM file)"),
        new("replacement_rejection", "track_id IN (SELECT id FROM track)"),
        new("upgrade_state", "track_id IN (SELECT id FROM track)"),
        new("upgrade_mark", "track_id IN (SELECT id FROM track)"),
        new("track_quality_check", "track_id IN (SELECT id FROM track)"),
        new("track_quality_offer", "track_id IN (SELECT id FROM track)"),
        new("playlist", "kind <> 'generated'"),
        new("playlist_item", "playlist_id IN (SELECT id FROM playlist)"),
        new("feedback", "kind IN ('like', 'never') AND target_id >= 0"),
        new("style", "id IN (SELECT target_id FROM feedback WHERE target_type = 'style')"),
        new("release_language", "mbid IN (SELECT mbid FROM release WHERE mbid IS NOT NULL)"),
        new("transfer_batch", "state = 'applied'"),
        new("radio_station", "favorite_pos IS NOT NULL"),
        new("owner_edit", "file_id IN (SELECT id FROM file)"),
        // Without the time a track was wanted again, a removal of before would be the later word. A removal of the time of the backup is not told any more.
        new("sync_change", "kind = 'track' AND gone = 0 AND CAST(key AS INTEGER) IN (SELECT id FROM track WHERE state = 'active') OR kind = 'playlist' OR kind = 'feedback' AND key NOT LIKE '%:-%' "
            + "AND (key NOT LIKE 'style:never:%' OR CAST(substr(key, 13) AS INTEGER) IN (SELECT id FROM style)) OR kind = 'tags' AND CAST(key AS INTEGER) IN (SELECT id FROM file)"),
        new("tidy_name", "(state IN ('kept', 'undone') OR undo_pending = 1) AND file_id IN (SELECT id FROM file)"),
        new("tidy_cover", "state = 'undone' AND release_id IN (SELECT id FROM release)"),
        new("album_change", "coalesce(decision, '') IN ('kept', 'undone') AND undo_of IS NULL AND state IN ('done', 'cancelled')"),
        new("album_change_member", "change_id IN (SELECT id FROM album_change) AND file_id IN (SELECT id FROM file)"),
    ];

    /// <summary>
    /// Condition of a <c>track</c> row that is kept: a track whose files are all still being published is not part of any backup
    /// (a track without files at all, such as one made from tags only, is kept).
    /// </summary>
    public const string TrackKeepWhere =
        "NOT EXISTS (SELECT 1 FROM track_file tf WHERE tf.track_id = track.id) "
        + "OR EXISTS (SELECT 1 FROM track_file tf JOIN file f ON f.id = tf.file_id WHERE tf.track_id = track.id AND f.publish_state <> 'publishing')";

    /// <summary>
    /// Registers the class of a table (tests of the change that adds the table).
    /// </summary>
    /// <param name="table">
    /// Table name.
    /// </param>
    /// <param name="tableClass">
    /// Its class.
    /// </param>
    internal static void Register(string table, TableClass tableClass)
    {
        Known[table] = tableClass;
    }

    /// <summary>
    /// The class of a table.
    /// </summary>
    /// <param name="table">
    /// Table name.
    /// </param>
    /// <returns>
    /// The class, or <see langword="null"/> when the table is not classified.
    /// </returns>
    public static TableClass? Classify(string table)
    {
        if (Known.TryGetValue(table, out var known))
        {
            return known;
        }

        // The search index (FTS5 tables and their shadow tables) is rebuilt from the library.
        if (table.Contains("_fts", StringComparison.Ordinal) || table.StartsWith("name_tri", StringComparison.Ordinal))
        {
            return TableClass.Excluded;
        }

        return null;
    }

    /// <summary>
    /// Names of the tables of the database; internal SQLite tables and the shadow tables of virtual tables are left out.
    /// </summary>
    /// <param name="connection">
    /// Open connection.
    /// </param>
    /// <returns>
    /// The table names.
    /// </returns>
    public static IReadOnlyList<string> ListTables(SqliteConnection connection)
    {
        var all = connection.Query(
            "SELECT name, sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name",
            r => (Name: r.GetString(0), Sql: r.GetStringOrNull(1)));
        var virtualTables = all
            .Where(t => t.Sql?.StartsWith("CREATE VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase) == true)
            .Select(t => t.Name)
            .ToList();
        return all
            .Where(t => !virtualTables.Any(v => IsShadowOf(t.Name, v)))
            .Select(t => t.Name)
            .ToList();
    }

    private static bool IsShadowOf(string table, string virtualTable)
    {
        return table.StartsWith(virtualTable + "_", StringComparison.Ordinal)
            && table[(virtualTable.Length + 1)..] is "data" or "idx" or "content" or "docsize" or "config";
    }

    /// <summary>
    /// Tables of the database that are not classified.
    /// </summary>
    /// <param name="connection">
    /// Open connection.
    /// </param>
    /// <returns>
    /// The names of the unclassified tables; empty when every table has a class.
    /// </returns>
    public static IReadOnlyList<string> FindUnclassified(SqliteConnection connection)
    {
        return ListTables(connection).Where(t => Classify(t) is null).ToList();
    }

    /// <summary>
    /// Tables of the database that do not belong to <paramref name="part"/> (an unclassified table belongs to no part).
    /// </summary>
    /// <param name="connection">
    /// Open connection.
    /// </param>
    /// <param name="part">
    /// The part being built.
    /// </param>
    /// <returns>
    /// The names of the tables whose rows are removed from that part.
    /// </returns>
    public static IReadOnlyList<string> TablesOutside(SqliteConnection connection, TableClass part)
    {
        return ListTables(connection).Where(t => Classify(t) != part).ToList();
    }

    /// <summary>
    /// Tables of the database that belong to <paramref name="part"/>.
    /// </summary>
    /// <param name="connection">
    /// Open connection.
    /// </param>
    /// <param name="part">
    /// The part.
    /// </param>
    /// <returns>
    /// The table names.
    /// </returns>
    public static IReadOnlyList<string> TablesOf(SqliteConnection connection, TableClass part)
    {
        return ListTables(connection).Where(t => Classify(t) == part).ToList();
    }
}
