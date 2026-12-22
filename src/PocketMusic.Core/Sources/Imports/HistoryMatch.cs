using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Resources;

namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// How a pair from an export sits against the collection.
/// </summary>
public enum MatchBand
{
    /// <summary>
    /// Sure, and clear of the next candidate.
    /// </summary>
    Found,

    /// <summary>
    /// Close enough to ask, not sure enough to take.
    /// </summary>
    Review,

    /// <summary>
    /// Not in the collection.
    /// </summary>
    Missing,
}

/// <summary>
/// One artist and title from the export, matched once however often it occurs.
/// </summary>
public sealed class PlannedPair
{
    /// <summary>
    /// Creates a pair.
    /// </summary>
    /// <param name="key">
    /// The normalised identity.
    /// </param>
    /// <param name="artist">
    /// The artist as written in the export.
    /// </param>
    /// <param name="title">
    /// The title as written in the export.
    /// </param>
    /// <param name="album">
    /// The album.
    /// </param>
    /// <param name="videoId">
    /// A YouTube video id.
    /// </param>
    /// <param name="band">
    /// The match before the owner answers.
    /// </param>
    /// <param name="trackId">
    /// The collection track, when there is a candidate.
    /// </param>
    /// <param name="recordingId">
    /// The recording of that track.
    /// </param>
    /// <param name="durationMs">
    /// The duration of that track.
    /// </param>
    /// <param name="candidate">
    /// How the candidate is shown («Исполнитель - Название»).
    /// </param>
    /// <param name="collectionAlbum">
    /// The album of the collection track, when there is a candidate.
    /// </param>
    public PlannedPair(string key, string artist, string title, string? album, string? videoId, MatchBand band, long? trackId, long? recordingId, long? durationMs, string candidate, string? collectionAlbum = null)
    {
        Key = key;
        Artist = artist;
        Title = title;
        Album = album;
        VideoId = videoId;
        Band = band;
        TrackId = trackId;
        RecordingId = recordingId;
        DurationMs = durationMs;
        Candidate = candidate;
        CollectionAlbum = collectionAlbum;
    }

    /// <summary>
    /// A copy that does not share the owner's answer.
    /// </summary>
    /// <returns>
    /// The copy, including the answer at this moment.
    /// </returns>
    public PlannedPair Copy()
    {
        var copy = new PlannedPair(Key, Artist, Title, Album, VideoId, Band, TrackId, RecordingId, DurationMs, Candidate, CollectionAlbum);
        copy.ExportDurationMs = ExportDurationMs;
        copy.Answer = Answer;
        return copy;
    }

    /// <summary>
    /// Gets the identity used for answers and for «Желаемое».
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Gets the artist.
    /// </summary>
    public string Artist { get; }

    /// <summary>
    /// Gets the title.
    /// </summary>
    public string Title { get; }

    /// <summary>
    /// Gets the album.
    /// </summary>
    public string? Album { get; }

    /// <summary>
    /// Gets the video id.
    /// </summary>
    public string? VideoId { get; }

    /// <summary>
    /// Gets the match before the owner answers.
    /// </summary>
    public MatchBand Band { get; }

    /// <summary>
    /// Gets the candidate track.
    /// </summary>
    public long? TrackId { get; }

    /// <summary>
    /// Gets the candidate recording.
    /// </summary>
    public long? RecordingId { get; }

    /// <summary>
    /// Gets the candidate duration.
    /// </summary>
    public long? DurationMs { get; }

    /// <summary>
    /// The duration supplied by the export, even when there is no local match.
    /// </summary>
    internal long? ExportDurationMs { get; set; }

    /// <summary>
    /// Gets the candidate label.
    /// </summary>
    public string Candidate { get; }

    /// <summary>
    /// Gets the album of the collection track, when there is a candidate.
    /// </summary>
    public string? CollectionAlbum { get; }

    /// <summary>
    /// Gets the owner's answer: <see langword="true"/> for «Это он», <see langword="false"/> for «Не он», unset when they have not looked.
    /// </summary>
    public bool? Answer { get; set; }

    /// <summary>
    /// Gets the band the preview shows. An answer moves a review into found or missing.
    /// </summary>
    public MatchBand Shown => Answer switch
    {
        true => MatchBand.Found,
        false => MatchBand.Missing,
        _ => Band,
    };

