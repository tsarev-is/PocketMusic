using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Spotify and Takeout JSON. Extra fields (an IP address, a country, a device) are never copied out of the element.
/// </summary>
internal static class JsonExports
{
    public static async Task<ParsedExport> ReadAsync(Stream stream, string name, long length, IProgress<ParseProgress>? progress, CancellationToken cancellationToken)
    {
        var peeked = await PeekAsync(stream, cancellationToken).ConfigureAwait(false);
        if (peeked.First is not ('[' or '{'))
        {
            return new ParsedExport(ExportKind.Spotify, ExportProblem.Unrecognized);
        }

        var body = new PrefixStream(peeked.Bytes, stream);
        try
        {
            if (peeked.First == '[')
            {
                return await ReadArrayAsync(body, name, length, progress, cancellationToken).ConfigureAwait(false);
            }

            using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            return ReadObject(document.RootElement, name);
        }
        catch (JsonException)
        {
            return new ParsedExport(ExportKind.Spotify, ExportProblem.Corrupt);
        }
    }

    private static async Task<ParsedExport> ReadArrayAsync(Stream stream, string name, long length, IProgress<ParseProgress>? progress, CancellationToken cancellationToken)
    {
        var listens = new List<ExportListen>();
        var playlists = new List<ExportPlaylist>();
        ExportKind? kind = null;
        var sawStructure = false;
        long done = 0;
        long lastReport = 0;
        var pending = new byte[4096];
        var filled = 0;
        long total = 0;
        var state = new JsonReaderState(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
        var started = false;
        var finished = false;
        while (!finished)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (filled == pending.Length)
            {
                Array.Resize(ref pending, pending.Length * 2);
            }

            var read = await stream.ReadAsync(pending.AsMemory(filled, pending.Length - filled), cancellationToken).ConfigureAwait(false);
            var final = read == 0;
            filled += read;
            total += read;
            var reader = new Utf8JsonReader(pending.AsSpan(0, filled), isFinalBlock: final, state);
            var resume = state;
            var resumeAt = 0;
            var needMore = false;
            while (true)
            {
                var markState = reader.CurrentState;
                var markUsed = (int)reader.BytesConsumed;
                if (!reader.Read())
                {
                    resume = markState;
                    resumeAt = markUsed;
                    needMore = !final;
                    break;
                }

                if (!started)
                {
                    if (reader.TokenType != JsonTokenType.StartArray)
                    {
                        return new ParsedExport(ExportKind.Spotify, ExportProblem.Unrecognized);
                    }

                    started = true;
                    continue;
                }

                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    finished = true;
                    resume = reader.CurrentState;
                    resumeAt = (int)reader.BytesConsumed;
                    break;
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    continue;
                }

                if (!JsonDocument.TryParseValue(ref reader, out var document) || document is null)
                {
                    resume = markState;
                    resumeAt = markUsed;
                    needMore = !final;
                    break;
                }

                using (document)
                {
                    var element = document.RootElement;
                    kind ??= Classify(element, name);
                    sawStructure = true;
                    done++;
                    if (kind == ExportKind.YouTubeMusic)
                    {
                        if (TakeoutListen(element) is { } listen)
                        {
                            listens.Add(listen);
                        }
                    }
                    else if (kind == ExportKind.SpotifyExtended)
                    {
                        if (ExtendedListen(element) is { } listen)
                        {
                            listens.Add(listen);
                        }
                    }
                    else if (kind == ExportKind.Spotify && element.TryGetProperty("items", out _))
                    {
                        if (ExportArchive.ReadSpotify(element, cancellationToken).Playlists.FirstOrDefault() is { Tracks.Count: > 0 } playlist)
                        {
                            playlists.Add(playlist);
                        }
                    }
                    else if (ShortListen(element) is { } listen)
                    {
                        listens.Add(listen);
                    }
                }

                // One report per row would post a hundred thousand UI updates and the system would treat the app as frozen.
                if (lastReport == 0 || done - lastReport >= 2_000)
                {
                    lastReport = done;
                    var consumed = total - filled + reader.BytesConsumed;
                    var estimate = length > 0 && consumed > 0 ? Math.Max(done, (long)(done * (double)length / consumed)) : done;
                    progress?.Report(new ParseProgress(done, estimate));
                }
            }

            state = resume;
            if (resumeAt > 0 && resumeAt <= filled)
            {
                Buffer.BlockCopy(pending, resumeAt, pending, 0, filled - resumeAt);
                filled -= resumeAt;
            }

            if (needMore && final)
            {
                return new ParsedExport(kind ?? ExportKind.Spotify, ExportProblem.Corrupt);
            }

            if (final)
            {
                break;
            }
        }

