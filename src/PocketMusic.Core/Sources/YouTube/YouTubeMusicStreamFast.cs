using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// One audio format of the answer of the player.
/// </summary>
/// <param name="Format">
/// The number of the format, as in the address.
/// </param>
/// <param name="Codec">
/// <c>opus</c> or <c>aac</c>.
/// </param>
/// <param name="Bitrate">
/// The bitrate in bits per second.
/// </param>
/// <param name="HeaderBytes">
/// How many bytes come before the first sample: the header and the index of the file.
/// </param>
/// <param name="Url">
/// The direct address, or <see langword="null"/> when the address needs its signature deciphered.
/// </param>
internal sealed record PlayerFormat(string Format, string Codec, int Bitrate, long HeaderBytes, string? Url);

/// <summary>
/// The format a network track begins with: among the allowed ones (Opus of about 160 kbps, AAC of about 128 kbps), the one whose first sound
/// needs the fewest bytes, so the least time. A track keeps its format to the end: when bytes of it were received already, only that format is
/// taken.
/// </summary>
internal static class StartFormat
{
    /// <summary>
    /// The lowest bitrate of an allowed format; YouTube gives its Opus about 130-160 kbps and its AAC about 128 kbps.
    /// </summary>
    internal const int MinimumBitrate = 120_000;

    /// <summary>
    /// How much the player buffers before it begins to play a stream.
    /// </summary>
    internal static readonly TimeSpan Buffer = TimeSpan.FromMilliseconds(750);

    /// <summary>
    /// Chooses the format of the first sound.
    /// </summary>
    /// <param name="formats">
    /// The audio formats of the answer.
    /// </param>
    /// <param name="known">
    /// The format of the bytes received already, or <see langword="null"/>.
    /// </param>
    /// <param name="ahead">
    /// Whether the track is received before anybody plays it: then the best sound comes before the first one.
    /// </param>
    /// <returns>
    /// The format, or <see langword="null"/> when no allowed format has a direct address.
    /// </returns>
    internal static PlayerFormat? Choose(IReadOnlyList<PlayerFormat> formats, string? known, bool ahead = false)
    {
        var allowed = formats.Where(f => f.Url is not null && f.Codec is "opus" or "aac" && f.Bitrate >= MinimumBitrate);
        if (known is not null)
            return allowed.FirstOrDefault(f => f.Format == known);
        if (ahead)
            return allowed.OrderBy(f => f.Codec == "opus" ? 0 : 1).ThenByDescending(f => f.Bitrate).FirstOrDefault();
        return allowed.OrderBy(Cost).ThenBy(f => f.Codec == "opus" ? 0 : 1).ThenByDescending(f => f.Bitrate).FirstOrDefault();
    }

    /// <summary>
    /// The bytes the player needs before it can sound: the header with its index, and the buffer of the start.
    /// </summary>
    /// <param name="format">
    /// The format.
    /// </param>
    /// <returns>
    /// The bytes.
    /// </returns>
    internal static long Cost(PlayerFormat format) => format.HeaderBytes + (long)(format.Bitrate / 8.0 * Buffer.TotalSeconds);
}

/// <summary>
/// Reads the answer of the player of YouTube Music: the direct addresses of the audio of one track. Anything else (a track that does not
/// play, formats whose addresses are ciphered, an answer of another shape) leaves the address to yt-dlp.
/// </summary>
internal static partial class YouTubeMusicStreamFast
{
    /// <summary>
    /// The way the address was found, for the measurement of the start.
    /// </summary>
    internal const string Origin = "fast";

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoId();

    /// <summary>
    /// Whether an ID is the ID of a video of YouTube.
    /// </summary>
    /// <param name="id">
    /// The ID of the copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the player can be asked about it.
    /// </returns>
    internal static bool IsVideoId(string? id) => id is not null && VideoId().IsMatch(id);

    /// <summary>
    /// Reads the formats of an answer that plays.
    /// </summary>
    /// <param name="root">
    /// The answer.
    /// </param>
    /// <returns>
    /// The audio formats; empty when the track does not play or the answer has another shape.
    /// </returns>
    internal static IReadOnlyList<PlayerFormat> Formats(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("playabilityStatus", out var playability) ||
            playability.ValueKind != JsonValueKind.Object || !playability.TryGetProperty("status", out var status) || status.GetString() != "OK" ||
            !root.TryGetProperty("streamingData", out var streaming) || streaming.ValueKind != JsonValueKind.Object ||
            !streaming.TryGetProperty("adaptiveFormats", out var adaptive) || adaptive.ValueKind != JsonValueKind.Array)
            return [];

        var formats = new List<PlayerFormat>();
        foreach (var format in adaptive.EnumerateArray())
        {
            if (format.ValueKind != JsonValueKind.Object || Text(format, "mimeType") is not { } mime || Codec(mime) is not { } codec ||
                !format.TryGetProperty("itag", out var itag) || !itag.TryGetInt32(out var number) ||
                format.TryGetProperty("isDrc", out var drc) && drc.ValueKind == JsonValueKind.True)
                continue;
            var bitrate = Number(format, "bitrate") ?? Number(format, "averageBitrate") ?? 0;
            var header = (End(format, "indexRange") ?? End(format, "initRange")) is { } end ? end + 1 : 0;
            formats.Add(new PlayerFormat(number.ToString(CultureInfo.InvariantCulture), codec, (int)Math.Min(int.MaxValue, bitrate), header, Text(format, "url")));
        }

        return formats;
    }

    /// <summary>
    /// The address of the format of the first sound, read from the answer.
    /// </summary>
    /// <param name="root">
    /// The answer.
    /// </param>
    /// <param name="known">
    /// The format of the bytes received already, or <see langword="null"/>.
    /// </param>
    /// <param name="ahead">
    /// Whether the track is received before anybody plays it.
    /// </param>
    /// <returns>
    /// The direct address, or <see langword="null"/> when yt-dlp has to find it.
    /// </returns>
    internal static string? Address(JsonElement root, string? known, bool ahead = false) => StartFormat.Choose(Formats(root), known, ahead)?.Url;

    private static string? Codec(string mime)
    {
        if (!mime.StartsWith("audio/", StringComparison.Ordinal))
            return null;
        if (mime.Contains("opus", StringComparison.Ordinal))
            return "opus";
        return mime.Contains("mp4a.40.2", StringComparison.Ordinal) || mime.Contains("mp4a.40.5", StringComparison.Ordinal) ? "aac" : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    // InnerTube writes some numbers as strings.
    private static long? Number(JsonElement element, string name) =>
        !element.TryGetProperty(name, out var value) ? null
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number
        : value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;

    private static long? End(JsonElement element, string name) =>
        element.TryGetProperty(name, out var range) && range.ValueKind == JsonValueKind.Object ? Number(range, "end") : null;
}