    /// <summary>
    /// Gets the band apply uses. A review nobody answered counts as missing.
    /// </summary>
    public MatchBand Applied => Shown == MatchBand.Review ? MatchBand.Missing : Shown;
}

/// <summary>
/// The numbers the preview shows.
/// </summary>
/// <param name="Playlists">
/// Playlists in the export.
/// </param>
/// <param name="Found">
/// Pairs that will be taken as found.
/// </param>
/// <param name="Review">
/// Pairs still waiting in «Проверьте».
/// </param>
/// <param name="Missing">
/// Pairs that are not in the collection, not counting the ones still in «Проверьте».
/// </param>
/// <param name="Listens">
/// Listens in the export.
/// </param>
/// <param name="Loved">
/// Loved tracks in the export.
/// </param>
/// <param name="Unrecognized">
/// Lines that were not read.
/// </param>
/// <param name="AlreadyListens">
/// Listens that are already stored.
/// </param>
/// <param name="EverythingAlready">
/// Nothing new would be written.
/// </param>
/// <param name="Empty">
/// The export has no playlists, no loved tracks and no listens.
/// </param>
public sealed record PreviewNumbers(
    int Playlists,
    int Found,
    int Review,
    int Missing,
    int Listens,
    int Loved,
    int Unrecognized,
    int AlreadyListens,
    bool EverythingAlready,
    bool Empty,
    int AlreadyPlaylists = 0);

/// <summary>
/// Matches an export to the collection on the phone. Stage 1 of the matching, with «проверьте» from 0.70 up to the automatic threshold.
/// </summary>
public static class HistoryMatcher
{
    /// <summary>
    /// Below this a candidate is not offered.
    /// </summary>
    public const double ReviewThreshold = 0.70;

    /// <summary>
    /// Runs before each pair is considered. Tests cancel the operation from here.
    /// </summary>
    internal static Action? BeforeConsider { get; set; }

    /// <summary>
    /// Matches every distinct pair in the export.
    /// </summary>
    /// <param name="export">
    /// The parsed export.
    /// </param>
    /// <param name="connection">
    /// The library.
    /// </param>
    /// <returns>
    /// The pairs, in first-seen order.
    /// </returns>
    public static IReadOnlyList<PlannedPair> Match(ParsedExport export, SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        var library = Load(connection);
        var choices = LoadChoices(connection);
        var byVideo = new Dictionary<string, LibraryTrack>(StringComparer.Ordinal);
        var byFile = new Dictionary<string, List<LibraryTrack>>(StringComparer.Ordinal);
        var byTitle = library.ToLookup(track => track.TitleNorm, StringComparer.Ordinal);
        var byToken = new Dictionary<string, List<LibraryTrack>>(StringComparer.Ordinal);
        foreach (var track in library)
        {
            foreach (var id in track.VideoIds)
            {
                byVideo.TryAdd(id, track);
            }

            foreach (var file in track.Paths)
            {
                var name = FileName(file);
                if (!byFile.TryGetValue(name, out var same))
                {
                    same = [];
                    byFile[name] = same;
                }

                same.Add(track);
            }

            foreach (var token in Tokens(track.Title).Concat(track.Artists.SelectMany(artist => Tokens(TranslitKey.Compute(artist)))))
            {
                if (!byToken.TryGetValue(token, out var list))
                {
                    list = [];
                    byToken[token] = list;
                }

                if (list.Count == 0 || !ReferenceEquals(list[^1], track))
                {
                    list.Add(track);
                }
            }
        }

        var pairs = new List<PlannedPair>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Consider(string artist, string title, string? album, string? videoId, string? path, long? duration)
        {
            BeforeConsider?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            var key = Key(artist, title, videoId, path);
            if (!seen.Add(key))
            {
                return;
            }

            var pair = MatchOne(key, artist, title, album, videoId, path, duration, library, byVideo, byFile, byTitle, byToken, choices);
            pair.ExportDurationMs = duration;
            pairs.Add(pair);
        }

        foreach (var playlist in export.Playlists)
        {
            foreach (var track in playlist.Tracks)
            {
                Consider(track.Artist, track.Title, track.Album, track.VideoId, track.Path, track.DurationMs);
            }
        }

        foreach (var track in export.Loved)
        {
            Consider(track.Artist, track.Title, track.Album, track.VideoId, track.Path, track.DurationMs);
        }

        foreach (var listen in export.Listens)
        {
                Consider(listen.Artist, listen.Title, listen.Album, listen.VideoId, null, listen.DurationMs);
        }

        return pairs;
    }

