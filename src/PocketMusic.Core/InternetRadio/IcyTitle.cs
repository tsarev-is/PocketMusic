using System.Text;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.InternetRadio;

/// <summary>
/// The track a station says it plays, from the ICY metadata of its stream: «исполнитель - название».
/// </summary>
/// <param name="Artist">
/// The artist, when the text has the separator « - ».
/// </param>
/// <param name="Title">
/// The title, or the whole text.
/// </param>
public sealed record IcyTitle(string? Artist, string Title)
{
    private const string Separator = " - ";
    private const int MaxLength = 300;

    // Texts that stations send between tracks or in place of them: not a track.
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "-", "--", "unknown", "unknown - unknown", "advert", "advertisement", "advertising", "commercial", "commercials", "ad", "ads",
        "реклама", "jingle", "джингл", "station id", "id", "news", "новости", "live", "в эфире", "on air", "nothing playing", "null",
        "n/a", "untitled", "stream", "radio",
    };

    /// <summary>
    /// The text as the screens show it: «Кино - Группа крови».
    /// </summary>
    public string Display => Artist is null ? Title : Artist + Separator + Title;

    /// <summary>
    /// Reads the title of a metadata block of the stream (<c>StreamTitle='...';StreamUrl='...';</c>). The text is UTF-8, or a single-byte
    /// encoding that old servers use (cp1251 for Cyrillic, Latin-1 otherwise).
    /// </summary>
    /// <param name="block">
    /// The bytes of the block without its length byte; trailing zero bytes are ignored.
    /// </param>
    /// <param name="stationName">
    /// The name of the station: a station that sends its own name sends no track.
    /// </param>
    /// <returns>
    /// The track, or <see langword="null"/> when the block names none.
    /// </returns>
    public static IcyTitle? FromBlock(ReadOnlySpan<byte> block, string? stationName)
    {
        var end = block.IndexOf((byte)0);
        if (end >= 0)
            block = block[..end];
        return Parse(StreamTitle(Decode(block)), stationName);
    }

    /// <summary>
    /// Extracts the value of <c>StreamTitle</c> from the text of a block.
    /// </summary>
    /// <param name="text">
    /// The text of the block.
    /// </param>
    /// <returns>
    /// The value, or <see langword="null"/> when the block has no title.
    /// </returns>
    public static string? StreamTitle(string text)
    {
        const string key = "StreamTitle='";
        var start = text.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return null;
        start += key.Length;
        // The value ends with «';»; a quote inside the title («Guns N' Roses») is not its end.
        var stop = text.IndexOf("';", start, StringComparison.Ordinal);
        if (stop < 0)
            stop = text.LastIndexOf('\'') is var quote && quote >= start ? quote : text.Length;
        return text[start..stop];
    }

    /// <summary>
    /// Reads «исполнитель - название» the station sent. Empty texts, the name of the station, addresses and the usual fillers between
    /// tracks are not a track.
    /// </summary>
    /// <param name="raw">
    /// The text of <c>StreamTitle</c>.
    /// </param>
    /// <param name="stationName">
    /// The name of the station.
    /// </param>
    /// <returns>
    /// The track, or <see langword="null"/>.
    /// </returns>
    public static IcyTitle? Parse(string? raw, string? stationName)
    {
        if (raw is null)
            return null;
        var text = Clean(raw);
        if (text.Length == 0 || IsFiller(text, stationName))
            return null;
        if (text.Length > MaxLength)
            text = text[..MaxLength].TrimEnd();

        var split = text.IndexOf(Separator, StringComparison.Ordinal);
        if (split > 0)
        {
            var artist = text[..split].Trim();
            var title = text[(split + Separator.Length)..].Trim();
            if (artist.Length > 0 && title.Length > 0 && !IsFiller(artist, stationName) && !IsFiller(title, stationName))
                return new IcyTitle(artist, title);
            var rest = artist.Length > 0 && !IsFiller(artist, stationName) ? artist : title;
            return rest.Length == 0 || IsFiller(rest, stationName) ? null : new IcyTitle(null, rest);
        }

        return new IcyTitle(null, text);
    }

    private static string Clean(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        foreach (var c in raw)
            builder.Append(char.IsControl(c) ? ' ' : c);
        var text = builder.ToString().Trim().Trim('-', '–', ' ').Trim();
        while (text.Contains("  ", StringComparison.Ordinal))
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        return text;
    }

    private static bool IsFiller(string text, string? stationName)
    {
        var value = text.Trim();
        if (value.Length == 0 || Placeholders.Contains(value))
            return true;
        if (stationName is { Length: > 0 } name && string.Equals(value, name.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            return true;
        // Advertising inserts of stream servers («adw_ad='true'», «adContext=...»).
        if (value.StartsWith("adw_", StringComparison.OrdinalIgnoreCase) || value.Contains("adContext", StringComparison.OrdinalIgnoreCase))
            return true;
        return !value.Any(char.IsLetterOrDigit);
    }

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var latin = Encoding.Latin1.GetString(bytes);
            return LegacyCyrillicDecoder.LooksLikeMojibake(latin) && LegacyCyrillicDecoder.TryDecode(latin) is { } cyrillic ? cyrillic : latin;
        }
    }
}
