using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Resources;

namespace PocketMusic.Core.Sources.Imports;

public enum ExportArchiveKind { Unknown, SpotifyAccount, SpotifyHistory, Takeout, VkArchive }

public sealed record ExportAlbum(string Artist, string Title, string? SourceId);
public sealed record ExportArtist(string Name, string? SourceId);
public sealed record LibraryExport(
    ExportArchiveKind Kind, ExportProblem Problem, string FileHash, bool HasHistory,
    IReadOnlyList<ExportPlaylist> Playlists, IReadOnlyList<ExportTrack> SavedTracks,
    IReadOnlyList<ExportAlbum> Albums, IReadOnlyList<ExportArtist> Artists, int Podcasts = 0)
{
    public VkArchiveReport? Skipped { get; init; }
    public bool Empty => Playlists.Count + SavedTracks.Count + Albums.Count + Artists.Count == 0;
}

/// <summary>
/// Recognizes account exports from their central directory and opens only library entries in library mode.
/// </summary>
public static class ExportArchive
{
    private enum FileKind { Other, SpotifyPlaylist, SpotifyLibrary, SpotifyHistory, ExtendedHistory, TakeoutHistory, TakeoutFolder, PlaylistIndex, Playlist, Songs, Subscriptions }

    private static readonly string[] TakeoutFolders = ["youtube and youtube music", "youtube и youtube music"];
    private static readonly string[] PlaylistFolders = ["playlists", "плейлисты"];
    private static readonly string[] IndexNames = ["playlists.csv", "плейлисты.csv"];
    private static readonly string[] SongFiles = ["music library songs.csv", "песни из фонотеки.csv", "песни из музыкальной библиотеки.csv", "песни музыкальной библиотеки.csv", "песни из библиотеки.csv", "песни в фонотеке.csv", "песни.csv"];
    private static readonly string[] SubscriptionFiles = ["subscriptions.csv", "подписки.csv"];
    private static readonly string[] VideoHeaders = ["video id", "id видео", "идентификатор видео"];
    private static readonly string[] TitleHeaders = ["title", "song title", "playlist title", "playlist title (original)", "playlist name", "name", "название", "название песни", "название плейлиста", "название плейлиста (оригинал)", "название трека"];
    private static readonly string[] ArtistHeaders = ["artist", "artist name", "исполнитель", "имя исполнителя", "название исполнителя"];
    private static readonly string[] AlbumHeaders = ["album", "album title", "название альбома", "альбом"];
    private static readonly string[] PlaylistHeaders = ["playlist id", "id плейлиста", "идентификатор плейлиста"];
    private static readonly string[] DateHeaders = ["playlist video creation timestamp", "video creation timestamp", "дата добавления видео", "дата создания видео в плейлисте", "время добавления видео", "время создания видео в плейлисте", "дата и время добавления видео в плейлист"];
    private static readonly string[] ChannelHeaders = ["channel id", "id канала", "идентификатор канала"];
    private static readonly string[] ChannelTitleHeaders = ["channel title", "channel name", "название канала", "имя канала"];

    public static ExportArchiveKind Recognize(IEnumerable<string> entryNames)
    {
        var kinds = new HashSet<FileKind>();
        var index = false;
        var section = false;
        foreach (var name in entryNames)
        {
            kinds.Add(Classify(name));
            index |= name.Equals("index.html", StringComparison.OrdinalIgnoreCase);
            section |= VkArchive.IsSection(name);
        }
        if (kinds.Contains(FileKind.SpotifyPlaylist) || kinds.Contains(FileKind.SpotifyLibrary) || kinds.Contains(FileKind.SpotifyHistory))
            return ExportArchiveKind.SpotifyAccount;
        if (kinds.Any(kind => kind >= FileKind.TakeoutHistory))
            return ExportArchiveKind.Takeout;
        if (kinds.Contains(FileKind.ExtendedHistory))
            return ExportArchiveKind.SpotifyHistory;
        return index && section ? ExportArchiveKind.VkArchive : ExportArchiveKind.Unknown;
    }

