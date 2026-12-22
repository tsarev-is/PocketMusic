using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Sources.Soulseek;

public sealed record SoulseekFile(string Path, long Size, int? Seconds = null, int? Bitrate = null, int? Bits = null);
public sealed record SoulseekPeer(string Name, bool FreeSlot, int QueueLength, int Speed)
{
    internal double Availability => (FreeSlot ? 0.5 : 0) +
        0.5 / (1 + Math.Max(0, QueueLength) + 1 - Math.Atan(Math.Max(0, Speed) / 100_000d) / Math.PI);

    /// <summary>
    /// Gets the slot, the queue and the speed in KB/s, as the federated search weighs and shows the availability of every copy.
    /// </summary>
    public PeerState State => new(FreeSlot, QueueLength, Speed / 1024d);
}
public sealed record SoulseekHit(SoulseekPeer Peer, SoulseekFile File);
public sealed record SoulseekTrack(string Folder, string Extension, string Title, string? Artist, string? Album,
    int? Year, int? Disc, int? Number, IReadOnlyList<string> Labels, long? DurationMs, int? Bitrate, bool Estimated, bool Suspicious)
{
    public bool Recognized => Artist is not null || Album is not null || Number is not null;

    public string Quality => Extension.ToUpperInvariant() + (Bitrate is { } rate ? $" {(Estimated ? "≈" : "")}{rate}" : "");
}

public static partial class SoulseekPaths
{
    private static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
        { "mp3", "flac", "m4a", "aac", "ogg", "opus", "webm" };

    public static string Folder(string path) => path[..(path.LastIndexOfAny(['\\', '/']) + 1)].TrimEnd('\\', '/');

    public static string Name(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];

    public static string ReleaseFolder(string path)
    {
        var folder = Folder(path);
        return DiscFolder().IsMatch(Name(folder)) ? Folder(folder) : folder;
    }

    internal static bool IsReleaseDirectory(string folder, string release)
    {
        folder = folder.TrimEnd('\\', '/').Replace('/', '\\');
        release = release.TrimEnd('\\', '/').Replace('/', '\\');
        return folder == release || Folder(folder) == release && DiscFolder().IsMatch(Name(folder));
    }

    public static bool IsAudio(string path) => Audio.Contains(System.IO.Path.GetExtension(path).TrimStart('.'));

    public static SoulseekTrack Parse(SoulseekFile file, long? expectedDuration = null)
    {
        var folder = Folder(file.Path);
        var directory = folder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var title = System.IO.Path.GetFileNameWithoutExtension(Name(file.Path));
        var extension = System.IO.Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant();
        var number = TrackPrefix().Match(title);
        if (IsArtist(number, title, directory))
            number = Match.Empty;
        if (number.Success)
            title = title[number.Length..].Trim();

        var parts = ArtistSeparator().Split(title, 2);
        var discFolder = directory.Length > 0 ? DiscFolder().Match(directory[^1]) : Match.Empty;
        var albumIndex = directory.Length - (discFolder.Success ? 2 : 1);
        var album = albumIndex >= 1 ? directory[albumIndex] : null;
        var year = AlbumYear().Match(album ?? "");
        if (year.Success)
            album = album![year.Length..];
        var labels = FormatLabel().Matches(album ?? "").Select(m => m.Value.ToUpperInvariant()).Distinct().ToArray();
        if (album is not null)
            album = FormatGroup().Replace(album, "").Trim();
        var duration = file.Seconds is > 0 ? file.Seconds.Value * 1000L : expectedDuration is > 0 ? expectedDuration : null;
        var estimated = file.Bitrate is not > 0 && duration is not null && file.Size > 0;
        var rate = file.Bitrate is > 0 ? file.Bitrate : estimated
            ? (int?)Math.Clamp(Math.Round(file.Size * 8d / duration!.Value), 1, int.MaxValue) : null;
        var mbPerMinute = duration is { } ms ? file.Size * .06 / ms : (double?)null;
        var suspicious = mbPerMinute is { } size && (extension switch
        {
            "mp3" when file.Bitrate is >= 300 || labels.Contains("320") => size is < 1.6 or > 3.36,
            "flac" when file.Bits is >= 24 || labels.Any(l => l.StartsWith("24-", StringComparison.Ordinal)) => size is < 3.2 or > 24,
            "flac" => size is < 3.2 or > 12,
            _ => false,
        });
        return new(folder, extension, parts[^1], parts.Length == 2 ? parts[0] : albumIndex >= 1 ? directory[albumIndex - 1] : null,
            string.IsNullOrWhiteSpace(album) ? null : album, Int(year.Groups["year"]),
            Int(number.Groups["disc"]) ?? Int(discFolder.Groups["disc"]), Int(number.Groups["track"]),
            labels, duration, rate, estimated, suspicious);
    }

