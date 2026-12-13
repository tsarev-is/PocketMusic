using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Sources.Imports;

public sealed record TransferPlaylistCandidate(long Id, string Title, double Similarity);

internal static class TransferPlaylists
{
    internal sealed record Binding(long Id, long? PlaylistId, string? SourceId, string Title, string? CreatedBatch,
        IReadOnlyList<Alias> Aliases);
    internal sealed record Alias(string Title, string Hash, string[] Keys);
    internal sealed record Occurrence(ExportTrack Track, string Key, string Pair)
    {
        public string Identity => Track.SourceId ?? Track.VideoId ?? Pair;
    }

    internal sealed record Entry(long? JournalId, long? EntryId, string Key, string Pair, string State);

    public static string Pair(string? artist, string? title) =>
        TextNormalizer.Normalize(artist) + "|" + TextNormalizer.Normalize(title);

    public static Occurrence[] Occurrences(ExportPlaylist playlist)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        return playlist.Tracks.Select(track =>
        {
            var pair = Pair(track.Artist, track.Title);
            var identity = track.SourceId ?? track.VideoId;
            var key = identity is null ? "pair:" + pair : "id:" + identity;
            counts[key] = counts.GetValueOrDefault(key) + 1;
            return new Occurrence(track, key + "#" + counts[key], pair);
        }).ToArray();
    }

    public static string Composition(Occurrence[] rows) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', rows.Select(row => row.Key)))));

    public static List<Binding> Load(SqliteConnection c, string source)
    {
        var aliases = c.Query("""
            SELECT a.transfer_playlist_id,a.source_title,a.composition_hash,a.occurrence_keys
            FROM transfer_playlist_alias a JOIN transfer_playlist t ON t.id=a.transfer_playlist_id
            WHERE t.source=@source ORDER BY a.rowid DESC
            """, r => (Id: r.GetInt64(0), Alias: new Alias(r.GetString(1), r.GetString(2),
                JsonSerializer.Deserialize(r.GetString(3), TransferJson.Default.StringArray) ?? [])), ("@source", source)).ToLookup(row => row.Id, row => row.Alias);
        var bindings = c.Query("""
            SELECT t.id,t.playlist_id,t.source_key,coalesce(p.name, (
                SELECT source_title FROM transfer_playlist_alias WHERE transfer_playlist_id=t.id ORDER BY rowid DESC LIMIT 1
            ),''),t.created_batch
            FROM transfer_playlist t LEFT JOIN playlist p ON p.id=t.playlist_id WHERE t.source=@source
            """, r => new Binding(r.GetInt64(0), r.GetInt64OrNull(1), r.GetStringOrNull(2), r.GetString(3),
                r.GetStringOrNull(4), aliases[r.GetInt64(0)].ToArray()), ("@source", source));
        // Older history imports have composition on the playlist itself. They acquire a binding
        // on the next write, while existing rows still carry their original batch.
        var legacy = c.Query("""
            SELECT p.id,p.name,p.import_batch,p.source_title,p.composition_hash
            FROM playlist p WHERE p.import_origin=@source AND p.composition_hash IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM transfer_playlist t WHERE t.playlist_id=p.id)
            """, r => (Id: r.GetInt64(0), Name: r.GetString(1), Batch: r.GetStringOrNull(2),
                Alias: new Alias(r.GetStringOrNull(3) ?? r.GetString(1), r.GetString(4), [])), ("@source", source));
        foreach (var row in legacy)
            bindings.Add(new(-row.Id, row.Id, null, row.Name, row.Batch, [row.Alias with
            { Keys = LegacyRows(c, row.Id).Select(x => x.Key).ToArray() }]));
        return bindings;
    }

    public static Binding? Exact(IEnumerable<Binding> bindings, ExportPlaylist list, Occurrence[] rows)
    {
        if (list.SourceId is { } sourceId && bindings.SingleOrDefault(binding => binding.SourceId == sourceId) is { } identified)
            return identified;
        var hash = Composition(rows);
        var legacy = HistoryImportService.Composition(list);
        var matches = bindings.Where(binding => CompatibleId(binding, list) && binding.Aliases.Any(alias =>
            alias.Title == list.Name && (alias.Hash == hash || alias.Hash == legacy))).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    public static bool CompatibleId(Binding binding, ExportPlaylist list) =>
        list.SourceId is null || binding.SourceId is null || binding.SourceId == list.SourceId;

    public static double Similarity(Binding binding, Occurrence[] rows)
    {
        var previous = binding.Aliases.FirstOrDefault()?.Keys ?? [];
        return previous.Length == 0 ? 0 : (double)previous.Intersect(rows.Select(row => row.Key), StringComparer.Ordinal).Count() / previous.Length;
    }

    public static List<Entry> Entries(SqliteConnection c, Binding binding)
    {
        if (binding.Id < 0 && binding.PlaylistId is long legacy)
            return LegacyRows(c, legacy);

        var rows = c.Query("""
            SELECT e.id,p.entry_id,e.occurrence_key,e.pair_key,e.state FROM transfer_entry e
            LEFT JOIN playlist_item p ON p.entry_id=e.entry_id
            WHERE e.transfer_playlist_id=@id AND (e.state<>'applied' OR p.entry_id IS NOT NULL)
            ORDER BY CASE e.state WHEN 'applied' THEN 0 WHEN 'removed_by_owner' THEN 1 ELSE 2 END,e.id DESC
            """, r => new Entry(r.GetInt64(0), r.GetInt64OrNull(1), r.GetString(2), r.GetString(3), r.GetString(4)),
            ("@id", binding.Id));

        if (binding.PlaylistId is long playlist)
            rows.AddRange(ReadRows(c, playlist, manualOnly: true));
        return rows;
    }

    private static List<Entry> LegacyRows(SqliteConnection c, long playlist, bool legacyOnly = false) => ReadRows(c, playlist, manualOnly: false, legacyOnly);

    private static List<Entry> ReadRows(SqliteConnection c, long playlist, bool manualOnly, bool legacyOnly = false)
    {
        var rows = c.Query("""
            SELECT pi.entry_id,coalesce(pi.artist,a.name,''),coalesce(pi.title,t.title_override,r.title,''),pi.video_id
            FROM playlist_item pi LEFT JOIN track t ON t.id=pi.track_id LEFT JOIN recording r ON r.id=t.recording_id
            LEFT JOIN recording_artist ra ON ra.recording_id=r.id AND ra.position=0 AND ra.role='primary' LEFT JOIN artist a ON a.id=ra.artist_id
            WHERE pi.playlist_id=@playlist AND (@legacy=0 OR pi.legacy_batch IS NOT NULL) AND (@manual=0 OR NOT EXISTS (
                SELECT 1 FROM transfer_entry e WHERE e.entry_id=pi.entry_id AND e.state='applied'
            ))
            ORDER BY pi.pos
            """, r => (Id: r.GetInt64(0), Pair: Pair(r.GetString(1), r.GetString(2)), Video: r.GetStringOrNull(3)),
            ("@playlist", playlist), ("@manual", manualOnly ? 1 : 0), ("@legacy", legacyOnly ? 1 : 0));
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        return rows.Select(row =>
        {
            var key = row.Video is null ? "pair:" + row.Pair : "id:" + row.Video;
            counts[key] = counts.GetValueOrDefault(key) + 1;
            return new Entry(null, row.Id, key + "#" + counts[key], row.Pair, "applied");
        }).ToList();
    }

    public static Entry?[] Match(Occurrence[] occurrences, List<Entry> available)
    {
        var usedEntries = new HashSet<long>();
        var usedJournal = new HashSet<long>();
        var exact = available.ToLookup(entry => entry.Key, StringComparer.Ordinal);
        var byPair = available.ToLookup(entry => entry.Pair, StringComparer.Ordinal);
        var matches = new Entry?[occurrences.Length];
        for (var i = 0; i < occurrences.Length; i++)
            matches[i] = Take(exact[occurrences[i].Key], _ => true);
        for (var i = 0; i < occurrences.Length; i++)
        {
            var row = occurrences[i];
            if (matches[i] is null && row.Pair != "|")
                matches[i] = Take(byPair[row.Pair], entry => entry.JournalId is null ||
                    entry.Key.StartsWith("pair:", StringComparison.Ordinal) || row.Track.SourceId is null && row.Track.VideoId is null);
        }
        return matches;

        Entry? Take(IEnumerable<Entry> candidates, Func<Entry, bool> eligible)
        {
            foreach (var candidate in candidates)
            {
                if (!eligible(candidate) || candidate.EntryId is long entry && usedEntries.Contains(entry) ||
                    candidate.JournalId is long journal && usedJournal.Contains(journal))
                    continue;
                if (candidate.EntryId is long entryId) usedEntries.Add(entryId);
                if (candidate.JournalId is long journalId) usedJournal.Add(journalId);
                return candidate;
            }
            return null;
        }
    }

    public static long Bind(SqliteConnection c, Binding? binding, string source, ExportPlaylist list, string batch)
    {
        if (binding is { Id: > 0 })
        {
            if (list.SourceId is { } id && binding.SourceId is null)
                c.Execute("UPDATE transfer_playlist SET source_key=@key WHERE id=@id", ("@key", id), ("@id", binding.Id));
            return binding.Id;
        }

        var created = c.Insert("""
            INSERT INTO transfer_playlist(source,source_key,playlist_id,created_batch)
            VALUES(@source,@key,@playlist,@batch)
            """, ("@source", source), ("@key", list.SourceId), ("@playlist", binding?.PlaylistId),
            ("@batch", binding?.Id < 0 ? binding.CreatedBatch : batch));
        if (binding is { Id: < 0, PlaylistId: long playlist })
        {
            foreach (var alias in binding.Aliases)
                SaveAlias(c, created, alias);
            if (binding.CreatedBatch is { } previous)
                foreach (var row in LegacyRows(c, playlist, legacyOnly: true))
                    Journal(c, created, row.Key, row.Pair, previous, row.EntryId, "applied");
        }
        return created;
    }

    public static void SaveAlias(SqliteConnection c, long binding, Alias alias) => c.Execute("""
        INSERT OR REPLACE INTO transfer_playlist_alias(transfer_playlist_id,source_title,composition_hash,occurrence_keys)
        VALUES(@id,@title,@hash,@keys)
        """, ("@id", binding), ("@title", alias.Title), ("@hash", alias.Hash), ("@keys", JsonSerializer.Serialize(alias.Keys, TransferJson.Default.StringArray)));

    public static void Remember(Dictionary<long, Binding> bindings, Binding? previous, long id, long? playlist,
        string? sourceId, Alias alias, string batch)
    {
        if (previous is { Id: < 0 })
            bindings.Remove(previous.Id);

        var aliases = previous?.Aliases.Where(existing => existing.Title != alias.Title || existing.Hash != alias.Hash) ?? [];
        bindings[id] = new(id, playlist, sourceId ?? previous?.SourceId, previous?.Title ?? alias.Title,
            previous is null || playlist != previous.PlaylistId ? batch : previous.CreatedBatch, [alias, .. aliases]);
    }

    public static long EnsurePlaylist(SqliteConnection c, long binding, long? playlist, string title, string label, string batch, long now)
    {
        if (playlist is long existing)
            return existing;
        var name = HistoryImportService.FreshName(c, title);
        var id = c.Insert("""
            INSERT INTO playlist(name,name_norm,kind,created_at,modified_at,origin_label)
            VALUES(@name,@norm,'imported',@now,@now,@label)
            """, ("@name", name), ("@norm", NameNormalizer.Normalize(name)), ("@now", now), ("@label", label));
        c.Execute("UPDATE transfer_playlist SET playlist_id=@playlist,created_batch=@batch,state='live' WHERE id=@id",
            ("@playlist", id), ("@batch", batch), ("@id", binding));
        return id;
    }

    public static long Append(SqliteConnection c, long playlist, int pos, ExportTrack row, PlannedPair? match, long now)
    {
        var title = string.IsNullOrWhiteSpace(row.Title) ? match?.Title ?? "" : row.Title;
        var artist = string.IsNullOrWhiteSpace(row.Artist) ? match?.Artist ?? "" : row.Artist;
        return c.Insert("""
            INSERT INTO playlist_item(playlist_id,pos,track_id,added_at,artist,title,album,video_id)
            VALUES(@playlist,@pos,@track,@at,@artist,@title,@album,@video)
            """, ("@playlist", playlist), ("@pos", pos), ("@track", match?.Applied == MatchBand.Found ? match.TrackId : null),
            ("@at", row.AddedAt?.ToUnixTimeMilliseconds() ?? now), ("@artist", artist), ("@title", title),
            ("@album", row.Album), ("@video", row.VideoId));
    }

    public static void Journal(SqliteConnection c, long binding, string key, string pair, string batch, long? entry, string state) =>
        c.Execute("""
            INSERT INTO transfer_entry(transfer_playlist_id,occurrence_key,pair_key,batch_key,entry_id,state)
            VALUES(@id,@key,@pair,@batch,@entry,@state)
            """, ("@id", binding), ("@key", key), ("@pair", pair), ("@batch", batch), ("@entry", entry), ("@state", state));

    public static void RemoveBatch(SqliteConnection c, string batch)
    {
        var affected = c.Query("""
            SELECT DISTINCT p.id FROM playlist p LEFT JOIN transfer_playlist b ON b.playlist_id=p.id
            WHERE p.import_batch=@batch OR b.created_batch=@batch OR EXISTS (
                SELECT 1 FROM transfer_entry e WHERE e.transfer_playlist_id=b.id AND e.batch_key=@batch AND e.state='applied'
            )
            """, r => r.GetInt64(0), ("@batch", batch));

        c.Execute("""
            DELETE FROM playlist_item WHERE legacy_batch=@batch OR entry_id IN (
                SELECT entry_id FROM transfer_entry WHERE batch_key=@batch AND state='applied'
            );
            UPDATE transfer_entry SET state='undone',entry_id=NULL WHERE batch_key=@batch AND state='applied';
            """, ("@batch", batch));

        foreach (var playlist in affected)
        {
            var remaining = c.Scalar<long>("SELECT COUNT(*) FROM playlist_item WHERE playlist_id=@id", ("@id", playlist));
            var owned = c.Scalar<long>("""
                SELECT count(*) FROM playlist p LEFT JOIN transfer_playlist b ON b.playlist_id=p.id
                WHERE p.id=@id AND (b.created_batch=@batch OR (b.id IS NULL AND p.import_batch=@batch))
                """, ("@id", playlist), ("@batch", batch)) > 0;
            if (owned && remaining == 0)
            {
                c.Execute("""
                    UPDATE transfer_playlist SET state='removed',created_batch=NULL WHERE playlist_id=@id;
                    DELETE FROM playlist WHERE id=@id;
                    """, ("@id", playlist));
                continue;
            }

            c.Execute("""
                UPDATE playlist SET history_import_id=NULL,import_batch=NULL,import_origin=NULL,composition_hash=NULL,source_title=NULL
                WHERE id=@id AND import_batch=@batch;
                """, ("@id", playlist), ("@batch", batch));
            if (!owned)
                continue;
            var next = c.Scalar<string>("""
                SELECT e.batch_key FROM transfer_entry e JOIN playlist_item pi ON pi.entry_id=e.entry_id
                LEFT JOIN transfer_batch t ON t.batch_key=e.batch_key
                LEFT JOIN history_import h ON h.batch_key=e.batch_key
                WHERE e.state='applied' AND pi.playlist_id=@id
                ORDER BY coalesce(t.created_at,h.created_at,0),e.id LIMIT 1
                """, ("@id", playlist));
            c.Execute("UPDATE transfer_playlist SET created_batch=@next WHERE playlist_id=@id", ("@next", next), ("@id", playlist));
            if (next is null)
                c.Execute("UPDATE playlist SET kind='manual',origin_label=NULL WHERE id=@id", ("@id", playlist));
        }
    }
}
