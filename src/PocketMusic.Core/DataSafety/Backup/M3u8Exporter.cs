using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// Writes the owner's playlists as M3U8 files into the visible folder <c>Music/PocketMusic/Playlists/</c>, one per playlist,
/// so a collection copied to a PC keeps its playlists. Playlists of kind <c>generated</c> (подборки) are not written. The
/// folder is not read by the scanner and not touched by the reconciliation.
/// </summary>
public sealed class M3u8Exporter
{
    /// <summary>
    /// Folder name under the collection root.
    /// </summary>
    public const string FolderName = "Playlists";

    private const string NamesKey = "backup.m3u8_names";
    private const int MaxNameLength = 100;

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
    public M3u8Exporter(LibraryDatabase database, AppStateStore state, IPublishFileSystem files, ILogger<M3u8Exporter> logger)
    {
        _database = database;
        _state = state;
        _files = files;
        _logger = logger;
    }

    internal async Task RecoverAsync(string root, IReadOnlyList<string> replacements)
    {
        var folder = Path.Combine(root, FolderName);
        if (!_files.DirectoryExists(folder)) return;
        var retry = replacements.Any(path => Path.GetDirectoryName(path) == folder);
        foreach (var entry in _files.List(folder))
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
        var playlists = await _database.ReadAsync(connection => ReadPlaylists(connection, directory, changedTracks)).ConfigureAwait(false);
        var exported = await ReadNamesAsync().ConfigureAwait(false);
        var previous = exported.Select(e => e.File).ToList();
        if (previous.Count == 0 && (changedTracks is not null || playlists.Count == 0))
        {
            return 0;
        }

        // A refresh rewrites the file each playlist was exported to, found by its ID: a rename or a new playlist with the same
        // name since the last export does not move the content to another file. Names saved before IDs were kept are matched
        // by the recomputed name, as before.
        var byId = exported.Where(e => e.Id is not null).ToDictionary(e => e.Id!.Value, e => e.File);
        var legacy = byId.Count == 0;
        _files.CreateDirectory(directory);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var written = new List<string>();
        var expected = new List<(long Id, string File)>();
        foreach (var playlist in playlists)
        {
            var filename = UniqueName(playlist.Name, used) + ".m3u8";
            if (changedTracks is not null)
            {
                if (playlist.Content is null) continue;
                if (!legacy) filename = byId.GetValueOrDefault(playlist.Id) ?? "";
                if (!previous.Contains(filename, StringComparer.OrdinalIgnoreCase)) continue;
            }
            expected.Add((playlist.Id, filename));
            var name = filename[..^".m3u8".Length];
            var final = Path.Combine(directory, name + ".m3u8");
            var temporary = Path.Combine(directory, "." + name + ".m3u8.tmp");
            var verified = false;
            try
            {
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
            var path = Path.Combine(directory, old);
            if (Path.GetFileName(path) == old && old.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                _files.Delete(path);
            }
        }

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

    private static List<(long Id, string Name, string? Content)> ReadPlaylists(Microsoft.Data.Sqlite.SqliteConnection connection, string directory,
        IReadOnlySet<long>? changedTracks)
    {
        var tables = TableClasses.ListTables(connection);
        if (!tables.Contains("playlist") || !tables.Contains("playlist_item"))
        {
            return [];
        }

        var result = new List<(long, string, string?)>();
        var affected = changedTracks is null ? null : connection.Query("SELECT playlist_id,track_id FROM playlist_item WHERE track_id IS NOT NULL",
            row => (Playlist: row.GetInt64(0), Track: row.GetInt64(1)))
            .Where(item => changedTracks.Contains(item.Track)).Select(item => item.Playlist).ToHashSet();
        var playlists = connection.Query("SELECT id, name FROM playlist WHERE kind <> 'generated' ORDER BY id", r => (Id: r.GetInt64(0), Name: r.GetString(1)));
        foreach (var playlist in playlists)
        {
            if (affected is not null && !affected.Contains(playlist.Id))
            {
                result.Add((playlist.Id, playlist.Name, null));
                continue;
            }

            var artists = connection.Query(
                """
                SELECT ra.recording_id, a.name
                FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id
                WHERE ra.role = 'primary' AND ra.recording_id IN (
                    SELECT t.recording_id FROM playlist_item pi JOIN track t ON t.id = pi.track_id WHERE pi.playlist_id = @id)
                ORDER BY ra.recording_id, ra.position
                """,
                r => (Recording: r.GetInt64(0), Name: r.GetString(1)),
                ("@id", playlist.Id))
                .GroupBy(a => a.Recording)
                .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(a => a.Name)));
            var items = connection.Query(
                """
                SELECT t.recording_id, f.path, COALESCE(f.duration_ms, r.duration_ms), COALESCE(t.title_override, r.title)
                FROM playlist_item pi
                JOIN track t ON t.id = pi.track_id
                JOIN recording r ON r.id = t.recording_id
                JOIN v_track_playable_file pf ON pf.track_id = t.id
                JOIN file f ON f.id = pf.file_id
                WHERE pi.playlist_id = @id AND t.state = 'active'
                ORDER BY pi.pos
                """,
                r => (Recording: r.GetInt64(0), Path: r.GetString(1), Duration: r.GetInt64OrNull(2), Title: r.GetString(3)),
                ("@id", playlist.Id));
            var content = new StringBuilder("#EXTM3U\n");
            foreach (var item in items)
            {
                var seconds = item.Duration is { } ms ? (long)Math.Round(ms / 1000.0) : -1;
                var label = artists.TryGetValue(item.Recording, out var artist) ? artist + " - " + item.Title : item.Title;
                content.Append("#EXTINF:").Append(seconds.ToString(CultureInfo.InvariantCulture)).Append(',').Append(OneLine(label)).Append('\n');
                content.Append(Path.GetRelativePath(directory, item.Path).Replace('\\', '/')).Append('\n');
            }

            result.Add((playlist.Id, playlist.Name, content.ToString()));
        }

        return result;
    }

    private static string OneLine(string text)
    {
        return text.Replace('\r', ' ').Replace('\n', ' ');
    }
}
