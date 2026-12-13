using System.Globalization;

namespace PocketMusic.Core.InternetRadio;

/// <summary>
/// Where a station came from.
/// </summary>
public enum RadioSource
{
    /// <summary>
    /// The catalog of Radio Browser.
    /// </summary>
    RadioBrowser,

    /// <summary>
    /// A link the owner added.
    /// </summary>
    Url,
}

/// <summary>
/// A radio station: what the catalog or the owner's link tells about it.
/// </summary>
/// <param name="Source">
/// Where it came from.
/// </param>
/// <param name="SourceId">
/// The UUID of the station in Radio Browser, or <see langword="null"/> for a link.
/// </param>
/// <param name="Name">
/// The name of the station.
/// </param>
/// <param name="StreamUrl">
/// The address of its stream.
/// </param>
public sealed record RadioStation(RadioSource Source, string? SourceId, string Name, string StreamUrl)
{
    /// <summary>
    /// The site of the station.
    /// </summary>
    public string? Homepage { get; init; }

    /// <summary>
    /// The address of its logo.
    /// </summary>
    public string? FaviconUrl { get; init; }

    /// <summary>
    /// Its genres as the catalog gives them, separated by commas.
    /// </summary>
    public string Tags { get; init; } = "";

    /// <summary>
    /// The ISO 3166-1 code of its country.
    /// </summary>
    public string? CountryCode { get; init; }

    /// <summary>
    /// The codec of its stream («MP3», «AAC»).
    /// </summary>
    public string? Codec { get; init; }

    /// <summary>
    /// The bit rate of its stream in kbit/s.
    /// </summary>
    public int? Bitrate { get; init; }

    /// <summary>
    /// Whether the stream is an HLS playlist.
    /// </summary>
    public bool Hls { get; init; }

    /// <summary>
    /// The key of the station: the same station from the catalog or from the same link is the same key.
    /// </summary>
    public string Key => Source == RadioSource.RadioBrowser && SourceId is { Length: > 0 } id ? "rb:" + id : "url:" + StreamUrl;

    /// <summary>
    /// The ID of the station in the player and the media session: <c>radio:&lt;key&gt;</c>.
    /// </summary>
    public string MediaId => MediaIdPrefix + Key;

    /// <summary>
    /// The prefix of the media IDs of stations; nothing with it ever reaches the listening journal.
    /// </summary>
    public const string MediaIdPrefix = "radio:";

    /// <summary>
    /// The genres, at most <paramref name="count"/>.
    /// </summary>
    /// <param name="count">
    /// How many to take.
    /// </param>
    /// <returns>
    /// The genres in the order of the catalog.
    /// </returns>
    public IReadOnlyList<string> TagList(int count = 3) =>
        Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).Take(count).ToArray();

    /// <summary>
    /// The format of the stream: «MP3 128», «AAC», or <see langword="null"/> when the catalog does not know it.
    /// </summary>
    public string? Format
    {
        get
        {
            var codec = Codec?.Trim().ToUpperInvariant() is { Length: > 0 and <= 12 } c && c != "UNKNOWN" ? c : null;
            var rate = Bitrate is > 0 and < 10_000 ? Bitrate.Value.ToString(CultureInfo.InvariantCulture) : null;
            return codec is null && rate is null ? null : string.Join(" ", new[] { codec, rate }.Where(p => p is not null));
        }
    }
}