        if (!started)
        {
            return new ParsedExport(ExportKind.Spotify, ExportProblem.Unrecognized);
        }

        kind ??= NameKind(name) ?? ExportKind.Spotify;
        var recognised = NameKind(name) is not null || (sawStructure && (kind != ExportKind.Spotify || listens.Count > 0 || playlists.Count > 0 || IsSpotifyName(name)));
        if (!recognised)
        {
            return new ParsedExport(kind.Value, ExportProblem.Unrecognized);
        }

        if (done > lastReport)
        {
            progress?.Report(new ParseProgress(done, done));
        }

        return new ParsedExport(kind.Value, ExportProblem.None) { Listens = listens, Playlists = playlists, Recognized = true };
    }

    private static ParsedExport ReadObject(JsonElement root, string name)
    {
        var library = ExportArchive.ReadSpotify(root);
        var recognised = root.TryGetProperty("playlists", out _) || root.TryGetProperty("tracks", out _)
            || (root.TryGetProperty("items", out _) && root.TryGetProperty("name", out _));
        if (recognised)
        {
            return new ParsedExport(ExportKind.Spotify, ExportProblem.None)
            {
                Playlists = library.Playlists.Where(playlist => playlist.Tracks.Count > 0).ToArray(),
                Loved = library.SavedTracks,
                Recognized = true,
            };
        }

        if (IsSpotifyName(name) || name.Contains("YouTube", StringComparison.OrdinalIgnoreCase))
        {
            return new ParsedExport(NameKind(name) ?? ExportKind.Spotify, ExportProblem.None);
        }

        return new ParsedExport(ExportKind.Spotify, ExportProblem.Unrecognized);
    }

    internal static bool IsFullListen(bool? skipped, string? reasonEnd)
    {
        if (skipped == true)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(reasonEnd))
        {
            return true;
        }

        return reasonEnd.Equals("trackdone", StringComparison.OrdinalIgnoreCase)
            || reasonEnd.Equals("endplay", StringComparison.OrdinalIgnoreCase)
            || reasonEnd.Equals("completed", StringComparison.OrdinalIgnoreCase);
    }

    private static ExportKind Classify(JsonElement element, string name)
    {
        if (Text(element, "header") is not null || (name.Contains("watch-history", StringComparison.OrdinalIgnoreCase) || name.Contains("история просмотров", StringComparison.OrdinalIgnoreCase)))
        {
            return ExportKind.YouTubeMusic;
        }

        if (element.TryGetProperty("master_metadata_track_name", out _)
            || element.TryGetProperty("episode_name", out _)
            || name.Contains("Streaming_History", StringComparison.OrdinalIgnoreCase))
        {
            return ExportKind.SpotifyExtended;
        }

        return ExportKind.Spotify;
    }

    private static ExportKind? NameKind(string name)
    {
        if (name.Contains("Streaming_History", StringComparison.OrdinalIgnoreCase))
        {
            return ExportKind.SpotifyExtended;
        }

        if (name.Contains("StreamingHistory", StringComparison.OrdinalIgnoreCase)
            || name.Contains("YourLibrary", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Playlist", StringComparison.OrdinalIgnoreCase))
        {
            return ExportKind.Spotify;
        }

        if ((name.Contains("watch-history", StringComparison.OrdinalIgnoreCase) || name.Contains("история просмотров", StringComparison.OrdinalIgnoreCase)) || name.Contains("YouTube", StringComparison.OrdinalIgnoreCase))
        {
            return ExportKind.YouTubeMusic;
        }

        return null;
    }

    private static bool IsSpotifyName(string name)
    {
        return name.Contains("Streaming", StringComparison.OrdinalIgnoreCase)
            || name.Contains("YourLibrary", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Playlist", StringComparison.OrdinalIgnoreCase);
    }

    private static ExportListen? ShortListen(JsonElement element)
    {
        var title = Text(element, "trackName");
        var artist = Text(element, "artistName");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var played = Long(element, "msPlayed") ?? 0;
        var end = ExportTime.Parse(Text(element, "endTime")) ?? DateTimeOffset.UnixEpoch;
        return new ExportListen(artist, title, null, end.AddMilliseconds(-played), played, null, null, null, null, true);
    }

    private static ExportListen? ExtendedListen(JsonElement element)
    {
        var episode = Text(element, "episode_name");
        if (!string.IsNullOrWhiteSpace(episode))
        {
            return null;
        }

        var title = Text(element, "master_metadata_track_name");
        var artist = Text(element, "master_metadata_album_artist_name");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var played = Long(element, "ms_played") ?? 0;
        var skipped = Bool(element, "skipped");
        var end = ExportTime.Parse(Text(element, "ts")) ?? DateTimeOffset.UnixEpoch;
        return new ExportListen(
            artist,
            title,
            Text(element, "master_metadata_album_album_name"),
            end.AddMilliseconds(-played),
            played,
            skipped,
            Text(element, "reason_end"),
            Bool(element, "shuffle"),
            null,
            IsFullListen(skipped, Text(element, "reason_end")));
    }

    private static ExportListen? TakeoutListen(JsonElement element)
    {
        if (Text(element, "header") != "YouTube Music")
        {
            return null;
        }

        var title = StripWatched(Text(element, "title"));
        var artist = ArtistFromSubtitles(element);
        var video = VideoId(Text(element, "titleUrl"));
        if (string.IsNullOrWhiteSpace(title) && video is null)
        {
            return null;
        }

        var at = ExportTime.Parse(Text(element, "time")) ?? DateTimeOffset.UnixEpoch;
        return new ExportListen(artist ?? "", title ?? "", null, at, null, null, null, null, video, true);
    }

    private static string? ArtistFromSubtitles(JsonElement element)
    {
        if (!element.TryGetProperty("subtitles", out var subtitles) || subtitles.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var subtitle in subtitles.EnumerateArray())
        {
            var name = Text(subtitle, "name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                return StripTopic(name);
            }
        }

        return null;
    }

    internal static string? StripWatched(string? title)
    {
        if (title is null)
        {
            return null;
        }

        foreach (var prefix in new[] { "Watched ", "Просмотрено " })
        {
            if (title.StartsWith(prefix, StringComparison.Ordinal))
            {
                return title[prefix.Length..];
            }
        }

        return title;
    }

    internal static string StripTopic(string name)
    {
        foreach (var suffix in new[] { " - Topic", " – Topic", " — Topic" })
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return name[..^suffix.Length].Trim();
            }
        }

        return name;
    }

    internal static string? VideoId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var query = url.IndexOf("v=", StringComparison.Ordinal);
        if (query >= 0)
        {
            var id = url[(query + 2)..];
            var cut = id.IndexOfAny(['&', '#']);
            return cut >= 0 ? id[..cut] : id;
        }

        var shortForm = url.IndexOf("youtu.be/", StringComparison.Ordinal);
        if (shortForm >= 0)
        {
            var id = url[(shortForm + "youtu.be/".Length)..];
            var cut = id.IndexOfAny(['?', '&', '#']);
            return cut >= 0 ? id[..cut] : id;
        }

        return null;
    }

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static long? Long(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
        {
            return null;
        }

        return number;
    }

    private static bool? Bool(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static async Task<(char First, byte[] Bytes)> PeekAsync(Stream stream, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        var bom = 0;
        while (true)
        {
            var read = await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return ('\0', bytes.ToArray());
            }

            bytes.Add(one[0]);
            if (bom == 0 && one[0] == 0xEF)
            {
                bom = 1;
                continue;
            }

            if (bom == 1 && one[0] == 0xBB)
            {
                bom = 2;
                continue;
            }

            if (bom == 2 && one[0] == 0xBF)
            {
                bom = 3;
                // An editor writes the mark; the JSON reader refuses it.
                bytes.Clear();
                continue;
            }

            bom = 3;
            if (one[0] is (byte)'\n' or (byte)'\r' or (byte)' ' or (byte)'\t')
            {
                continue;
            }

            return ((char)one[0], bytes.ToArray());
        }
    }
}

