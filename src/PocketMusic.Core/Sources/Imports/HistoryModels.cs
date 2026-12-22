namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Which export a file turned out to be.
/// </summary>
public enum ExportKind
{
    /// <summary>
    /// Spotify account data: playlists, library, short history.
    /// </summary>
    Spotify,

    /// <summary>
    /// Spotify Extended streaming history.
    /// </summary>
    SpotifyExtended,

    /// <summary>
    /// Google Takeout for YouTube Music.
    /// </summary>
    YouTubeMusic,

    /// <summary>
    /// An M3U or M3U8 playlist.
    /// </summary>
    M3u,

    /// <summary>
    /// A CSV list or a CSV history.
    /// </summary>
    Csv,

    /// <summary>
    /// Lines of «Исполнитель - Название».
    /// </summary>
    Text,

    /// <summary>
    /// A library-only VK archive selected on the history screen.
    /// </summary>
    VkArchive,
}

/// <summary>
/// Why a file was not imported.
/// </summary>
public enum ExportProblem
{
    /// <summary>
    /// The file was read.
    /// </summary>
    None,

    /// <summary>
    /// The file is not a known export or a track list.
    /// </summary>
    Unrecognized,

    /// <summary>
    /// The archive has an unsafe path, too many entries, or compresses too well.
    /// </summary>
    Unsafe,

    /// <summary>
    /// The archive or the JSON does not parse.
    /// </summary>
    Corrupt,

    /// <summary>
    /// The VK archive has no listening history to import.
    /// </summary>
    VkNoHistory,

    /// <summary>
    /// The VK archive omits the music section.
    /// </summary>
    VkNoMusic,

    /// <summary>
    /// The music section is present but its format was not recognized.
    /// </summary>
    VkUnknownFormat,
}

/// <summary>
/// One track named by an export.
/// </summary>
/// <param name="Artist">
/// The artist, empty when only a video id is known.
/// </param>
/// <param name="Title">
/// The title, empty when only a video id is known.
/// </param>
/// <param name="Album">
/// The album, when the export has one.
/// </param>
/// <param name="DurationMs">
/// The duration, when the export has one.
/// </param>
/// <param name="VideoId">
/// A YouTube video id.
/// </param>
/// <param name="Path">
/// A path from an M3U line, relative to the collection.
/// </param>
public sealed record ExportTrack(string Artist, string Title, string? Album, long? DurationMs, string? VideoId, string? Path)
{
    public string? SourceId { get; init; }
    public DateTimeOffset? AddedAt { get; init; }
}

/// <summary>
/// A playlist from an export, in the export's order.
/// </summary>
/// <param name="Name">
/// The name in the export.
/// </param>
/// <param name="Tracks">
/// The tracks, including ones that are not in the collection.
/// </param>
public sealed record ExportPlaylist(string Name, IReadOnlyList<ExportTrack> Tracks)
{
    public string? SourceId { get; init; }

    /// <summary>
    /// The name for the screen and for a new playlist. A list is recognised by <see cref="Name" />, which does not follow the language of the app.
    /// </summary>
    public string Shown { get; init; } = Name;
}

/// <summary>
/// One listen. Fields the export also carries (IP address, country, device) are not part of this record.
/// </summary>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Album">
/// The album.
/// </param>
/// <param name="At">
/// When the listen started, UTC.
/// </param>
/// <param name="MsPlayed">
/// How long it played, when the export says so.
/// </param>
/// <param name="Skipped">
/// Whether the export marks it as skipped.
/// </param>
/// <param name="ReasonEnd">
/// Why it ended, when the export says so.
/// </param>
/// <param name="Shuffle">
/// Whether shuffle was on.
/// </param>
/// <param name="VideoId">
/// A YouTube video id.
/// </param>
/// <param name="CountsAsFull">
/// Whether it counts toward the three listens that put a missing track into «Желаемое». Extended history counts only plays that were not skipped.
/// </param>
public sealed record ExportListen(
    string Artist,
    string Title,
    string? Album,
    DateTimeOffset At,
    long? MsPlayed,
    bool? Skipped,
    string? ReasonEnd,
    bool? Shuffle,
    string? VideoId,
    bool CountsAsFull,
    long? DurationMs = null)
{
    /// <summary>
    /// The same date with the day and the month exchanged, when it can be read both ways. Earlier versions read some dates so.
    /// </summary>
    public DateTimeOffset? OtherAt { get; init; }
}

