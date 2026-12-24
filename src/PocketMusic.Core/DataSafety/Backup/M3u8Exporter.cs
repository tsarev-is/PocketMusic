using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// Writes the owner's playlists as M3U8 files into the visible folder <c>Music/PocketMusic/Playlists/</c>, one per playlist,
/// so a collection copied to a PC keeps its playlists. Playlists of kind <c>generated</c> (подборки) are not written. A track
/// without a file on the phone keeps its line with the last known path. The folder is not read by the scanner and not touched
/// by the reconciliation.
/// </summary>
public sealed class M3u8Exporter
{
    /// <summary>
    /// Folder name under the collection root.
    /// </summary>
    public const string FolderName = "Playlists";

    private const string NamesKey = "backup.m3u8_names";
    private const string Header = "#EXTM3U\n";
    private const int MaxNameLength = 100;

    // The hidden copy adds a dot, a number, «.m3u8» and «.tmp», and a file name holds 255 bytes.
    private const int MaxNameBytes = 230;

    private readonly TimeProvider _clock;
    private readonly LibraryDatabase _database;
    private readonly AppStateStore _state;
    private readonly IPublishFileSystem _files;
    private readonly ILogger<M3u8Exporter> _logger;
    private readonly SemaphoreSlim _exports = new(1, 1);

    /// <summary>
    /// Creates the exporter.
    /// </summary>
    /// <param name="database">
    /// The library database.
    /// </param>
    /// <param name="state">
    /// Internal app state, where the names of the files written last time are kept.
    /// </param>
    /// <param name="files">
    /// File system.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    /// <param name="clock">
    /// The phone clock for relative dates and daily random selections.
    /// </param>
    public M3u8Exporter(LibraryDatabase database, AppStateStore state, IPublishFileSystem files, ILogger<M3u8Exporter> logger, TimeProvider? clock = null)
    {
        _database = database;
        _state = state;
        _files = files;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    internal async Task RecoverAsync(string root, IReadOnlyList<string> replacements)
    {
        var folder = Path.Combine(root, FolderName);
        var files = CollectionFileSystem.Of(_files, root);
        if (!files.DirectoryExists(folder)) return;
        var retry = replacements.Any(path => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        var entries = files.List(folder).ToList();
        foreach (var subfolder in entries.Where(e => e.IsDirectory).ToList())
            entries.AddRange(files.List(subfolder.Path));
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry.Path);
            if (!entry.IsDirectory && name.StartsWith('.') && name.EndsWith(".m3u8.tmp", StringComparison.OrdinalIgnoreCase))
            {
                files.Delete(entry.Path);
                retry = true;
            }
        }
        if (retry) await ExportAsync(root).ConfigureAwait(false);
    }

    /// <summary>
    /// Rewrites the playlist files: one version per playlist, replaced through a hidden <c>.tmp</c> file; files of playlists
    /// that no longer exist are deleted.
    /// </summary>
    /// <param name="collectionRoot">
    /// Absolute path of <c>Music/PocketMusic</c>.
    /// </param>
    /// <returns>
    /// The number of files written.
    /// </returns>
    public Task<int> ExportAsync(string collectionRoot) => RunExportAsync(collectionRoot, null);

    internal Task<int> RefreshManagedAsync(string collectionRoot, IReadOnlyList<long> tracks) =>
        RunExportAsync(collectionRoot, tracks.ToHashSet());

    private async Task<int> RunExportAsync(string collectionRoot, IReadOnlySet<long>? changedTracks)
    {
        await _exports.WaitAsync().ConfigureAwait(false);
        try { return await ExportAsync(collectionRoot, changedTracks).ConfigureAwait(false); }
        finally { _exports.Release(); }
    }