/// <summary>
/// Whether the day comes before the month in the dates of a file.
/// </summary>
/// <param name="Dots">
/// In dates such as 05.06.2023.
/// </param>
/// <param name="Slashes">
/// In dates such as 05/06/2023 and 05-06-2023.
/// </param>
internal readonly record struct DateOrder(bool Dots, bool Slashes)
{
    // Dates with dots are written day first. The others are read as the earlier versions read them, until the file proves the opposite.
    public static readonly DateOrder Usual = new(true, false);
}

internal static partial class ExportTime
{
    private static readonly string[] Formats = ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd", "dd MMM yyyy, HH:mm", "dd MMM yyyy HH:mm"];

    [GeneratedRegex(@"^\s*(?<first>[0-9]{1,2})(?<mark>[./-])(?<second>[0-9]{1,2})\k<mark>(?<year>[0-9]{4})(?![0-9]),?(?<time>.*)$")]
    private static partial Regex Numeric();

    /// <summary>
    /// Finds out from all dates of a file which number is the day: a date that is possible in one order only tells it.
    /// </summary>
    /// <param name="cells">
    /// The dates as they are written.
    /// </param>
    /// <returns>
    /// The order to read every date of the file in.
    /// </returns>
    public static DateOrder OrderOf(IEnumerable<string> cells)
    {
        bool dotsDay = false, dotsMonth = false, slashesDay = false, slashesMonth = false;
        foreach (var date in cells.Select(cell => Numeric().Match(cell)).Where(match => match.Success))
        {
            var isDay = On(date, "first", "second") is not null;
            var isMonth = On(date, "second", "first") is not null;
            if (isDay == isMonth)
                continue;
            if (date.Groups["mark"].ValueSpan is ".")
                (dotsDay, dotsMonth) = (dotsDay | isDay, dotsMonth | isMonth);
            else
                (slashesDay, slashesMonth) = (slashesDay | isDay, slashesMonth | isMonth);
        }

        return new(dotsDay || !dotsMonth, slashesDay && !slashesMonth);
    }