    /// <summary>
    /// The identity of a pair. A video with no title is keyed by the video id.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="videoId">
    /// The video id.
    /// </param>
    /// <returns>
    /// The key.
    /// </returns>
    public static string Key(string artist, string title, string? videoId, string? path = null)
    {
        if (path is { Length: > 0 } && string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(videoId))
        {
            return "path\n" + path.Replace('\\', '/');
        }

        var core = string.IsNullOrWhiteSpace(title) && videoId is { Length: > 0 }
            ? "video\n" + videoId
            : TextNormalizer.Normalize(artist) + "\n" + TextNormalizer.Normalize(title);
        if (!string.IsNullOrWhiteSpace(title) && videoId is { Length: > 0 })
        {
            core += "\nvideo:" + videoId;
        }

        if (path is { Length: > 0 })
        {
            core += "\npath:" + path.Replace('\\', '/');
        }

        return core;
    }

    private static PlannedPair MatchOne(
        string key,
        string artist,
        string title,
        string? album,
        string? videoId,
        string? path,
        long? duration,
        IReadOnlyList<LibraryTrack> library,
        Dictionary<string, LibraryTrack> byVideo,
        Dictionary<string, List<LibraryTrack>> byFile,
        ILookup<string, LibraryTrack> byTitle,
        Dictionary<string, List<LibraryTrack>> byToken,
        Dictionary<string, (long? Track, bool Accepted)> choices)
    {
        if (videoId is { Length: > 0 } && byVideo.TryGetValue(videoId, out var byId))
        {
            return Found(key, artist, title, album, videoId, byId);
        }

        if (path is { Length: > 0 } && byFile.TryGetValue(FileName(path), out var named))
        {
            var located = named.FirstOrDefault(track => track.Paths.Any(file => PathMatches(file, path)));
            if (located is not null)
            {
                return Found(key, artist, title, album, videoId, located);
            }
        }

        var known = choices.TryGetValue(key, out var choice);
        if (known && choice.Accepted && choice.Track is long chosenId && library.FirstOrDefault(track => track.TrackId == chosenId) is { } chosen)
        {
            return Found(key, artist, title, album, videoId, chosen);
        }

        var query = new MatchQuery(title.Length == 0 ? videoId ?? "" : title, artist.Length == 0 ? [] : [artist], duration);
        ScoredCandidate<LibraryTrack> Score(LibraryTrack track) =>
            RecordingMatcher.Score(query, new MatchCandidate<LibraryTrack>(track, track.Title, track.Artists, track.DurationMs, track.VersionComment));
        bool IsRejected(LibraryTrack track) => known && !choice.Accepted && track.TrackId == choice.Track;

        // The one track with this very name needs no comparison with every track that shares a word with it.
        var exact = byTitle[TextNormalizer.Normalize(title)]
            .Where(track => !IsRejected(track) && IsExact(artist, album, duration, track) && Score(track).Identity > 0).Take(2).ToList();
        if (exact.Count == 1)
        {
            return Found(key, artist, title, album, videoId, exact[0]);
        }

        var candidates = new HashSet<LibraryTrack>(ReferenceEqualityComparer.Instance);
        foreach (var token in Tokens(title).Concat(Tokens(TranslitKey.Compute(artist))))
        {
            if (byToken.TryGetValue(token, out var list))
            {
                candidates.UnionWith(list);
            }
        }

        if (candidates.Count == 0 && library.Count <= 500)
        {
            candidates.UnionWith(library);
        }

        // Two copies of «Go» are a question for the owner, though a word this short is in no index.
        candidates.UnionWith(byTitle[TextNormalizer.Normalize(title)]);

        var scored = candidates.Where(track => !IsRejected(track))
            .Select(Score)
            .Where(score => score.Identity > 0)
            .OrderByDescending(score => score.Identity)
            .ToList();

        if (scored.Count == 0 || scored[0].Identity < ReviewThreshold)
        {
            return new PlannedPair(key, artist, DisplayTitle(title, videoId), album, videoId, MatchBand.Missing, null, null, null, "");
        }

        var best = scored[0];
        var gap = scored.Count == 1 ? 1.0 : Math.Round(best.Identity - scored[1].Identity, 6);
        var band = best.Identity >= RecordingMatcher.AcceptThreshold && gap >= RecordingMatcher.MinGap ? MatchBand.Found : MatchBand.Review;
        var label = best.Item.Artists.FirstOrDefault() is { Length: > 0 } name ? name + " · " + best.Item.Title : best.Item.Title;
        return new PlannedPair(key, artist, DisplayTitle(title, videoId), album, videoId, band, best.Item.TrackId, best.Item.RecordingId, best.Item.DurationMs, label, best.Item.Album);
    }

