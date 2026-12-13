using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PocketMusic.Core.Acquisition;

namespace PocketMusic.Core.Sources.Soulseek;

/// <summary>
/// One file another phone with this app shares in Soulseek, as a link of the app's own scheme carries it. A link comes from a message of
/// someone else: <see cref="Parse"/> checks everything in it, and the path stays a name on the other phone, never a path on this one.
/// </summary>
/// <param name="User">
/// The Soulseek name of the owner of the file.
/// </param>
/// <param name="Path">
/// The path in the shared collection.
/// </param>
/// <param name="Size">
/// The size in bytes.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist, when the file has one.
/// </param>
/// <param name="Album">
/// The album, when the file has one.
/// </param>
/// <param name="DurationMs">
/// The duration, when it is known.
/// </param>
public sealed partial record SoulseekLink(string User, string Path, long Size, string Title, string? Artist = null, string? Album = null, long? DurationMs = null)
{
    /// <summary>
    /// The scheme of the links of the app.
    /// </summary>
    public const string Scheme = "pocketmusic";

    private const string Start = Scheme + "://soulseek?";
    private const int MaxAddress = 12_000;
    private const int MaxUser = 100;
    private const int MaxPath = 1_500;
    private const int MaxName = 300;
    private const long MaxSize = 4L * 1024 * 1024 * 1024;
    private const long MaxDuration = 24 * 60 * 60 * 1000;

    // A link keeps only unreserved characters and percent signs, so a messenger neither cuts it nor takes a part of it for markup.
    [GeneratedRegex("""(?<![\w./-])pocketmusic://soulseek\?[A-Za-z0-9%&=.+~_-]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex Addresses();

    /// <summary>
    /// The address that goes into a message. The number stands last: a full stop after the link does not change it.
    /// </summary>
    public string Address
    {
        get
        {
            var address = new StringBuilder(Start).Append("user=").Append(Escape(User)).Append("&path=").Append(Escape(Path)).Append("&title=").Append(Escape(Cut(Title)));
            if (!string.IsNullOrWhiteSpace(Artist))
                address.Append("&artist=").Append(Escape(Cut(Artist)));
            if (!string.IsNullOrWhiteSpace(Album))
                address.Append("&album=").Append(Escape(Cut(Album)));
            if (DurationMs is > 0 and <= MaxDuration)
                address.Append("&ms=").Append(DurationMs.Value.ToString(CultureInfo.InvariantCulture));
            return address.Append("&size=").Append(Size.ToString(CultureInfo.InvariantCulture)).ToString();
        }
    }

    internal SoulseekHit Hit => new(new(User, false, 0, 0), new(Path, Size));

    /// <summary>
    /// Reads a link.
    /// </summary>
    /// <param name="address">
    /// The address, without anything around it.
    /// </param>
    /// <returns>
    /// The file, or <see langword="null"/> when the link names none or anything in it is not what the app writes.
    /// </returns>
    public static SoulseekLink? Parse(string? address)
    {
        if (address is null || address.Length > MaxAddress || Addresses().Match(address) is not { Success: true } match || match.Length != address.Length)
            return null;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in address[Start.Length..].Split('&'))
        {
            var split = part.IndexOf('=');
            if (split <= 0 || !values.TryAdd(part[..split], Uri.UnescapeDataString(part[(split + 1)..])))
                return null;
        }

        if (!Text("user", MaxUser, out var user) || user is null || !Text("path", MaxPath, out var path) || path is null || !IsSharedPath(path) ||
            !Text("title", MaxName, out var title) || !Text("artist", MaxName, out var artist) || !Text("album", MaxName, out var album) ||
            Number("size", MaxSize) is not { } size)
            return null;

        return new(user, path, size, title ?? System.IO.Path.GetFileNameWithoutExtension(SoulseekPaths.Name(path)), artist, album, Number("ms", MaxDuration));

        // An absent or blank value is null; one that is too long or holds control characters makes the link invalid.
        bool Text(string key, int limit, out string? value)
        {
            value = values.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw : null;
            return value is null || value.Length <= limit && !value.Any(IsControl);
        }

        long? Number(string key, long limit) => values.TryGetValue(key, out var raw) &&
            long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 && number <= limit ? number : null;
    }

    /// <summary>
    /// The download of exactly this file, like the one of a copy from the search.
    /// </summary>
    internal DownloadRequest Request()
    {
        var hit = Hit;
        var parsed = SoulseekPaths.Parse(hit.File, DurationMs);
        return new(DownloadKind.Track, new DownloadItem(SourceIds.Soulseek, SoulseekReference.Id(hit), SoulseekReference.Address(hit), Title, Artist, Album,
            ExpectedDurationMs: DurationMs, ExpectedSize: Size, Quality: parsed.Quality)
        {
            Link = new(LinkType.Track, Matched: true),
        }, Candidates: [SoulseekSearch.Candidate(hit, DurationMs)]);
    }

    private static bool IsSharedPath(string path) => SoulseekPaths.IsAudio(path) && !path.Contains('/') &&
        path.Split('\\') is { Length: > 1 } parts && parts.All(part => part.Length > 0 && part is not ("." or ".."));

    private static bool IsControl(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';

    private static string Cut(string text)
    {
        text = new string(text.Where(c => !IsControl(c)).ToArray()).Trim();
        if (text.Length <= MaxName)
            return text;
        return text[..(char.IsHighSurrogate(text[MaxName - 1]) ? MaxName - 1 : MaxName)];
    }

    // Some messengers take a pair of underscores or tildes for markup.
    private static string Escape(string value) => Uri.EscapeDataString(value).Replace("_", "%5F", StringComparison.Ordinal).Replace("~", "%7E", StringComparison.Ordinal);
}