    /// <summary>
    /// Reads a date of a file whose order is known.
    /// </summary>
    /// <param name="text">
    /// The date as it is written.
    /// </param>
    /// <param name="order">
    /// The order of the file.
    /// </param>
    /// <returns>
    /// The date, and the one with the day and the month exchanged when it is possible too.
    /// </returns>
    public static (DateTimeOffset? At, DateTimeOffset? Other) Read(string? text, DateOrder order)
    {
        if (text is null || Numeric().Match(text) is not { Success: true } date)
            return (Parse(text), null);
        var dayFirst = date.Groups["mark"].ValueSpan is "." ? order.Dots : order.Slashes;
        var (day, month) = dayFirst ? ("first", "second") : ("second", "first");
        var at = On(date, day, month);
        var other = On(date, month, day);
        return at is null ? (other, null) : (at, other == at ? null : other);
    }

    // The date with the day and the month taken from the named groups, when there is such a day.
    private static DateTimeOffset? On(Match date, string day, string month) =>
        DateTimeOffset.TryParse($"{date.Groups["year"].Value}-{date.Groups[month].Value.PadLeft(2, '0')}-{date.Groups[day].Value.PadLeft(2, '0')}{date.Groups["time"].Value}",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var read) ? read : null;

    public static DateTimeOffset? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix) && text.Length >= 9)
        {
            if (unix is < 0 or > 253402300799999)
                return null;
            return unix > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : DateTimeOffset.FromUnixTimeSeconds(unix);
        }

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }

        if (DateTime.TryParseExact(text, Formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var exact))
        {
            return new DateTimeOffset(DateTime.SpecifyKind(exact, DateTimeKind.Utc));
        }

        return null;
    }
}

internal sealed class PrefixStream : Stream
{
    private readonly byte[] _prefix;
    private int _index;
    private readonly Stream _rest;

    public PrefixStream(byte[] prefix, Stream rest)
    {
        _prefix = prefix;
        _rest = rest;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var copied = 0;
        while (copied < count && _index < _prefix.Length)
        {
            buffer[offset + copied++] = _prefix[_index++];
        }

        if (copied < count)
        {
            var rest = _rest.Read(buffer, offset + copied, count - copied);
            copied += rest;
        }

        return copied;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
