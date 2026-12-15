using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Core.Sharing;

/// <summary>
/// The link of a shared track on the site of the app. Messengers open only web addresses, so the track rides behind the «#» of a page of
/// the site in a short code: the source and what finds the track in it. The page hands the link to the app with one press (or Android
/// does it at once when the owner of the phone allowed the app the links of the site) and otherwise tells where the track is and where to
/// get the app. What stands behind the «#» never leaves the phone that opens the link.
/// </summary>
/// <remarks>
/// The first character of the code names the source: <c>y</c> a video of YouTube Music, <c>Y</c> of YouTube, <c>s</c> a track of SoundCloud by
/// its number, <c>S</c> by its page, <c>b</c> a track of Bandcamp, <c>f</c> a file of another phone in Soulseek (its fields, packed).
/// </remarks>
public static partial class ShareLinks
{
    /// <summary>
    /// The host of the site of the app (the pages of its repository).
    /// </summary>
    public const string Host = "tsarev-is.github.io";

    /// <summary>
    /// The page of a shared track on the site.
    /// </summary>
    public const string PathPrefix = "/PocketMusic/t";

    private const string Start = "https://" + Host + PathPrefix + "/#";
    private const int MaxCode = 4_000;
    private const int MaxFields = 8_192;

    // Only the characters of the codes follow the «#», so a messenger takes the whole link and nothing around it.
    [GeneratedRegex("""(?<![\w./-])https://tsarev-is\.github\.io/PocketMusic/t/?#[A-Za-z0-9_./-]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Addresses();

    [GeneratedRegex("""^https://music\.youtube\.com/watch\?v=([A-Za-z0-9_-]{11})$""")]
    private static partial Regex YouTubeMusic();

    [GeneratedRegex("""^https://www\.youtube\.com/watch\?v=([A-Za-z0-9_-]{11})$""")]
    private static partial Regex YouTube();

    [GeneratedRegex("""^https://api\.soundcloud\.com/tracks/([0-9]{1,20})$""")]
    private static partial Regex SoundCloudNumber();

    [GeneratedRegex("""^https://soundcloud\.com/([A-Za-z0-9_-]{1,100}/[A-Za-z0-9_-]{1,200})$""")]
    private static partial Regex SoundCloudPage();

    // The mark behind the «#» of a Bandcamp page carries the numbers its download needs; the page alone is a track too.
    [GeneratedRegex("""^https://([a-z0-9-]{1,63})\.bandcamp\.com/track/([A-Za-z0-9_-]{1,200})(?:#pocketmusic=([0-9]{1,20}(?:\.[0-9]{1,20}){1,2}))?$""")]
    private static partial Regex Bandcamp();

    [GeneratedRegex("""^([a-z0-9-]{1,63})/([A-Za-z0-9_-]{1,200})((?:\.[0-9]{1,20}){2,3})?$""")]
    private static partial Regex BandcampCode();

    /// <summary>
    /// The link of the site for a track.
    /// </summary>
    /// <param name="address">
    /// The page of the track (as <see cref="SharedPages"/> gives it) or the address of its file.
    /// </param>
    /// <returns>
    /// The link, or <see langword="null"/> for an address no code is made for.
    /// </returns>
    public static string? Wrap(string address) => Code(address) is { } code ? Start + code : null;

    /// <summary>
    /// The address a link of the site carries.
    /// </summary>
    /// <param name="link">
    /// Any address; a link comes from a message of someone else, so everything in it is checked.
    /// </param>
    /// <returns>
    /// The page of the track or the address of a file of the app, or <see langword="null"/> for anything else.
    /// </returns>
    public static string? Unwrap(string? link)
    {
        if (link is null || link.Length > MaxCode || !Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.TrimEnd('/') != PathPrefix)
        {
            return null;
        }

        // «Открыть в Pocket Music» of the page of the site hands the code over in «?c=»: an address the browser gives to the app keeps no «#».
        var code = uri.Fragment.Length > 1 ? uri.Fragment[1..]
            : uri.Query.TrimStart('?').Split('&').FirstOrDefault(part => part.StartsWith("c=", StringComparison.Ordinal))?[2..] ?? "";
        if (code.Length < 2)
        {
            return null;
        }

        var rest = code[1..];
        return code[0] switch
        {
            'y' when YouTubeId(rest) => "https://music.youtube.com/watch?v=" + rest,
            'Y' when YouTubeId(rest) => "https://www.youtube.com/watch?v=" + rest,
            's' when rest.Length <= 20 && rest.All(char.IsAsciiDigit) => "https://api.soundcloud.com/tracks/" + rest,
            'S' when SoundCloudPage().IsMatch("https://soundcloud.com/" + rest) => "https://soundcloud.com/" + rest,
            'b' when BandcampCode().Match(rest) is { Success: true } bandcamp => "https://" + bandcamp.Groups[1].Value + ".bandcamp.com/track/" + bandcamp.Groups[2].Value +
                (bandcamp.Groups[3].Success ? "#pocketmusic=" + bandcamp.Groups[3].Value[1..] : ""),
            'f' => File(rest)?.Address,
            _ => null,
        };
    }

    /// <summary>
    /// Puts the address in place of every link of the site in a text, so that the text reads as if the address had been sent.
    /// </summary>
    /// <param name="text">
    /// A message.
    /// </param>
    /// <returns>
    /// The text with the addresses.
    /// </returns>
    public static string UnwrapAll(string text) =>
        text.Contains(Host, StringComparison.OrdinalIgnoreCase) ? Addresses().Replace(text, m =>
        {
            // The full stop that ends a sentence after the link is no part of it: no code ends with one.
            var link = m.Value.TrimEnd('.');
            return Unwrap(link) is { } address ? address + m.Value[link.Length..] : m.Value;
        }) : text;

    private static string? Code(string address)
    {
        if (YouTubeMusic().Match(address) is { Success: true } music)
            return "y" + music.Groups[1].Value;
        if (YouTube().Match(address) is { Success: true } video)
            return "Y" + video.Groups[1].Value;
        if (SoundCloudNumber().Match(address) is { Success: true } number)
            return "s" + number.Groups[1].Value;
        if (SoundCloudPage().Match(address) is { Success: true } page)
            return "S" + page.Groups[1].Value;
        if (Bandcamp().Match(address) is { Success: true } bandcamp)
            return "b" + bandcamp.Groups[1].Value + "/" + bandcamp.Groups[2].Value + (bandcamp.Groups[3].Success ? "." + bandcamp.Groups[3].Value : "");
        return SoulseekLink.Parse(address) is { } file ? "f" + Pack(file) : null;
    }

    private static bool YouTubeId(string id) => id.Length == 11 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    // The fields of a file one per line (no field of a valid link has a line break), deflated: a path of Cyrillic names takes about a third.
    private static string Pack(SoulseekLink file)
    {
        var fields = string.Join('\n', file.User, file.Path, file.Size.ToString(CultureInfo.InvariantCulture), file.Title, file.Artist ?? "", file.Album ?? "",
            file.DurationMs?.ToString(CultureInfo.InvariantCulture) ?? "");
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            deflate.Write(Encoding.UTF8.GetBytes(fields));
        }

        return Convert.ToBase64String(packed.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    // Read back by the rules of SoulseekLink: what it would not write is no file.
    private static SoulseekLink? File(string code)
    {
        if (code.Length == 0 || code.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            return null;

        try
        {
            var base64 = code.Replace('-', '+').Replace('_', '/');
            var bytes = Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
            using var deflate = new DeflateStream(new MemoryStream(bytes), CompressionMode.Decompress);
            var buffer = new byte[MaxFields + 1];
            var read = 0;
            while (read < buffer.Length && deflate.Read(buffer, read, buffer.Length - read) is > 0 and var count)
                read += count;
            if (read > MaxFields)
                return null;

            var fields = new UTF8Encoding(false, true).GetString(buffer, 0, read).Split('\n');
            if (fields.Length != 7 || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                return null;

            long? duration = fields[6].Length == 0 ? null
                : long.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ? ms : -1;
            if (duration < 0)
                return null;

            var file = new SoulseekLink(fields[0], fields[1], size, fields[3], fields[4].Length == 0 ? null : fields[4], fields[5].Length == 0 ? null : fields[5], duration);
            return SoulseekLink.Parse(file.Address) == file ? file : null;
        }
        catch (Exception exception) when (exception is FormatException or InvalidDataException or DecoderFallbackException or ArgumentException)
        {
            return null;
        }
    }
}
