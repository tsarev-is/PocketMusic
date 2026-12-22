using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// The answer of the YouTube Music search has a form the parser does not know.
/// </summary>
/// <param name="message">
/// What is missing.
/// </param>
public sealed class InnerTubeFormatException(string message) : Exception(message);

/// <summary>
/// Reads the answer of the YouTube Music search (<c>musicResponsiveListItemRenderer</c> rows) into <see cref="RawResult"/>.
/// </summary>
public static partial class InnerTubeSearchParser
{
    /// <summary>
    /// The name of the source in references.
    /// </summary>
    public const string SourceName = "YouTubeMusic";

    private const string ArtistPage = "MUSIC_PAGE_TYPE_ARTIST";
    private const string AlbumPage = "MUSIC_PAGE_TYPE_ALBUM";
    private const string ChannelPage = "MUSIC_PAGE_TYPE_USER_CHANNEL";

    private static readonly HashSet<string> TypeWords = new(StringComparer.OrdinalIgnoreCase)
        { "Song", "Video", "Album", "Single", "EP", "Artist", "Playlist", "Podcast", "Episode", "Profile" };

    /// <summary>
    /// Reads a search answer.
    /// </summary>
    /// <param name="root">
    /// The JSON of the answer.
    /// </param>
    /// <returns>
    /// The results in the order of the answer, without repeats; empty when the answer says nothing was found.
    /// </returns>
    /// <exception cref="InnerTubeFormatException">
    /// The answer has no result container, or rows exist and none can be read.
    /// </exception>
    public static IReadOnlyList<RawResult> Parse(JsonElement root)
    {
        if (!YouTubeAlbums.Properties(root, "tabbedSearchResultsRenderer").Any())
            throw new InnerTubeFormatException("The answer has no tabbedSearchResultsRenderer.");

        var rows = YouTubeAlbums.Properties(root, "musicResponsiveListItemRenderer").ToList();
        var results = new List<RawResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (Row(row) is { } result && seen.Add(result.Kind + result.Ref))
                results.Add(result);
        }

