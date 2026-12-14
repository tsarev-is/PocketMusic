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
    private const int MaxNameLength = 100;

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
        if (!_files.DirectoryExists(folder)) return;
        var retry = replacements.Any(path => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        var entries = _files.List(folder).ToList();
        foreach (var subfolder in entries.Where(e => e.IsDirectory).ToList())
            entries.AddRange(_files.List(subfolder.Path));
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry.Path);
            if (!entry.IsDirectory && name.StartsWith('.') && name.EndsWith(".m3u8.tmp", StringComparison.OrdinalIgnoreCase))
            {
                _files.Delete(entry.Path);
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
        _files.CreateDirectory(directory);
        var used = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var written = new List<string>();
        var expected = new List<(long Id, string File)>();
        foreach (var playlist in playlists)
        {
            if (!used.TryGetValue(playlist.Folder, out var names)) used[playlist.Folder] = names = new(StringComparer.OrdinalIgnoreCase);
            var filename = Path.Combine(playlist.Folder, UniqueName(playlist.Name, names) + ".m3u8");
            if (changedTracks is not null)
            {
                if (playlist.Content is null) continue;
                if (!legacy) filename = byId.GetValueOrDefault(playlist.Id) ?? "";
                if (!previous.Contains(filename, StringComparer.OrdinalIgnoreCase)) continue;
            }
            expected.Add((playlist.Id, filename));
            var name = filename[..^".m3u8".Length];
            var final = Path.Combine(directory, name + ".m3u8");
            var parent = Path.GetDirectoryName(final)!;
            var temporary = Path.Combine(parent, "." + Path.GetFileName(name) + ".m3u8.tmp");
            var verified = false;
            try
            {
                if (parent != directory) _files.CreateDirectory(parent);
                Write(temporary, playlist.Content!);
                verified = true;
                _files.Replace(temporary, final);
                written.Add(name + ".m3u8");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "The playlist file {Name} could not be written.", name);
                try
                {
                    if (!verified) _files.Delete(temporary);
                }
                catch (Exception deleteFailure) when (deleteFailure is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(deleteFailure, "{Path} could not be deleted.", temporary);
                }
                if (changedTracks is not null) throw;
            }
        }

        if (changedTracks is not null) return written.Count;

        // Only files of playlists that no longer exist go: a playlist whose rewrite failed keeps its earlier file.
        foreach (var old in previous.Where(n => !expected.Any(e => string.Equals(e.File, n, StringComparison.OrdinalIgnoreCase))))
        {
            _files.Delete(Path.Combine(directory, old));
        }

        foreach (var folder in previous.Select(Path.GetDirectoryName).Distinct())
            if (!string.IsNullOrEmpty(folder)) _files.DeleteDirectoryIfEmpty(Path.Combine(directory, folder));

        var present = expected.Where(e => written.Contains(e.File, StringComparer.OrdinalIgnoreCase)
            || previous.Contains(e.File, StringComparer.OrdinalIgnoreCase));
        await _state.SetAsync(NamesKey, string.Join('\n',
            present.Select(e => e.Id.ToString(CultureInfo.InvariantCulture) + "\t" + e.File))).ConfigureAwait(false);
        return written.Count;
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
        if (result.Length > MaxNameLength)
        {
            result = result[..MaxNameLength].TrimEnd();
        }

        return result.Length == 0 ? "Playlist" : result;
    }

    private static string UniqueName(string playlistName, HashSet<string> used)
    {
        var stem = SafeFileName(playlistName);
        var name = stem;
        for (var n = 2; !used.Add(name); n++)
        {
            name = stem + " (" + n.ToString(CultureInfo.InvariantCulture) + ")";
        }

        return name;
    }

    private void Write(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        using (var stream = _files.OpenWrite(path))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        if (_files.ComputeSha256(path) != Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)))
            throw new IOException("The playlist did not pass verification.");
    }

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
            .ToDictionary(f => f.Id, f => UniqueName(f.Name, used));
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
            var content = new StringBuilder("#EXTM3U\n");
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