    private async Task<int> ExportAsync(string collectionRoot, IReadOnlySet<long>? changedTracks)
    {
        var files = CollectionFileSystem.Of(_files, collectionRoot);
        var directory = Path.Combine(collectionRoot, FolderName);
        var exported = (await ReadNamesAsync().ConfigureAwait(false)).Where(e => ManagedPath(e.File)).ToList();
        var byId = exported.Where(e => e.Id is not null).ToDictionary(e => e.Id!.Value, e => e.File);
        var playlists = await _database.ReadAsync(connection => ReadPlaylists(connection, directory, changedTracks, byId)).ConfigureAwait(false);
        var previous = exported.Select(e => e.File).ToList();
        if (previous.Count == 0 && (changedTracks is not null || playlists.Count == 0))
        {
            return 0;
        }

        // A refresh rewrites the file each playlist was exported to, found by its ID: a rename or a new playlist with the same
        // name since the last export does not move the content to another file. Names saved before IDs were kept are matched
        // by the recomputed name, as before.
        var legacy = byId.Count == 0;
        files.CreateDirectory(directory);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The files other playlists still have: such a name is free only once its playlist is written under another one.
        var held = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (changedTracks is null)
            foreach (var playlist in playlists)
                if (byId.TryGetValue(playlist.Id, out var file)) held[file] = playlist.Id;

        // Every name is chosen from one listing made before the first file is written: storage that does not answer ends the export
        // here, with the files and their list as they were. What no export has written is the owner's, except a file with the
        // very text of this playlist: that is its export from before a reinstall.
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (changedTracks is null)
            foreach (var folder in playlists.Select(p => Path.Combine(directory, p.Folder)).Append(directory).Distinct().Where(files.DirectoryExists))
                found.UnionWith(files.List(folder).Select(e => Path.GetRelativePath(directory, e.Path)));
        var written = 0;
        var failed = false;
        var present = new List<(long? Id, string File)>();
        foreach (var playlist in playlists)
        {
            bool IsTaken(string file) => used.Contains(file) || changedTracks is null
                && (held.TryGetValue(file, out var holder) ? holder != playlist.Id
                    : !IsKnown(file) && found.Contains(file) && !HasText(Path.Combine(directory, file), playlist.Content!));
            bool IsKnown(string file) => previous.Contains(file, StringComparer.OrdinalIgnoreCase);
            var filename = UniqueName(playlist.Name, name => IsTaken(Path.Combine(playlist.Folder, name + ".m3u8")));
            filename = Path.Combine(playlist.Folder, filename + ".m3u8");
            used.Add(filename);
            void Record()
            {
                written++;
                present.Add((playlist.Id, filename));
                if (byId.TryGetValue(playlist.Id, out var earlier) && !string.Equals(earlier, filename, StringComparison.OrdinalIgnoreCase)) held.Remove(earlier);
            }

            if (changedTracks is not null)
            {
                if (playlist.Content is null) continue;
                if (!legacy) filename = byId.GetValueOrDefault(playlist.Id) ?? "";
                if (!IsKnown(filename)) continue;
            }

            if (changedTracks is null && !IsKnown(filename) && found.Contains(filename))
            {
                // Nothing to write: the file says the same already.
                Record();
                continue;
            }

            var name = filename[..^".m3u8".Length];
            var final = Path.Combine(directory, name + ".m3u8");
            var parent = Path.GetDirectoryName(final)!;
            var temporary = Path.Combine(parent, "." + Path.GetFileName(name) + ".m3u8.tmp");
            var verified = false;
            try
            {
                if (parent != directory) files.CreateDirectory(parent);
                Write(files, temporary, playlist.Content!);
                verified = true;
                if (IsKnown(filename)) files.Replace(temporary, final);
                else files.Move(temporary, final);
                Record();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "The playlist file {Name} could not be written.", name);
                try
                {
                    if (!verified) files.Delete(temporary);
                }
                catch (Exception deleteFailure) when (deleteFailure is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(deleteFailure, "{Path} could not be deleted.", temporary);
                }
                if (changedTracks is not null) throw;

                // The playlist keeps its earlier file, also under its earlier name.
                failed = true;
                if (byId.TryGetValue(playlist.Id, out var earlier)) present.Add((playlist.Id, earlier));
                else if (IsKnown(filename)) present.Add((playlist.Id, filename));
            }
        }

        if (changedTracks is not null) return written;

        // Only files of playlists that no longer exist, or are written under another name by now, go.
        var leftovers = new List<(long? Id, string File)>();
        foreach (var (id, old) in exported.Where(o => !present.Any(e => string.Equals(e.File, o.File, StringComparison.OrdinalIgnoreCase))))
        {
            if (failed && id is null)
            {
                // Without IDs nobody knows which playlist it was written for.
                leftovers.Add((null, old));
                continue;
            }

            try
            {
                files.Delete(Path.Combine(directory, old));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // It stays known as an exported file, so the next export removes it.
                _logger.LogWarning(exception, $"The earlier playlist file {old} could not be deleted.");
                leftovers.Add((null, old));
            }
        }