    private static int? Int(Group group) => int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    // A letter with a number is the side of a record and the track on it: «A1», «B2», «A10». It is an artist when no record has so many sides or
    // tracks («U2 - One», «M83 - Midnight City»), or when a folder above bears the same name («D12\Devils Night\D12 - My Band»). Folders that
    // speak of a record leave it a side: a box of them goes beyond «P».
    private static bool IsArtist(Match prefix, string title, string[] directory)
    {
        if (prefix.Groups["side"] is not { Success: true } side || Int(prefix.Groups["track"]) is not { } track)
            return false;
        var name = title[..(side.Length + prefix.Groups["track"].Length)];
        var separator = ArtistSeparator().Match(title);
        return separator.Success && separator.Index == name.Length && !directory.Any(RecordFolder().IsMatch) &&
            (char.ToUpperInvariant(name[0]) > 'P' || track > 20 || directory.Contains(name, StringComparer.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"^(?:(?<disc>\d{1,2})[-.]|(?<side>[A-Z]))?(?<track>\d{1,3})(?:[. _-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex TrackPrefix();

    [GeneratedRegex(@"\b(?:Vinyl|(?:\d+ ?x? ?)?LPs?|Box ?Set|Side[ _-]?[A-Z0-9]{1,2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex RecordFolder();

    [GeneratedRegex(@"^(?:CD|Disc|Disk)[ _-]*(?<disc>\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex DiscFolder();

    // A year with nothing but brackets after it is the name of the album: «1989 (Deluxe)».
    [GeneratedRegex(@"^\[?(?<year>(?:19|20)\d{2})\]?(?!(?:[ ._-]*[\[(][^\])]*[\])])+\s*$)[ ._-]+")]
    private static partial Regex AlbumYear();

    [GeneratedRegex(@"\s+[-–—]\s+")]
    internal static partial Regex ArtistSeparator();

    [GeneratedRegex(@"\b(?:FLAC|MP3|(?:16|24)[-/](?:44(?:\.1)?|48|88|96|192)|320|WEB|Vinyl|CD)\b", RegexOptions.IgnoreCase)]
    private static partial Regex FormatLabel();

    [GeneratedRegex(@"\s*[\[(](?:FLAC|MP3|16[-/]|24[-/]|320|WEB|Vinyl|CD)[^\])]*[\])]", RegexOptions.IgnoreCase)]
    private static partial Regex FormatGroup();
}

public sealed partial record SoulseekQuery(string? Artist, string Title, string? Album = null)
{
    internal static SoulseekQuery FromText(string text)
    {
        var parts = SoulseekPaths.ArtistSeparator().Split(RecordingMatcher.CleanEdition(text), 2);
        return new(parts.Length == 2 ? parts[0] : null, parts[^1]);
    }

    internal IEnumerable<(IReadOnlyList<string> Spellings, Func<SoulseekTrack, SoulseekFile, bool> Matches)> Steps()
    {
        var artist = Normalize(Artist, keepShort: true);
        // A title of short words alone («Go») is not asked for, and it still has to be in the answers.
        var title = Normalize(Title, keepShort: true);
        var album = Normalize(Album);
        var requested = (RecordingMatcher.VersionOf(Title) | RecordingMatcher.VersionOf(Album)) & ~RecordingVersion.Remaster;
        bool MatchesVersion(SoulseekTrack track) =>
            ((RecordingMatcher.VersionOf(track.Title) | RecordingMatcher.VersionOf(track.Album)) & ~RecordingVersion.Remaster) == requested;

        yield return (Spellings(Artist, Title),
            (track, file) => MatchesVersion(track) && MatchesWords(artist, track.Artist, file.Path) && MatchesWords(title, track.Title, file.Path));
        if (artist.Length > 0 && title.Length > 0)
        {
            yield return (Spellings(Artist, null), (track, file) => MatchesVersion(track) && MatchesWords(title, track.Title, file.Path));
            yield return (Spellings(null, Title), (track, file) => MatchesVersion(track) && MatchesWords(artist, track.Artist, file.Path));
        }
        if (album.Length > 0)
            yield return (Spellings(null, Album), (track, file) => MatchesVersion(track) && MatchesWords(title, track.Title, file.Path));
    }

    internal static IReadOnlyList<string> Variants(string text) => FromText(text).Steps().First().Spellings;

    // A peer compares the words as they are written in its files, so «Trümmerkönig» does not answer to «trummerkonig» and the other way
    // round: both are asked for, and a Cyrillic name in Latin letters too.
    private static IReadOnlyList<string> Spellings(string? artist, string? title)
    {
        static string Join(string first, string second) => string.Join(' ', new[] { first, second }.Where(text => text.Length > 0));

        var plain = Join(Normalize(artist, keepShort: true), Normalize(title));
        if (plain.Length == 0)
            return [];
        var spellings = new List<string> { plain };
        if (TranslitKey.HasCyrillic(plain))
            spellings.Add(TranslitKey.Romanize(plain));
        spellings.Add(Join(Filter(Written(artist), keepShort: true), Filter(Written(title))));
        return [.. spellings.Distinct(StringComparer.Ordinal)];
    }

    // The words with the marks over their letters, in place of the plain letters of the search index.
    private static string Written(string? text)
    {
        var clean = RecordingMatcher.CleanEdition(text ?? "").Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var written = new StringBuilder(clean.Length);
        foreach (var letter in clean)
        {
            if (letter is not ('\'' or '’' or '‘' or '`' or '"'))
                written.Append(char.IsLetterOrDigit(letter) || char.GetUnicodeCategory(letter) == UnicodeCategory.NonSpacingMark ? letter : ' ');
        }

        return written.ToString();
    }

    private static string Normalize(string? text, bool keepShort = false)
    {
        return Filter(TextNormalizer.Normalize(RecordingMatcher.CleanEdition(text ?? "")), keepShort);
    }

    private static string Filter(string text, bool keepShort = false)
    {
        var words = TextNormalizer.Words(text);
        var filtered = words.Where(word => word.Length >= 3 || word.All(char.IsDigit)).ToArray();
        return string.Join(' ', keepShort && filtered.Length == 0 ? words : filtered);
    }

    internal static bool Matches(string? expected, string? value, string? path = null) =>
        MatchesWords(Normalize(expected, keepShort: true), value, path);

    private static bool MatchesWords(string normalized, string? value, string? path)
    {
        if (normalized.Length == 0)
            return true;
        var found = TextNormalizer.Words(TranslitKey.Compute(value + " " + path)).ToHashSet(StringComparer.Ordinal);
        return TextNormalizer.Words(TranslitKey.Compute(normalized)).All(found.Contains);
    }
}

public static class SoulseekReference
{
    public static string Id(SoulseekHit hit) => Encode(hit.Peer.Name) + "." + Encode(hit.File.Path);

    public static string Address(SoulseekHit hit) =>
        "soulseek:" + Id(hit) + ":" + hit.File.Size.ToString(CultureInfo.InvariantCulture);

    public static SoulseekHit? Read(string? address)
    {
        if (address?.Split(':') is not ["soulseek", var id, var length] ||
            !long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || ReadId(id) is not { } file)
            return null;
        return new(new(file.Peer, false, 0, 0), new(file.Path, size));
    }

    /// <summary>
    /// Reads the name of the user and the path of their file from an ID.
    /// </summary>
    public static (string Peer, string Path)? ReadId(string id)
    {
        if (id.Split('.') is not [var peer, var path])
            return null;
        try
        {
            return (Decode(peer), Decode(path));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Encode(string value) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(value));
    private static string Decode(string value) => Encoding.UTF8.GetString(Base64Url.DecodeFromChars(value));

    internal static IOrderedEnumerable<SoulseekHit> Order(IEnumerable<SoulseekHit> hits) => hits
        .OrderByDescending(h => h.Peer.FreeSlot).ThenBy(h => h.Peer.QueueLength).ThenByDescending(h => h.Peer.Speed);
}