        if (rows.Count > 0 && results.Count == 0)
            throw new InnerTubeFormatException("None of the rows can be read.");
        return results;
    }

    /// <summary>
    /// Reads the duration shown as <c>m:ss</c> or <c>h:mm:ss</c>.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// The milliseconds, or <see langword="null"/> when the text is not a duration.
    /// </returns>
    public static long? Duration(string text)
    {
        if (!DurationText().IsMatch(text)) return null;
        long seconds = 0;
        foreach (var part in text.Split(':'))
            seconds = seconds * 60 + long.Parse(part, CultureInfo.InvariantCulture);
        return seconds * 1000;
    }

    /// <summary>
    /// Reads a count such as «2.4B plays» or «16M views».
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// The number, or <see langword="null"/> when the text is not a count of views or plays.
    /// </returns>
    public static long? Count(string text)
    {
        var match = CountText().Match(text.Trim());
        if (!match.Success || !double.TryParse(match.Groups[1].Value.Replace(",", string.Empty), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return null;
        var multiplier = match.Groups[2].Value.ToUpperInvariant() switch { "K" => 1e3, "M" => 1e6, "B" => 1e9, _ => 1 };
        return (long)Math.Round(number * multiplier);
    }

    private sealed record Run(string Text, string? BrowseId, string? PageType);

    private static RawResult? Row(JsonElement row)
    {
        if (!row.TryGetProperty("flexColumns", out var columnList) || columnList.ValueKind != JsonValueKind.Array)
            return null;
        var columns = columnList.EnumerateArray().Select(Runs).ToList();
        if (columns.Count == 0)
            return null;
        var title = string.Concat(columns[0].Select(r => r.Text)).Trim();
        if (title.Length == 0)
            return null;

        var (rowBrowse, rowPage) = Browse(row.TryGetProperty("navigationEndpoint", out var nav) ? nav : default);
        var videoId = row.TryGetProperty("playlistItemData", out var item) && item.TryGetProperty("videoId", out var id) ? id.GetString()
            : YouTubeAlbums.Properties(row, "videoId").Select(v => v.GetString()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        var videoType = YouTubeAlbums.Properties(row, "musicVideoType").Select(v => v.GetString()).FirstOrDefault(v => !string.IsNullOrEmpty(v));

        var artists = new List<string>();
        string? artistId = null, linkedArtist = null, channelId = null, album = null, albumId = null, typeWord = null;
        long? duration = null, popularity = null;
        int? year = null;
        var channel = false;
        foreach (var segment in Segments(columns.Count > 1 ? columns[1] : []).Concat(columns.Skip(2)))
        {
            var text = string.Concat(segment.Select(r => r.Text)).Trim();
            if (text.Length == 0) continue;
            var linked = segment.Where(r => r.BrowseId is not null).ToList();
            if (linked.Any(r => r.PageType == ArtistPage))
            {
                foreach (var (name, run) in Credits(segment))
                {
                    if (run.BrowseId is not null && run.PageType != ArtistPage)
                        continue;
                    artists.Add(name);
                    if (artistId is null && run.BrowseId is not null)
                        (artistId, linkedArtist) = (run.BrowseId, name);
                }
            }
            else if (linked.Any(r => r.PageType == AlbumPage))
            {
                album = linked.First(r => r.PageType == AlbumPage).Text.Trim();
                albumId = linked.First(r => r.PageType == AlbumPage).BrowseId;
            }
            else if (linked.Any(r => r.PageType == ChannelPage))
            {
                var uploader = linked.First(r => r.PageType == ChannelPage);
                artists.Add(uploader.Text.Trim());
                channelId = uploader.BrowseId;
                channel = true;
            }
            else if (Duration(text) is { } ms)
                duration = ms;
            else if (YearText().IsMatch(text))
                year = int.Parse(text, CultureInfo.InvariantCulture);
            else if (TypeWords.Contains(text))
                typeWord = text;
            else if (Count(text) is { } count)
                popularity = count;
            else if (SkippedText().IsMatch(text))
                continue;
            else if (artists.Count == 0)
            {
                artists.AddRange(text.Split([", ", " & "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (videoType is not null && videoType != "MUSIC_VIDEO_TYPE_ATV") channel = true;
            }
            else if (album is null)
                album = text;
        }

        var thumbnail = Thumbnail(row);
        if (rowPage == AlbumPage && rowBrowse is not null)
        {
            return new RawResult(RawKind.Album, SourceName, rowBrowse, title, artists, null, null, 1.0)
            {
                // The page of an album is opened with the name of its first artist.
                ArtistId = linkedArtist is null || linkedArtist == artists[0] ? artistId : null,
                Year = year,
                ReleaseType = typeWord,
                ThumbnailUrl = thumbnail,
            };
        }

        if (rowPage == ArtistPage && rowBrowse is not null)
            return new RawResult(RawKind.Artist, SourceName, rowBrowse, title, [title], null, null, 1.0) { ArtistId = rowBrowse, ThumbnailUrl = thumbnail };

        if (string.IsNullOrEmpty(videoId))
            return null;

        var topic = artists.Count > 0 && artists.All(a => a.EndsWith(" - Topic", StringComparison.Ordinal));
        if (topic)
            artists = artists.Select(a => a[..^" - Topic".Length].Trim()).ToList();
        var officiality = topic ? 1.0 : videoType switch
        {
            "MUSIC_VIDEO_TYPE_ATV" => 1.0,
            "MUSIC_VIDEO_TYPE_OMV" or "MUSIC_VIDEO_TYPE_OFFICIAL_SOURCE_MUSIC" => 0.8,
            null => string.Equals(typeWord, "Song", StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.2,
            _ => 0.2,
        };
        return new RawResult(RawKind.Track, SourceName, videoId, title, artists, album, duration, officiality)
        {
            AlbumId = albumId,
            ArtistId = artistId,
            SourceArtistName = linkedArtist is null || linkedArtist == artists[0] ? null : linkedArtist,
            ChannelId = channelId,
            Popularity = popularity,
            ThumbnailUrl = thumbnail,
            ArtistIsChannel = !topic && (channel || videoType is not null and not "MUSIC_VIDEO_TYPE_ATV"),
        };
    }

    // The largest picture that the row offers; the address is rewritten to the size a row needs when it is loaded.
    private static string? Thumbnail(JsonElement row)
    {
        if (!row.TryGetProperty("thumbnail", out var thumbnail))
            return null;
        return YouTubeAlbums.Properties(thumbnail, "thumbnails")
            .SelectMany(t => t.ValueKind == JsonValueKind.Array ? t.EnumerateArray() : [])
            .Select(t => t.TryGetProperty("url", out var url) ? url.GetString() : null)
            .LastOrDefault(u => !string.IsNullOrEmpty(u) && u.StartsWith("https://", StringComparison.Ordinal));
    }

    private static List<Run> Runs(JsonElement column)
    {
        var runs = new List<Run>();
        foreach (var run in YouTubeAlbums.Properties(column, "runs").SelectMany(r => r.ValueKind == JsonValueKind.Array ? r.EnumerateArray() : []))
        {
            var text = run.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            var (browse, page) = Browse(run.TryGetProperty("navigationEndpoint", out var nav) ? nav : default);
            runs.Add(new Run(text, browse, page));
        }

        return runs;
    }

    // The names of a credit line in their order. An artist without a page stands among the linked ones as plain text, and so does what joins the
    // names; the spaces around a joining word may be runs of their own.
    private static IEnumerable<(string Name, Run Run)> Credits(List<Run> segment)
    {
        var names = new Stack<(string, Run)>();
        var isNameNext = false;
        for (var i = segment.Count - 1; i >= 0; i--)
        {
            var name = segment[i].Text.Trim();
            if (name.Length == 0)
                continue;
            if (segment[i].BrowseId is null)
            {
                var text = (IsSpace(i - 1) ? " " : "") + segment[i].Text + (IsSpace(i + 1) ? " " : "");
                var bare = Joint().Replace(text, "").Trim();
                // A word with no name right after it joins nothing: it is a name itself («Radiohead, X & Björk»).
                if (bare.Length == 0 && (isNameNext || !NameOrJoint().IsMatch(name)))
                {
                    isNameNext = false;
                    continue;
                }

                name = bare.Length == 0 ? name : bare;
            }

            isNameNext = true;
            names.Push((name, segment[i]));
        }

        return names;

        bool IsSpace(int i) => i >= 0 && i < segment.Count && segment[i].Text.Length > 0 && string.IsNullOrWhiteSpace(segment[i].Text);
    }

    private static (string? BrowseId, string? PageType) Browse(JsonElement navigation)
    {
        if (navigation.ValueKind != JsonValueKind.Object || !navigation.TryGetProperty("browseEndpoint", out var endpoint))
            return (null, null);
        var id = endpoint.TryGetProperty("browseId", out var b) ? b.GetString() : null;
        var page = YouTubeAlbums.Properties(endpoint, "pageType").Select(p => p.GetString()).FirstOrDefault();
        return (id, page);
    }

    private static IEnumerable<List<Run>> Segments(List<Run> runs)
    {
        var segment = new List<Run>();
        foreach (var run in runs)
        {
            if (run.Text.Trim() == "•")
            {
                yield return segment;
                segment = [];
            }
            else
                segment.Add(run);
        }

        yield return segment;
    }

    [GeneratedRegex(@"^\d{1,2}(:\d{2}){1,2}$")]
    private static partial Regex DurationText();

    [GeneratedRegex(@"^(\d[\d.,]*)\s*([KMBkmb])?\s+(?:views|plays)$")]
    private static partial Regex CountText();

    [GeneratedRegex(@"^(19|20)\d{2}$")]
    private static partial Regex YearText();

    [GeneratedRegex(@"\b(subscribers?|monthly audience|songs?|tracks?|likes?)$", RegexOptions.IgnoreCase)]
    private static partial Regex SkippedText();

    // The commas and words between the names of a credit. A word is one of them only with spaces on both sides: «And» may be a name.
    [GeneratedRegex(@"^\s*(?:[,&]\s*)?(?:(?<=\s)(?:feat\.?|ft\.?|featuring|with|and|x)\s+)?|(?:\s+(?:feat\.?|ft\.?|featuring|with|and|x)\s+|\s*[,&]\s*)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex Joint();

    [GeneratedRegex("^(?:with|and|x)$", RegexOptions.IgnoreCase)]
    private static partial Regex NameOrJoint();
}