        foreach (var folder in previous.Select(Path.GetDirectoryName).Distinct())
            if (!string.IsNullOrEmpty(folder)) files.DeleteDirectoryIfEmpty(Path.Combine(directory, folder));

        await _state.SetAsync(NamesKey, string.Join('\n', present.Concat(leftovers)
            .Select(e => e.Id is { } id ? id.ToString(CultureInfo.InvariantCulture) + "\t" + e.File : e.File))).ConfigureAwait(false);
        return written;
    }

    /// <summary>
    /// Replaces every character that a file name cannot hold with <c>_</c>.
    /// </summary>
    /// <param name="name">
    /// Name of a playlist.
    /// </param>
    /// <returns>
    /// A name usable as the stem of a file name; never empty.
    /// </returns>
    public static string SafeFileName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(ch < ' ' || "\\/:*?\"<>|".Contains(ch) ? '_' : ch);
        }

        var result = builder.ToString().Trim().TrimEnd('.');

        // Cut only between whole signs: an emoji can be many characters.
        var end = 0;
        var bytes = 0;
        for (var signs = StringInfo.GetTextElementEnumerator(result); signs.MoveNext();)
        {
            var sign = signs.GetTextElement();
            bytes += Encoding.UTF8.GetByteCount(sign);
            if (end + sign.Length > MaxNameLength || bytes > MaxNameBytes) break;
            end += sign.Length;
        }

        result = result[..end].TrimEnd();
        if (result.StartsWith('.'))
        {
            // A name with a leading dot is hidden from every other player.
            result = "_" + result[1..];
        }

        return result.Length == 0 ? "Playlist" : result;
    }

    private static string UniqueName(string playlistName, Func<string, bool> isTaken)
    {
        var stem = SafeFileName(playlistName);
        var name = stem;
        for (var n = 2; isTaken(name); n++)
        {
            name = stem + " (" + n.ToString(CultureInfo.InvariantCulture) + ")";
        }

        return name;
    }

    private static void Write(IPublishFileSystem files, string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        // What a stopped export left under this name goes first; the file is always a new one.
        files.Delete(path);
        using (var stream = files.OpenNew(path))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        if (files.ComputeSha256(path) != HashOf(bytes))
            throw new IOException("The playlist did not pass verification.");
    }

    // An empty list says nothing about who wrote it, and a file that cannot be read now is not taken for ours.
    private bool HasText(string path, string content)
    {
        if (content == Header) return false;
        try { return _files.ComputeSha256(path) == HashOf(Encoding.UTF8.GetBytes(content)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string HashOf(byte[] bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    // Each line is "<playlist ID>\t<file name>"; a line without an ID was saved by an earlier version.
    private async Task<List<(long? Id, string File)>> ReadNamesAsync()
    {
        var json = await _state.GetAsync(NamesKey).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        return [.. json.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var tab = line.IndexOf('\t');
            return tab > 0 && long.TryParse(line.AsSpan(0, tab), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? ((long?)id, line[(tab + 1)..])
                : (null, line);
        })];
    }

    private static bool ManagedPath(string name)
    {
        var parts = name.Split('/');
        return parts.Length <= 2 && parts.All(p => p is not ("" or "." or "..") && !p.Contains('\\'))
            && name.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Export(long Id, string Name, string Folder, string? Content);

    private List<Export> ReadPlaylists(Microsoft.Data.Sqlite.SqliteConnection connection, string directory,
        IReadOnlySet<long>? changedTracks, Dictionary<long, string> previous)
    {
        var tables = TableClasses.ListTables(connection);
        if (!tables.Contains("playlist") || !tables.Contains("playlist_item")) return [];

        var result = new List<Export>();
        var affected = changedTracks is null ? null : connection.Query("SELECT playlist_id,track_id FROM playlist_item WHERE track_id IS NOT NULL",
            row => (Playlist: row.GetInt64(0), Track: row.GetInt64(1)))
            .Where(item => changedTracks.Contains(item.Track)).Select(item => item.Playlist).ToHashSet();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = connection.Query("SELECT id,name FROM playlist_folder ORDER BY id", r => (Id: r.GetInt64(0), Name: r.GetString(1)))
            .ToDictionary(f => f.Id, f => UniqueName(f.Name, name => !used.Add(name)));
        var playlists = connection.Query("SELECT id,name,folder_id,kind,rules_json FROM playlist WHERE kind <> 'generated' ORDER BY id",
            r => (Id: r.GetInt64(0), Name: r.GetString(1), Folder: r.GetInt64OrNull(2), Kind: r.GetString(3), Rules: r.GetStringOrNull(4)));
        foreach (var playlist in playlists)
        {
            var folder = playlist.Folder is long id ? folders[id] : "";
            var from = "(SELECT track_id,pos FROM playlist_item WHERE playlist_id=@id)";
            (string, object?)[] args = [("@id", playlist.Id)];
            if (playlist.Kind == "smart")
            {
                // Fail closed on unknown versions, invalid fields and any dependency on private data.
                if (SmartRules.Parse(playlist.Rules) is not { UsesHistory: false } rules) continue;
                var selection = SmartRuleCompiler.Compile(connection, rules, _clock, missingFiles: true);
                from = selection.Entries;
                args = selection.Parameters;
            }
            else if (affected is not null && !affected.Contains(playlist.Id))
            {
                result.Add(new(playlist.Id, playlist.Name, folder, null));
                continue;
            }

            var parent = Path.Combine(directory, folder);
            if (changedTracks != null && previous.TryGetValue(playlist.Id, out var old))
                parent = Path.GetDirectoryName(Path.Combine(directory, old))!;
            var items = connection.Query(
                $"""
                SELECT (SELECT group_concat(name, ', ') FROM (
                    SELECT a.name FROM {Library.Indexing.JointCredits.WrittenCredits(connection)} ra JOIN artist a ON a.id=ra.artist_id
                    WHERE ra.role='primary' AND ra.recording_id=t.recording_id ORDER BY ra.position)),
                    f.path, COALESCE(f.duration_ms, r.duration_ms), COALESCE(t.title_override, r.title), f.publish_state
                FROM {from} pi
                JOIN track t ON t.id = pi.track_id
                JOIN recording r ON r.id = t.recording_id
                JOIN file f ON f.id = (
                    SELECT f2.id FROM track_file tf2 JOIN file f2 ON f2.id = tf2.file_id
                    WHERE tf2.track_id = t.id AND f2.publish_state IN ('published', 'missing')
                    ORDER BY f2.publish_state = 'published' DESC, tf2.is_primary DESC, f2.id
                    LIMIT 1)
                WHERE t.state = 'active'
                ORDER BY pi.pos
                """,
                r => (Artist: r.GetStringOrNull(0), Path: KnownPath(r.GetString(1), r.GetString(4)), Duration: r.GetInt64OrNull(2), Title: r.GetString(3)),
                args);
            var content = new StringBuilder(Header);
            foreach (var item in items)
            {
                var seconds = item.Duration is { } ms ? (long)Math.Round(ms / 1000.0) : -1;
                var label = item.Artist is { } artist ? artist + " - " + item.Title : item.Title;
                content.Append("#EXTINF:").Append(seconds.ToString(CultureInfo.InvariantCulture)).Append(',').Append(OneLine(label)).Append('\n');
                content.Append(Path.GetRelativePath(parent, item.Path).Replace('\\', '/')).Append('\n');
            }

            result.Add(new(playlist.Id, playlist.Name, folder, content.ToString()));
        }

        return result;
    }

    // A track whose file is not on the phone (still being found after a restore, or gone) keeps its line with the last known path:
    // a playlist file is never rewritten shorter because files are temporarily missing. A row moved aside by a restore
    // (path + ".missing-<id>") is written with its original path.
    private static string KnownPath(string path, string state)
    {
        if (state != "missing")
            return path;
        var marker = path.LastIndexOf(".missing-", StringComparison.Ordinal);
        return marker > 0 && path.AsSpan(marker + ".missing-".Length) is { Length: > 0 } id && id.IndexOfAnyExceptInRange('0', '9') < 0
            ? path[..marker]
            : path;
    }

    private static string OneLine(string text)
    {
        return text.Replace('\r', ' ').Replace('\n', ' ');
    }
}
