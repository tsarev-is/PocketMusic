using System.Globalization;
using System.Text;

namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Text lists, CSV and M3U. A date column makes a CSV a history; without one it is a playlist.
/// </summary>
internal static class ListParsers
{
    public static ParsedExport ReadText(string text, string name)
    {
        var tracks = new List<ExportTrack>();
        var unrecognized = 0;
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var split = SplitTitle(line);
            if (split is null)
            {
                unrecognized++;
                continue;
            }

            tracks.Add(new ExportTrack(split.Value.Artist, split.Value.Title, null, null, null, null));
        }

        if (tracks.Count == 0)
        {
            return new ParsedExport(ExportKind.Text, ExportProblem.Unrecognized) { UnrecognizedLines = unrecognized };
        }

        return new ParsedExport(ExportKind.Text, ExportProblem.None)
        {
            Playlists = tracks.Count == 0 ? [] : [new ExportPlaylist(CleanName(name), tracks)],
            UnrecognizedLines = unrecognized,
            Recognized = true,
        };
    }

    public static ParsedExport ReadM3u(string text, string name)
    {
        var tracks = new List<ExportTrack>();
        string? artist = null;
        string? title = null;
        long? duration = null;
        foreach (var raw in Lines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var body = line["#EXTINF:".Length..];
                var comma = body.IndexOf(',');
                duration = comma > 0 && long.TryParse(body[..comma], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
                    ? seconds * 1000
                    : null;
                var label = comma >= 0 ? body[(comma + 1)..].Trim() : "";
                var split = SplitTitle(label);
                artist = split?.Artist;
                title = split?.Title ?? (label.Length == 0 ? null : label);
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            tracks.Add(new ExportTrack(artist ?? "", title ?? "", null, duration, null, line));
            artist = null;
            title = null;
            duration = null;
        }

        if (tracks.Count == 0)
        {
            return new ParsedExport(ExportKind.M3u, ExportProblem.Unrecognized);
        }

        return new ParsedExport(ExportKind.M3u, ExportProblem.None)
        {
            Playlists = [new ExportPlaylist(CleanName(name), tracks)],
            Recognized = true,
        };
    }

    public static ParsedExport ReadCsv(string text, string name, CsvColumnChoice? choice)
    {
        var rows = ReadRows(text);
        if (rows.Count == 0)
        {
            return new ParsedExport(ExportKind.Csv, ExportProblem.Unrecognized);
        }

        var headers = rows[0];
        var data = rows.Skip(1).Where(row => row.Any(cell => cell.Length > 0)).ToList();
        if (choice is null && !KnownHeaders(headers, out var mapped))
        {
            return new ParsedExport(ExportKind.Csv, ExportProblem.None)
            {
                NeedsColumnChoice = true,
                Headers = headers,
                SampleRows = data.Take(5).ToList(),
                Recognized = true,
            };
        }

        var columns = choice ?? Map(headers);
        var tracks = new List<ExportTrack>();
        var listens = new List<ExportListen>();
        var unrecognized = 0;
        foreach (var row in data)
        {
            var artist = Cell(row, columns.Artist);
            var title = Cell(row, columns.Title);
            if (artist.Length == 0 || title.Length == 0)
            {
                unrecognized++;
                continue;
            }

            var album = columns.Album is int albumColumn ? Cell(row, albumColumn) : null;
            var duration = columns.Duration is int durationColumn ? ParseDuration(Cell(row, durationColumn)) : null;
            if (columns.When is int when)
            {
                var at = ExportTime.Parse(Cell(row, when));
                if (at is null)
                {
                    unrecognized++;
                    continue;
                }

                listens.Add(new ExportListen(artist, title, album, at.Value, null, null, null, null, null, true, duration));
            }
            else
            {
                tracks.Add(new ExportTrack(artist, title, album, duration, null, null));
            }
        }

        return new ParsedExport(ExportKind.Csv, ExportProblem.None)
        {
            Playlists = tracks.Count == 0 ? [] : [new ExportPlaylist(CleanName(name), tracks)],
            Listens = listens,
            UnrecognizedLines = unrecognized,
            Headers = headers,
            SampleRows = data.Take(5).ToList(),
            Recognized = true,
        };
    }

    public static ParsedExport ReadTakeoutPlaylist(string text, string name)
    {
        var rows = ReadRows(text);
        if (rows.Count == 0)
        {
            return new ParsedExport(ExportKind.YouTubeMusic, ExportProblem.None);
        }

        var headers = rows[0];
        var idColumn = Column(headers, "video id", "id видео");
        if (idColumn < 0)
        {
            return new ParsedExport(ExportKind.YouTubeMusic, ExportProblem.Unrecognized);
        }

        var tracks = new List<ExportTrack>();
        foreach (var row in rows.Skip(1))
        {
            var id = Cell(row, idColumn);
            if (!IsVideoId(id))
            {
                continue;
            }

            tracks.Add(new ExportTrack("", "", null, null, id, null));
        }

        var playlistName = CleanName(name);
        if (playlistName.EndsWith("-videos", StringComparison.OrdinalIgnoreCase))
        {
            playlistName = playlistName[..^"-videos".Length].Trim();
        }

        return new ParsedExport(ExportKind.YouTubeMusic, ExportProblem.None)
        {
            Playlists = tracks.Count == 0 ? [] : [new ExportPlaylist(playlistName, tracks)],
            Recognized = true,
        };
    }

    private static bool IsVideoId(string value)
    {
        if (value.Length is < 6 or > 32)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static long? ParseDuration(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var colon = text.IndexOf(':');
        if (colon > 0 && int.TryParse(text[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
            && int.TryParse(text[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return ((minutes * 60L) + seconds) * 1000;
        }

        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < 0)
        {
            return null;
        }

        return number >= 10_000 ? number : number * 1000;
    }

    internal static (string Artist, string Title)? SplitTitle(string line)
    {
        foreach (var separator in new[] { " — ", " – ", " - ", "—", "–" })
        {
            var at = line.IndexOf(separator, StringComparison.Ordinal);
            if (at <= 0)
            {
                continue;
            }

            var artist = line[..at].Trim();
            var title = line[(at + separator.Length)..].Trim();
            if (artist.Length > 0 && title.Length > 0)
            {
                return (artist, title);
            }
        }

        return null;
    }

    private static bool KnownHeaders(IReadOnlyList<string> headers, out CsvColumnChoice choice)
    {
        var artist = Column(headers, "artist", "исполнитель", "artist name", "исполнитель трека");
        var title = Column(headers, "title", "track", "название", "track name", "song", "трек");
        if (artist < 0 || title < 0)
        {
            choice = new CsvColumnChoice(0, 1, null, null);
            return false;
        }

        choice = Map(headers);
        return true;
    }

    private static CsvColumnChoice Map(IReadOnlyList<string> headers)
    {
        var artist = Column(headers, "artist", "исполнитель", "artist name");
        var title = Column(headers, "title", "track", "название", "track name", "song", "трек");
        var album = Column(headers, "album", "альбом");
        var duration = Column(headers, "duration", "длительность", "length");
        var when = Column(headers, "date", "time", "uts", "дата", "время");
        return new CsvColumnChoice(Math.Max(artist, 0), Math.Max(title, 0), album < 0 ? null : album, when < 0 ? null : when, duration < 0 ? null : duration);
    }

    private static int Column(IReadOnlyList<string> headers, params string[] names)
    {
        for (var i = 0; i < headers.Count; i++)
        {
            var header = headers[i].Trim().Trim('"');
            foreach (var name in names)
            {
                if (header.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static string Cell(IReadOnlyList<string> row, int index)
    {
        return index >= 0 && index < row.Count ? row[index].Trim() : "";
    }

    internal static List<string[]> ReadRows(string text)
    {
        var delimiter = Delimiter(text);
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }

                continue;
            }

            if (c == '"')
            {
                quoted = true;
                continue;
            }

            if (c == delimiter)
            {
                row.Add(cell.ToString());
                cell.Clear();
                continue;
            }

            if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(cell.ToString());
                cell.Clear();
                if (row.Any(value => value.Length > 0))
                {
                    rows.Add(row.ToArray());
                }

                row.Clear();
                continue;
            }

            cell.Append(c);
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add(row.ToArray());
        }

        return rows;
    }

    private static char Delimiter(string text)
    {
        var line = text.Split(['\n', '\r'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var commas = 0;
        var semis = 0;
        var tabs = 0;
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted)
            {
                commas += c == ',' ? 1 : 0;
                semis += c == ';' ? 1 : 0;
                tabs += c == '\t' ? 1 : 0;
            }
        }

        if (tabs > commas && tabs > semis)
        {
            return '\t';
        }

        if (semis > commas)
        {
            return ';';
        }

        return ',';
    }

    private static IEnumerable<string> Lines(string text)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    }

    private static string CleanName(string name)
    {
        var cleaned = Path.GetFileNameWithoutExtension(name).Trim();
        return cleaned.Length == 0 ? Resources.CoreStrings.Imports_DefaultName : cleaned;
    }
}