/// <summary>
/// How far a parse has got.
/// </summary>
/// <param name="Done">
/// Records read.
/// </param>
/// <param name="EstimatedTotal">
/// A guess of the total, from how much of the file is read.
/// </param>
public sealed record ParseProgress(long Done, long EstimatedTotal);

/// <summary>
/// Which CSV columns to read when the headers are not recognised.
/// </summary>
/// <param name="Artist">
/// The artist column, zero-based.
/// </param>
/// <param name="Title">
/// The title column.
/// </param>
/// <param name="Album">
/// The album column, if the owner picked one.
/// </param>
/// <param name="When">
/// The date column, if the owner picked one. A date makes the file a history.
/// </param>
public sealed record CsvColumnChoice(int Artist, int Title, int? Album, int? When, int? Duration = null);

/// <summary>
/// A file after it was read. Nothing here is written until the owner applies it.
/// </summary>
public sealed class ParsedExport
{
    /// <summary>
    /// Creates an empty result.
    /// </summary>
    /// <param name="kind">
    /// The kind that was recognised, when one was.
    /// </param>
    /// <param name="problem">
    /// Why it stopped, or <see cref="ExportProblem.None"/>.
    /// </param>
    public ParsedExport(ExportKind kind, ExportProblem problem)
    {
        Kind = kind;
        Problem = problem;
    }

    /// <summary>
    /// Gets the kind.
    /// </summary>
    public ExportKind Kind { get; init; }

    /// <summary>
    /// Gets the problem.
    /// </summary>
    public ExportProblem Problem { get; init; }

    /// <summary>
    /// Gets the playlists.
    /// </summary>
    public IReadOnlyList<ExportPlaylist> Playlists { get; init; } = [];

    /// <summary>
    /// Gets the loved tracks.
    /// </summary>
    public IReadOnlyList<ExportTrack> Loved { get; init; } = [];

    /// <summary>
    /// Gets the listens. Podcasts are not included.
    /// </summary>
    public IReadOnlyList<ExportListen> Listens { get; init; } = [];

    /// <summary>
    /// Gets how many lines could not be read.
    /// </summary>
    public int UnrecognizedLines { get; init; }

    /// <summary>
    /// Gets whether a Takeout history was HTML and was left unread.
    /// </summary>
    public bool HtmlHistory { get; init; }

    /// <summary>
    /// Gets whether the CSV headers need the owner to pick columns.
    /// </summary>
    public bool NeedsColumnChoice { get; init; }

    /// <summary>
    /// Gets the CSV headers, when the file is a CSV.
    /// </summary>
    public IReadOnlyList<string> Headers { get; init; } = [];

    /// <summary>
    /// Gets the first CSV rows, for the column sheet.
    /// </summary>
    public IReadOnlyList<string[]> SampleRows { get; init; } = [];

    /// <summary>
    /// Gets the SHA-256 of the file that was read. The file itself is not kept.
    /// </summary>
    public string FileHash { get; init; } = "";

    /// <summary>
    /// Gets whether the file had a known export structure, even when it contained no music rows.
    /// </summary>
    public bool Recognized { get; init; }

    /// <summary>
    /// Whether any string that was kept contains <paramref name="value"/>. Used to prove discarded fields stay discarded.
    /// </summary>
    /// <param name="value">
    /// The text that must not have been kept.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when some kept field contains it.
    /// </returns>
    public bool Keeps(string value)
    {
        foreach (var playlist in Playlists)
        {
            if (playlist.Name.Contains(value, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (var track in playlist.Tracks)
            {
                if (Has(track, value))
                {
                    return true;
                }
            }
        }

        foreach (var track in Loved)
        {
            if (Has(track, value))
            {
                return true;
            }
        }

        foreach (var listen in Listens)
        {
            if (listen.Artist.Contains(value, StringComparison.Ordinal)
                || listen.Title.Contains(value, StringComparison.Ordinal)
                || (listen.Album?.Contains(value, StringComparison.Ordinal) ?? false)
                || (listen.ReasonEnd?.Contains(value, StringComparison.Ordinal) ?? false)
                || (listen.VideoId?.Contains(value, StringComparison.Ordinal) ?? false))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Has(ExportTrack track, string value)
    {
        return track.Artist.Contains(value, StringComparison.Ordinal)
            || track.Title.Contains(value, StringComparison.Ordinal)
            || (track.Album?.Contains(value, StringComparison.Ordinal) ?? false)
            || (track.VideoId?.Contains(value, StringComparison.Ordinal) ?? false)
            || (track.Path?.Contains(value, StringComparison.Ordinal) ?? false);
    }
}