    private static PlannedPair Found(string key, string artist, string title, string? album, string? videoId, LibraryTrack track)
    {
        var label = track.Artists.FirstOrDefault() is { Length: > 0 } name ? name + " · " + track.Title : track.Title;
        return new PlannedPair(key, artist.Length == 0 ? track.Artists.FirstOrDefault() ?? "" : artist,
            title.Length == 0 ? track.Title : title, album ?? track.Album, videoId, MatchBand.Found,
            track.TrackId, track.RecordingId, track.DurationMs, label, track.Album);
    }

    private static string DisplayTitle(string title, string? videoId)
    {
        if (title.Length > 0)
        {
            return title;
        }

        return videoId is { Length: > 0 } ? CoreText.Format(CoreStrings.Tracks_YouTubeVideo, videoId) : "";
    }

    private static bool PathMatches(string? filePath, string playlistPath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var file = filePath.Replace('\\', '/');
        var wanted = playlistPath.Replace('\\', '/').TrimStart('/');
        return file.EndsWith("/" + wanted, StringComparison.Ordinal) || file.Equals(wanted, StringComparison.Ordinal);
    }

    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static IEnumerable<string> Tokens(string text)
    {
        return TextNormalizer.Words(TextNormalizer.Normalize(text)).Where(word => word.Length >= 3);
    }

    private static List<LibraryTrack> Load(SqliteConnection connection)
    {
        var rows = connection.Query(
            """
            SELECT t.id, t.recording_id, COALESCE(t.title_override, rec.title), a.id, a.name, a.sort_name,
                   COALESCE(f.duration_ms, rec.duration_ms), f.path, p.source_id, p.url, rec.version, rel.title
            FROM track t
            JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN recording_credit ra ON ra.recording_id = rec.id
            LEFT JOIN artist a ON a.id = ra.artist_id
            LEFT JOIN track_file tf ON tf.track_id = t.id
            LEFT JOIN file f ON f.id = tf.file_id
            LEFT JOIN provenance p ON p.file_id = f.id
            LEFT JOIN release rel ON rel.id = t.release_id
            WHERE t.state = 'active'
            """,
            reader => (
                Track: reader.GetInt64(0),
                Recording: reader.GetInt64(1),
                Title: reader.GetString(2),
                ArtistId: reader.GetInt64OrNull(3),
                Artist: reader.GetStringOrNull(4),
                Sort: reader.GetStringOrNull(5),
                Duration: reader.GetInt64OrNull(6),
                Path: reader.GetStringOrNull(7),
                Source: reader.GetStringOrNull(8),
                Url: reader.GetStringOrNull(9),
                Version: reader.GetString(10),
                Album: reader.GetStringOrNull(11)));
        var aliases = AliasNames(connection);
        return rows
            .GroupBy(row => row.Track)
            .Select(group =>
            {
                var first = group.First();
                var artists = new List<string>();
                foreach (var row in group)
                {
                    AddName(artists, row.Artist);
                    if (!string.IsNullOrWhiteSpace(row.Sort) && !string.Equals(row.Sort, row.Artist, StringComparison.Ordinal))
                    {
                        AddName(artists, row.Sort);
                    }

                    if (row.ArtistId is { } artistId && aliases.TryGetValue(artistId, out var extra))
                    {
                        foreach (var name in extra)
                        {
                            AddName(artists, name);
                        }
                    }
                }

                var ids = group.SelectMany(row => VideoIds(row.Source, row.Url)).Distinct(StringComparer.Ordinal).ToList();
                var paths = group.Select(row => row.Path).Where(path => !string.IsNullOrWhiteSpace(path)).Cast<string>().Distinct(StringComparer.Ordinal).ToList();
                var duration = group.Select(row => row.Duration).FirstOrDefault(value => value is > 0) ?? first.Duration;
                var album = group.Select(row => row.Album).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
                return new LibraryTrack(first.Track, first.Recording, first.Title, artists, duration, paths, ids, VersionComment(first.Version), album);
            })
            .ToList();
    }

