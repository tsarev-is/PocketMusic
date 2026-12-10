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
    public async Task<int> ExportAsync(string collectionRoot)
    {
        var directory = Path.Combine(collectionRoot, FolderName);
        var playlists = await _database.ReadAsync(connection => ReadPlaylists(connection, directory)).ConfigureAwait(false);
        var previous = await ReadNamesAsync().ConfigureAwait(false);
        if (playlists.Count == 0 && previous.Count == 0)
        {
            return 0;
        }

        _files.CreateDirectory(directory);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var written = new List<string>();
        var expected = new List<string>();
        foreach (var playlist in playlists)
        {
            var name = UniqueName(playlist.Name, used);
            expected.Add(name + ".m3u8");
            var final = Path.Combine(directory, name + ".m3u8");
            var temporary = Path.Combine(directory, "." + name + ".m3u8.tmp");
            var verified = false;
            try
            {
                Write(temporary, playlist.Content);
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
            }
        }

        // Only files of playlists that no longer exist go: a playlist whose rewrite failed keeps its earlier file.
        foreach (var old in previous.Where(n => !expected.Contains(n, StringComparer.OrdinalIgnoreCase)))
        {
            var path = Path.Combine(directory, old);
            if (Path.GetFileName(path) == old && old.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                _files.Delete(path);
            }
        }

        var present = expected.Where(n => written.Contains(n, StringComparer.OrdinalIgnoreCase) || previous.Contains(n, StringComparer.OrdinalIgnoreCase));
        await _state.SetAsync(NamesKey, string.Join('\n', present)).ConfigureAwait(false);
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

    private async Task<List<string>> ReadNamesAsync()
    {
        var json = await _state.GetAsync(NamesKey).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        return [.. json.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
    }

    private static List<(string Name, string Content)> ReadPlaylists(Microsoft.Data.Sqlite.SqliteConnection connection, string directory)
    {
        var tables = TableClasses.ListTables(connection);
        if (!tables.Contains("playlist") || !tables.Contains("playlist_item"))
        {
            return [];
        }

        var result = new List<(string, string)>();
        var playlists = connection.Query("SELECT id, name FROM playlist WHERE kind <> 'generated' ORDER BY id", r => (Id: r.GetInt64(0), Name: r.GetString(1)));
        foreach (var playlist in playlists)
        {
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

            result.Add((playlist.Name, content.ToString()));
        }

        return result;
    }

    private static string OneLine(string text)
    {
        return text.Replace('\r', ' ').Replace('\n', ' ');
    }
}
