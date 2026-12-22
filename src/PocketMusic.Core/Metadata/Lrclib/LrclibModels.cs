using System.Globalization;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Metadata.Lrclib;

/// <summary>
/// What the lyrics of a track are looked up by.
/// </summary>
/// <param name="Title">
/// The title of the track.
/// </param>
/// <param name="Artist">
/// The artist as credited.
/// </param>
/// <param name="Album">
/// The album, when the track has one.
/// </param>
/// <param name="DurationMs">
/// The duration of the track, when it is known.
/// </param>
public sealed record LyricsQuery(string Title, string Artist, string? Album, long? DurationMs)
{
    /// <summary>
    /// Gets every credited artist, the main one first; empty when only <see cref="Artist"/> is known.
    /// </summary>
    public IReadOnlyList<string> Artists { get; init; } = [];

    /// <summary>
    /// Gets the ID of the song of YouTube Music a file of the track was downloaded from, or <see langword="null"/>.
    /// </summary>
    public string? VideoId { get; init; }

    /// <summary>
    /// Gets the duration of that download when another file of the track plays; <see langword="null"/> when it is the file that plays.
    /// </summary>
    public long? VideoDurationMs { get; init; }

    /// <summary>
    /// Gets whether LRCLIB can be asked: it needs the title and the artist.
    /// </summary>
    public bool HasNames => !string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(Artist);

    /// <summary>
    /// Gets the duration in whole seconds, as LRCLIB takes it.
    /// </summary>
    public long? Seconds => DurationMs is { } ms ? (long)Math.Round(ms / 1000.0, MidpointRounding.AwayFromZero) : null;

    /// <summary>
    /// Gets the form the query is remembered in: other tags give another key, and the recording is asked about again.
    /// </summary>
    public string Key => string.Join('|', NameNormalizer.Normalize(Artist), NameNormalizer.Normalize(Title), NameNormalizer.Normalize(Album),
        Seconds?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
}

/// <summary>
/// What a service knows about the lyrics of a track.
/// </summary>
public enum LyricsAnswerKind
{
    /// <summary>
    /// Synchronized lyrics whose duration fits the track (the plain text may come with them).
    /// </summary>
    Synced,

    /// <summary>
    /// Plain lyrics only: there are no synchronized ones, or their duration does not fit the track.
    /// </summary>
    Plain,

    /// <summary>
    /// The service marks the recording as instrumental.
    /// </summary>
    Instrumental,

    /// <summary>
    /// The service does not know the recording, or has no words for it.
    /// </summary>
    None,
}

/// <summary>
/// The answer of a service about one track.
/// </summary>
/// <param name="Kind">
/// What was found.
/// </param>
/// <param name="Plain">
/// The plain text.
/// </param>
/// <param name="SyncedLrc">
/// The synchronized text as LRC; only with <see cref="LyricsAnswerKind.Synced"/>.
/// </param>
public sealed record LyricsAnswer(LyricsAnswerKind Kind, string? Plain = null, string? SyncedLrc = null)
{
    /// <summary>
    /// Gets the answer «текста нет».
    /// </summary>
    public static LyricsAnswer None { get; } = new(LyricsAnswerKind.None);

    /// <summary>
    /// Gets the answer «инструментальный трек».
    /// </summary>
    public static LyricsAnswer Instrumental { get; } = new(LyricsAnswerKind.Instrumental);
}

/// <summary>
/// One record of LRCLIB as its API returns it.
/// </summary>
/// <param name="TrackName">
/// The title.
/// </param>
/// <param name="ArtistName">
/// The artist.
/// </param>
/// <param name="AlbumName">
/// The album.
/// </param>
/// <param name="DurationSeconds">
/// The duration of the recording the lyrics were timed to.
/// </param>
/// <param name="Instrumental">
/// Whether the recording is marked as instrumental.
/// </param>
/// <param name="PlainLyrics">
/// The plain text.
/// </param>
/// <param name="SyncedLyrics">
/// The synchronized text as LRC.
/// </param>
public sealed record LrclibRecord(string TrackName, string ArtistName, string? AlbumName, double? DurationSeconds, bool Instrumental, string? PlainLyrics, string? SyncedLyrics);