    public static ExportArchiveKind Recognize(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            return Recognize(zip.Entries.Select(entry => entry.FullName));
        }
        catch (InvalidDataException)
        {
            return ExportArchiveKind.Unknown;
        }
    }

    public static async Task<LibraryExport> ReadLibraryAsync(string path, IProgress<ParseProgress>? progress, CancellationToken token)
    {
        var kind = ExportArchiveKind.Unknown;
        if (!Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            return Empty(kind, ExportProblem.Unrecognized);
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            kind = Recognize(zip.Entries.Select(entry => entry.FullName));
            if (kind == ExportArchiveKind.Unknown)
                return Empty(kind, ExportProblem.Unrecognized);
            if (Refused(zip, kind))
                return Empty(kind, ExportProblem.Unsafe);
            file.Position = 0;
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            return (await ReadArchiveEntriesAsync(zip, progress, token).ConfigureAwait(false)) with { FileHash = hash };
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return Empty(kind, ExportProblem.Corrupt);
        }
    }

    internal static bool Refused(ZipArchive zip, ExportArchiveKind kind)
    {
        var limits = ZipLimits.Default;
        var vk = kind == ExportArchiveKind.VkArchive;
        if (zip.Entries.Count > (vk ? VkArchive.DirectoryLimit : limits.MaxEntries))
            return true;
        var pages = 0;
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (vk && VkArchive.UnsafePath(name))
                return true;
            if (vk ? !VkArchive.IsPage(name) : !Allowed(Classify(name), kind))
                continue;
            if (++pages > limits.MaxEntries || entry.IsEncrypted || ZipExtractor.IsUnsafePath(name) ||
                entry.Length > 64L * 1024 * 1024 || (total += entry.Length) > limits.MaxTotalBytes ||
                ZipExtractor.ExceedsRatio(limits, entry.CompressedLength, entry.Length))
                return true;
        }
        return false;
    }

    internal static Task<LibraryExport> ReadArchiveEntriesAsync(ZipArchive archive, IProgress<ParseProgress>? progress,
        CancellationToken token) =>
        ReadEntriesAsync(archive.Entries, entry => entry.FullName,
            entry => new LimitedEntryStream(entry.Open(), entry, ZipLimits.Default), progress, token);

    internal static Task<LibraryExport> ReadEntriesAsync(IEnumerable<(string Name, Func<Stream> Open)> entries,
        IProgress<ParseProgress>? progress, CancellationToken token) =>
        ReadEntriesAsync(entries.ToList(), entry => entry.Name, entry => entry.Open(), progress, token);

    private static async Task<LibraryExport> ReadEntriesAsync<T>(IReadOnlyList<T> entries, Func<T, string> nameOf,
        Func<T, Stream> open, IProgress<ParseProgress>? progress, CancellationToken token)
    {
        var kind = Recognize(entries.Select(nameOf));
        if (kind == ExportArchiveKind.VkArchive)
            return await VkArchive.ReadAsync(entries, nameOf, open, progress, token).ConfigureAwait(false);
        var files = entries.Select(entry => (File: entry, Kind: Classify(nameOf(entry)))).ToList();
        var hasHistory = files.Any(entry => entry.Kind is FileKind.SpotifyHistory or FileKind.ExtendedHistory or FileKind.TakeoutHistory);
        var playlists = new List<ExportPlaylist>();
        var saved = new List<ExportTrack>();
        var albums = new List<ExportAlbum>();
        var artists = new List<ExportArtist>();
        var index = new List<(string Title, string Id)>();
        var builtIn = -1;
        var podcasts = 0;
        var allowed = files.Where(entry => Allowed(entry.Kind, kind)).ToList();
        var done = 0;
        foreach (var entry in allowed)
        {
            token.ThrowIfCancellationRequested();
            await using var stream = open(entry.File);
            if (entry.Kind is FileKind.SpotifyPlaylist or FileKind.SpotifyLibrary)
            {
                LibraryExport result;
                try
                {
                    using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                    if (stream is LimitedEntryStream { BrokeLimit: true })
                        return Empty(kind, ExportProblem.Unsafe);
                    result = ReadSpotify(json.RootElement, token);
                }
                catch (JsonException) when (stream is LimitedEntryStream { BrokeLimit: true })
                {
                    return Empty(kind, ExportProblem.Unsafe);
                }
                playlists.AddRange(result.Playlists);
                saved.AddRange(result.SavedTracks);
                albums.AddRange(result.Albums);
                artists.AddRange(result.Artists);
                podcasts += result.Podcasts;
            }
            else
            {
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory, token).ConfigureAwait(false);
                if (stream is LimitedEntryStream { BrokeLimit: true })
                    return Empty(kind, ExportProblem.Unsafe);
                var rows = ListParsers.ReadRows(ExportEncoding.Decode(memory.ToArray(), preferCp1251: true));
                if (rows.Count > 0)
                {
                    var headers = rows[0];
                    foreach (var row in rows.Skip(1))
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.Kind == FileKind.PlaylistIndex &&
                            Cell(headers, row, TitleHeaders) is { } title && Cell(headers, row, PlaylistHeaders) is { } id)
                            index.Add((title, id));
                        if (entry.Kind == FileKind.Subscriptions && Cell(headers, row, ChannelTitleHeaders) is { } channel)
                            artists.Add(new(channel, Cell(headers, row, ChannelHeaders)));
                        if (entry.Kind == FileKind.Songs && Cell(headers, row, VideoHeaders) is { } video)
                            saved.Add(new(Cell(headers, row, ArtistHeaders) ?? "", Cell(headers, row, TitleHeaders) ?? "",
                                Cell(headers, row, AlbumHeaders), null, video, null));
                    }
                    if (entry.Kind == FileKind.Playlist)
                    {
                        var tracks = rows.Skip(1).Select(row => ReadVideo(headers, row)).OfType<ExportTrack>().ToArray();
                        if (builtIn < 0 && IsLiked(FileTitle(nameOf(entry.File))))
                            builtIn = playlists.Count;
                        playlists.Add(new(PlaylistTitle(nameOf(entry.File)), tracks)
                        {
                            SourceId = rows.Skip(1).Select(row => Cell(headers, row, PlaylistHeaders)).FirstOrDefault(id => id is not null),
                        });
                    }
                }
            }

            progress?.Report(new(++done, allowed.Count));
        }

        if (kind == ExportArchiveKind.Takeout)
        {
            var titles = saved.Where(track => track.VideoId is not null && track.Title.Length > 0)
                .ToLookup(track => track.VideoId, StringComparer.Ordinal);
            // A personal list may bear the name of the built-in one, and its file then has the suffix of the export: «Liked videos-videos.csv».
            if (builtIn < 0)
                builtIn = playlists.FindIndex(list => IsLiked(list.Name));
            // An id belongs to one file: the one a file gives itself goes first, and a title that two files share gives it to neither.
            var used = new HashSet<string>(StringComparer.Ordinal);
            var ids = playlists.Select(list => (list.SourceId ?? index.Find(row => row.Id == list.Name).Id) is { } own && used.Add(own) ? own : null).ToArray();
            var named = playlists.ToLookup(list => list.Name, StringComparer.OrdinalIgnoreCase);
            playlists = playlists.Select((list, i) =>
            {
                var isLiked = i == builtIn;
                var indexed = index.Where(row => string.Equals(row.Title, list.Name, StringComparison.OrdinalIgnoreCase) || row.Id == list.Name ||
                    row.Id == list.SourceId).ToArray();
                return new ExportPlaylist(isLiked ? LikedName : indexed.Length == 1 ? indexed[0].Title : list.Name,
                    list.Tracks.Select(track => titles[track.VideoId].FirstOrDefault() is { } known
                        ? track with { Artist = known.Artist, Title = known.Title, Album = known.Album } : track).ToArray())
                {
                    SourceId = ids[i] ?? (indexed.Length == 1 && named[list.Name].Count() == 1 && used.Add(indexed[0].Id) ? indexed[0].Id : null),
                    Shown = isLiked ? CoreStrings.Imports_LikedVideos : indexed.Length == 1 ? indexed[0].Title : list.Name,
                };
            }).ToList();
        }

        return new(kind, kind == ExportArchiveKind.Unknown ? ExportProblem.Unrecognized : ExportProblem.None,
            "", hasHistory, playlists, saved, albums, artists, podcasts);
    }

    internal static LibraryExport ReadSpotify(JsonElement root, CancellationToken token = default)
    {
        var playlists = new List<ExportPlaylist>();
        var podcasts = 0;
        var lists = Array(root, "playlists");
        if (Field(root, "items").ValueKind == JsonValueKind.Array)
            lists = [root];
        else if (root.ValueKind == JsonValueKind.Array)
            lists = root.EnumerateArray();
        foreach (var list in lists)
        {
            if (String(list, "name", "title") is not { } name)
                continue;
            var tracks = new List<ExportTrack>();
            foreach (var item in Array(list, "items"))
            {
                token.ThrowIfCancellationRequested();
                if (Field(item, "episode").ValueKind == JsonValueKind.Object)
                {
                    podcasts++;
                    continue;
                }
                if (Field(item, "localTrack", "audiobook").ValueKind is JsonValueKind.Object or JsonValueKind.True)
                    continue;
                var track = Field(item, "track");
                if (String(track, "trackUri", "uri")?.StartsWith("spotify:episode:", StringComparison.OrdinalIgnoreCase) == true)
                {
                    podcasts++;
                    continue;
                }
                if (ReadSpotifyTrack(track) is { } kept)
                    tracks.Add(kept with { AddedAt = ExportTime.Parse(String(item, "addedDate", "added_at")) });
            }

            playlists.Add(new(name, tracks));
        }

        var saved = Array(root, "tracks").Select(ReadSpotifyTrack).OfType<ExportTrack>().ToArray();
        var albums = Array(root, "albums").Select(album =>
            (Artist: String(album, "artist", "artistName"), Title: String(album, "album", "albumName", "name", "title"), Id: String(album, "uri", "albumUri")))
            .Where(album => album.Artist is not null && album.Title is not null)
            .Select(album => new ExportAlbum(album.Artist!, album.Title!, album.Id)).ToArray();
        var artists = Array(root, "artists").Select(artist =>
            (Name: String(artist, "name", "artist", "artistName"), Id: String(artist, "uri", "artistUri")))
            .Where(artist => artist.Name is not null).Select(artist => new ExportArtist(artist.Name!, artist.Id)).ToArray();
        return new(ExportArchiveKind.SpotifyAccount, ExportProblem.None, "", false, playlists, saved, albums, artists, podcasts);
    }

    private static ExportTrack? ReadSpotifyTrack(JsonElement track)
    {
        var id = String(track, "trackUri", "uri");
        var artist = String(track, "artistName", "artist");
        var title = String(track, "trackName", "track", "name", "title");
        if (artist is null || title is null || id is not null && !id.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase))
            return null;
        return new(artist, title, String(track, "albumName", "album"), null, null, null) { SourceId = id };
    }

    private static ExportTrack? ReadVideo(string[] headers, string[] row) =>
        Cell(headers, row, VideoHeaders) is { } id && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            ? new("", "", null, null, id, null) { AddedAt = ExportTime.Parse(Cell(headers, row, DateHeaders)) }
            : null;

    private static string? Cell(string[] headers, string[] row, string[] aliases)
    {
        for (var i = 0; i < Math.Min(headers.Length, row.Length); i++)
            if (aliases.Contains(headers[i].Trim().TrimStart('\ufeff').ToLowerInvariant()))
                return string.IsNullOrWhiteSpace(row[i]) ? null : row[i].Trim();
        return null;
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    private static JsonElement Field(JsonElement element, params string[] aliases)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var field in element.EnumerateObject())
                if (field.Value.ValueKind != JsonValueKind.Null && aliases.Contains(field.Name, StringComparer.OrdinalIgnoreCase))
                    return field.Value;
        return default;
    }

    private static string? String(JsonElement element, params string[] aliases) =>
        Field(element, aliases) is { ValueKind: JsonValueKind.String } field && field.GetString()?.Trim() is { Length: > 0 } value ? value : null;

    private static LibraryExport Empty(ExportArchiveKind kind, ExportProblem problem) => new(kind, problem, "", false, [], [], [], []);

    internal static bool IsTakeoutLibraryEntry(string name) => Allowed(Classify(name), ExportArchiveKind.Takeout);

    private static bool Allowed(FileKind file, ExportArchiveKind kind) => kind switch
    {
        ExportArchiveKind.SpotifyAccount => file is FileKind.SpotifyPlaylist or FileKind.SpotifyLibrary,
        ExportArchiveKind.Takeout => file is FileKind.PlaylistIndex or FileKind.Playlist or FileKind.Songs or FileKind.Subscriptions,
        _ => false,
    };

    private static FileKind Classify(string path)
    {
        var parts = path.Replace('\\', '/').ToLowerInvariant().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return FileKind.Other;
        var file = parts[^1];
        if (file.EndsWith(".json", StringComparison.Ordinal))
        {
            if (file == "yourlibrary.json") return FileKind.SpotifyLibrary;
            if (file.StartsWith("playlist", StringComparison.Ordinal)) return FileKind.SpotifyPlaylist;
            if (file.StartsWith("streaming_history", StringComparison.Ordinal)) return FileKind.ExtendedHistory;
            if (file.StartsWith("streaminghistory", StringComparison.Ordinal)) return FileKind.SpotifyHistory;
        }
        var takeout = parts.Any(TakeoutFolders.Contains);
        if (file.StartsWith("watch-history", StringComparison.Ordinal) || file.StartsWith("search-history", StringComparison.Ordinal) ||
            file.StartsWith("история просмотров", StringComparison.Ordinal) || file.StartsWith("история поиска", StringComparison.Ordinal))
            return FileKind.TakeoutHistory;
        if (!takeout)
            return FileKind.Other;
        if (SongFiles.Contains(file)) return FileKind.Songs;
        if (SubscriptionFiles.Contains(file)) return FileKind.Subscriptions;
        if (IndexNames.Contains(file)) return FileKind.PlaylistIndex;
        if (file.EndsWith(".csv", StringComparison.Ordinal) && (parts.SkipLast(1).Any(PlaylistFolders.Contains) || IsLiked(file[..^4])))
            return FileKind.Playlist;
        return FileKind.TakeoutFolder;
    }

    private static string FileTitle(string path) => Path.GetFileNameWithoutExtension(path.Replace('\\', '/'));

    private static string PlaylistTitle(string path)
    {
        var name = FileTitle(path);
        foreach (var suffix in new[] { "-videos", "-видео", " - видео" })
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^suffix.Length].TrimEnd(' ', '-');
                break;
            }
        return name;
    }

    // What the lists transferred by the earlier versions are remembered by, in every language of the app.
    private const string LikedName = "Понравившиеся";

    private static bool IsLiked(string name) =>
        name.Equals("Liked videos", StringComparison.OrdinalIgnoreCase) || name.Equals("Понравившиеся видео", StringComparison.OrdinalIgnoreCase);
}