    internal static Dictionary<long, List<string>> AliasNames(SqliteConnection connection)
    {
        var result = new Dictionary<long, List<string>>();
        List<(long Id, string? Aliases)> rows;
        try
        {
            rows = connection.Query("SELECT rowid, aliases FROM artist_fts", reader => (reader.GetInt64(0), reader.GetStringOrNull(1)));
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return result;
        }

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Aliases))
            {
                continue;
            }

            result[row.Id] = row.Aliases.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        return result;
    }

    private static void AddName(List<string> names, string? name)
    {
        if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name, StringComparer.Ordinal))
        {
            names.Add(name);
        }
    }

    private static IEnumerable<string> VideoIds(string? sourceId, string? url)
    {
        if (JsonExports.VideoId(url) is { } fromUrl)
        {
            yield return fromUrl;
        }

        if (string.IsNullOrWhiteSpace(sourceId))
        {
            yield break;
        }

        var colon = sourceId.LastIndexOf(':');
        if (colon >= 0 && colon < sourceId.Length - 1)
        {
            yield return sourceId[(colon + 1)..];
        }
    }

    private static string? VersionComment(string version) => version switch
    {
        "live" => "live",
        "remix" => "remix",
        "cover" => "cover",
        "instrumental" => "instrumental",
        "karaoke" => "karaoke",
        "sped" => "sped up",
        "acoustic" => "acoustic",
        "remaster" => "remastered",
        _ => null,
    };

    // The title is the same already.
    private static bool IsExact(string artist, string? album, long? duration, LibraryTrack track)
    {
        if (!track.ArtistNorms.Contains(TextNormalizer.Normalize(artist)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(album)
            && track.AlbumNorm is { } own
            && !string.Equals(TextNormalizer.Normalize(album), own, StringComparison.Ordinal))
        {
            return false;
        }

        return duration is not > 0 || track.DurationMs is not > 0 || Math.Abs(duration.Value - track.DurationMs.Value) <= 3000;
    }

    private static Dictionary<string, (long? Track, bool Accepted)> LoadChoices(SqliteConnection connection)
    {
        try
        {
            return connection.Query(
                "SELECT pair_key, track_id, accepted FROM history_choice",
                reader => (Key: reader.GetString(0), Track: reader.GetInt64OrNull(1), Accepted: reader.GetInt64(2) != 0))
                .ToDictionary(row => row.Key, row => (row.Track, row.Accepted), StringComparer.Ordinal);
        }
        catch (SqliteException)
        {
            return new Dictionary<string, (long? Track, bool Accepted)>(StringComparer.Ordinal);
        }
    }

    private sealed record LibraryTrack(
        long TrackId,
        long RecordingId,
        string Title,
        IReadOnlyList<string> Artists,
        long? DurationMs,
        IReadOnlyList<string> Paths,
        IReadOnlyList<string> VideoIds,
        string? VersionComment,
        string? Album)
    {
        // Compared with every row of the export, so they are normalized once.
        public string TitleNorm { get; } = TextNormalizer.Normalize(Title);

        public HashSet<string> ArtistNorms { get; } = Artists.Select(TextNormalizer.Normalize).ToHashSet(StringComparer.Ordinal);

        public string? AlbumNorm { get; } = string.IsNullOrWhiteSpace(Album) ? null : TextNormalizer.Normalize(Album);
    }
}
