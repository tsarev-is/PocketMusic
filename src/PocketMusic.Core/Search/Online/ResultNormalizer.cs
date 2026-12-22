using System.Text.RegularExpressions;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// A network recording after cleaning: what it is called, who made it, and which version it names.
/// </summary>
/// <param name="Raw">
/// The result as the source gave it.
/// </param>
/// <param name="Title">
/// The title without noise or the version notes shown as labels.
/// </param>
/// <param name="Artists">
/// The artists, with the guests of «feat.» moved in from the title.
/// </param>
/// <param name="Version">
/// The version the title names.
/// </param>
public sealed record NormalizedCopy(RawResult Raw, string Title, IReadOnlyList<string> Artists, RecordingVersion Version)
{
    /// <summary>
    /// The MBID of the recording, when a remembered MusicBrainz answer names it.
    /// </summary>
    public string? Mbid { get; init; }

    public bool MatchesMusicLink { get; init; }
    public string? TargetIsrc { get; init; }

    /// <summary>
    /// Every name the copy gives for its artist: the tags, the file name and the folders of the path. Stage 1 takes the best of them.
    /// </summary>
    public IReadOnlyList<string> ArtistFields { get; init; } = [];

    /// <summary>
    /// The album the folder of the file names, when the source gives a path.
    /// </summary>
    public string? FolderAlbum { get; init; }

    /// <summary>
    /// The canonical duration of the recording from a remembered MusicBrainz answer, when known.
    /// </summary>
    public long? CanonicalDurationMs { get; init; }

    /// <summary>
    /// Whether the duration differs from the canonical one by more than 15 %: «длительность отличается»; such a copy is not taken as the
    /// same version without the owner.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool DurationDiffers => CanonicalDurationMs is > 0 && Raw.DurationMs is { } ms &&
        Math.Abs(ms - CanonicalDurationMs.Value) > CanonicalDurationMs.Value * ResultNormalizer.DurationDifference;

    internal NormalizedCopy WithIdentity(string? mbid, long? canonicalMs)
    {
        var copy = this with { Mbid = mbid, CanonicalDurationMs = canonicalMs };
        return copy.DurationDiffers ? copy with { Mbid = null } : copy;
    }

    /// <summary>
    /// The names stage 1 compares: <see cref="ArtistFields"/> and the cleaned artists.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> AllArtistNames => Artists.Concat(ArtistFields).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>
    /// The reference of the copy: <c>Source:Id</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Ref => Raw.Ref;

    /// <summary>
    /// Whether the duration is known, so that it could be compared.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool DurationKnown => Raw.DurationMs is not null;
}

/// <summary>
/// Cleans the titles and credits of network results: noise out, version marks and guests kept as data.
/// </summary>
public static partial class ResultNormalizer
{
    /// <summary>
    /// Cleans one recording.
    /// </summary>
    /// <param name="raw">
    /// The result.
    /// </param>
    /// <returns>
    /// The cleaned copy.
    /// </returns>
    public static NormalizedCopy Normalize(RawResult raw)
    {
        PathParts? file = raw.FilePath is { Length: > 0 } path ? ReadPath(path) : null;
        // A file without tags is called by its name: the number and the extension go, the artist before the dash is the artist.
        var named = file is not null && (raw.Title.Trim().Length == 0 || SameName(raw.Title, file.Value.FileName));
        var title = Clean(named ? file!.Value.Title : raw.Title);
        // The version is read from the title without the noise: «[4K Remaster]» is the picture of a video, not a remastered recording.
        var cleaned = title;
        var artists = raw.Artists.Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
        if (raw.ArtistIsChannel)
        {
            (var credit, title) = UploadTitle.Read(title, Split);
            if (credit is not null)
                artists = SplitNames(credit);
        }
        else if (artists.Count == 0 && file?.FileArtist is { } fileArtist)
        {
            artists = SplitNames(fileArtist);
        }
        else if (artists.Count == 0 && file is null)
        {
            // A file without tags: «Исполнитель - Песня».
            (var credit, title) = UploadTitle.Read(title, Split);
            if (credit is not null)
                artists = SplitNames(credit);
        }

        if (artists.Count == 0 && file?.FolderArtist is { } folderArtist)
            artists = [folderArtist];

        var guests = new List<string>();
        title = Guests().Replace(title, m =>
        {
            guests.AddRange(SplitNames(m.Groups["names"].Value));
            return string.Empty;
        }).Trim();
        foreach (var guest in guests)
        {
            if (!artists.Contains(guest, StringComparer.OrdinalIgnoreCase))
                artists.Add(guest);
        }

        title = Quoted().Replace(title, "$1").Trim();
        if (title.Length == 0)
            title = raw.Title.Trim();
        var fields = new List<string>();
        if (file is { } f)
        {
            if (f.FileArtist is { } a1)
                fields.AddRange(SplitNames(a1));
            if (f.FolderArtist is { } a2)
                fields.Add(a2);
        }

        // The version is read before the title is shown: «Песня (концерт)» is «Песня» with the label LIVE, not both.
        var version = RecordingMatcher.VersionOf(cleaned) | RecordingMatcher.VersionOf(title);
        title = WithoutVersionMarks(title);
        return new NormalizedCopy(raw, title, artists, version)
        {
            ArtistFields = fields.Where(n => !artists.Contains(n, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            FolderAlbum = file?.FolderAlbum,
        };
    }

    /// <summary>
    /// The share of the canonical duration from which a copy is marked «длительность отличается».
    /// </summary>
    public const double DurationDifference = 0.15;

    /// <summary>
    /// What a path of a file tells.
    /// </summary>
    /// <param name="FileName">
    /// The name of the file with its extension.
    /// </param>
    /// <param name="Title">
    /// The title from the name: no number, no extension, no artist before a dash.
    /// </param>
    /// <param name="FileArtist">
    /// The artist before a dash in the name, or <see langword="null"/>.
    /// </param>
    /// <param name="FolderArtist">
    /// The artist the folders name, or <see langword="null"/>.
    /// </param>
    /// <param name="FolderAlbum">
    /// The album the folder of the file names, or <see langword="null"/>.
    /// </param>
    public readonly record struct PathParts(string FileName, string Title, string? FileArtist, string? FolderArtist, string? FolderAlbum);

    /// <summary>
    /// Reads a path of a Soulseek share.
    /// </summary>
    /// <param name="path">
    /// The path: folders separated by <c>\</c> or <c>/</c>, the file name last.
    /// </param>
    /// <returns>
    /// The parts.
    /// </returns>
    public static PathParts ReadPath(string path)
    {
        var parts = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var fileName = parts.Length > 0 ? parts[^1] : path.Trim();
        var title = StripFile(fileName);
        string? fileArtist = null;
        if (Split(title) is var (left, right))
        {
            // «01 - Artist - Title», «Artist - Title», but not «Album - 01 - Title».
            fileArtist = left;
            title = StripNumber(right);
        }

        string? folderArtist = null;
        string? folderAlbum = null;
        var folders = parts.Length > 1 ? parts[..^1].Where(p => !Generic().IsMatch(p) && !p.StartsWith('@')).ToList() : [];
        if (folders.Count > 0)
        {
            var album = folders[^1];
            if (Split(FolderNoise().Replace(album, " ").Trim()) is var (folderLeft, folderRight) && !YearOnly().IsMatch(folderLeft))
            {
                // «Artist - Album (2007)».
                folderArtist = folderLeft;
                folderAlbum = CleanFolder(folderRight);
            }
            else
            {
                folderAlbum = CleanFolder(album);
                if (folders.Count > 1)
                    folderArtist = CleanFolder(folders[^2]);
            }
        }

        return new PathParts(fileName, title.Length == 0 ? fileName : title, Blank(fileArtist), Blank(folderArtist), Blank(folderAlbum));
    }

    // The marks a label shows go from the title: a bracket or a dashed tail that is a version («(Live)», « - Live at Glastonbury»). A
    // change of speed stays, its label does not tell slowed from sped up.
    internal static string WithoutVersionMarks(string title)
    {
        var text = Brackets().Replace(title, m => Shown(m.Groups["inner"].Value) ? string.Empty : m.Value);
        var tail = DashedTail().Match(text);
        if (tail.Success && Shown(tail.Groups["tail"].Value))
            text = text[..tail.Index];
        text = Spaces().Replace(text, " ").Trim();
        return text.Length == 0 ? title : text;
    }

    private static bool Shown(string text)
    {
        var version = RecordingMatcher.VersionOf(text);
        return version != RecordingVersion.Original && (version & RecordingVersion.Altered) == 0;
    }

    [GeneratedRegex(@"\s+[-–—]\s+(?<tail>[^-–—]+)$")]
    private static partial Regex DashedTail();

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static bool SameName(string title, string fileName) =>
        string.Equals(title.Trim(), fileName.Trim(), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(title.Trim(), Extension().Replace(fileName, "").Trim(), StringComparison.OrdinalIgnoreCase);

    // The name of a file without its extension and its number: «06 - Reckoner.flac» -> «Reckoner».
    private static string StripFile(string name)
    {
        var text = Extension().Replace(name.Trim(), "");
        text = text.Replace('_', ' ');
        return StripNumber(text).Trim();
    }

    private static string StripNumber(string text) => TrackNumber().Replace(text, "").Trim();

    private static string CleanFolder(string folder)
    {
        var text = FolderNoise().Replace(folder, " ");
        text = LeadingYear().Replace(text, "");
        return Spaces().Replace(text, " ").Trim(' ', '-', '–', '—', '.');
    }

    private static string Clean(string title)
    {
        var text = Brackets().Replace(title, m => NoiseInside().IsMatch(m.Groups["inner"].Value.Trim()) ? string.Empty : m.Value);
        text = LeadingNoise().Replace(text, string.Empty);
        text = TrailingNoise().Replace(text, string.Empty);
        text = Hashtags().Replace(text, string.Empty);
        text = Emoji().Replace(text, string.Empty);
        text = Spaces().Replace(text, " ").Trim();
        return text.Length == 0 ? title.Trim() : text;
    }

    /// <summary>
    /// Reads the credit an uploader wrote into a title: «Artist - Title» without the noise of a video.
    /// </summary>
    /// <param name="title">
    /// The title of the upload.
    /// </param>
    /// <returns>
    /// The text before and after the dash, or <see langword="null"/> when the title has no such form.
    /// </returns>
    internal static (string Artist, string Title)? DashCredit(string title) =>
        UploadTitle.Read(Clean(title), Split) is { Artist: { } artist } credit ? (artist, credit.Title) : null;

    private static (string Left, string Right)? Split(string title)
    {
        var match = ArtistDashTitle().Match(title);
        return match.Success ? (match.Groups["artist"].Value.Trim(), match.Groups["title"].Value.Trim()) : null;
    }

    private static List<string> SplitNames(string names) =>
        names.Split([", ", " & ", " feat. ", " ft. ", " x ", " × "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    [GeneratedRegex(@"[\(\[\{](?<inner>[^\)\]\}]*)[\)\]\}]")]
    private static partial Regex Brackets();

    [GeneratedRegex(
        @"^(official( (hd|hq|4k|uhd))?( music)?( video| audio| lyric video| visualizer| clip)?|music video|lyric video|lyrics?( video)?|with lyrics|audio|video|hd|hq|4k|full hd|1080p|m/v|mv|clip|visualizer|"
        // The remaster of the picture, not of the sound: «4K Remaster», «HD Remastered», «Remastered in 4K».
        + @"(4k|8k|hd|uhd|hq|full hd)( video)?( remaster(ed)?| restored| upscale[d]?)|remaster(ed)? in (4k|8k|hd|uhd)|video remaster(ed)?|"
        + @"премьера( клипа| песни| трека| видео)?( \d{4})?|клип|видеоклип|официальный клип|официальное видео|официальное аудио|аудио|видео|"
        + @"текст|текст песни|с текстом|lyric|lyrics video|official visuali[sz]er|visuali[sz]er|official lyric video|hq audio|high quality|"
        + @"\d{3,4}p|\d{3,4} ?kbps|320|mp3|flac|free download|prod\.? by .*|prod\. .*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoiseInside();

    [GeneratedRegex(@"\s*[-–—|]\s*(official( music)?( video| audio)|lyrics?|lyric video|music video|премьера клипа|премьера|клип|текст песни)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingNoise();

    [GeneratedRegex(@"^\s*(премьера( клипа| песни| трека)?|премьера\s*\d{4}|premiere|new|новинка)\s*[!:.\-–—|]+\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingNoise();

    [GeneratedRegex(@"#\S+")]
    private static partial Regex Hashtags();

    [GeneratedRegex(@"[\p{So}\p{Cs}\uFE0F\u200D]")]
    private static partial Regex Emoji();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    // A hyphen inside a name (Би-2, Blink-182) belongs to it; the dash between spaces separates the artist.
    [GeneratedRegex(@"^(?<artist>(?:[^-–—]|(?<=\S)-(?=\S)){1,80}?)\s+[-–—]\s+(?<title>.+)$")]
    private static partial Regex ArtistDashTitle();

    [GeneratedRegex(@"\s*[\(\[]\s*(?:feat|ft|featuring|при уч|при участии)\.?\s+(?<names>[^\)\]]+)[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Guests();

    [GeneratedRegex("^[\"«“'](.+)[\"»”']$")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\.(mp3|flac|m4a|aac|ogg|oga|opus|wav|wma|ape|wv|alac|aiff?|webm|mp4)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Extension();

    // «01 - », «01. », «1-01 », «A1 - », «(01) », «01_»; a number that is the whole name stays.
    [GeneratedRegex(@"^(\(?(\d{1,2}[-.])?\d{1,3}\)?|[A-Da-d]\d{1,2})(\s*[-–—._)]\s*|\s+)(?=\S)")]
    private static partial Regex TrackNumber();

    // Folders that say nothing about the artist or the album.
    [GeneratedRegex(@"^(music|музыка|mp3|flac|lossless|audio|downloads?|shared|share|complete|incoming|albums?|альбомы|cd ?\d|disc ?\d|диск ?\d|[a-z]:)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Generic();

    // The format and year notes of a folder: «[FLAC]», «(2007)», «[320]», «{WEB}», «24bit».
    [GeneratedRegex(@"[\(\[\{]\s*(\d{4}|flac|mp3|320|v0|v2|lossless|web|cd|vinyl|24\s?bit|16\s?bit|\d{2,3}\s?kbps|[^\)\]\}]*(rip|flac|mp3|kbps|bit)[^\)\]\}]*)\s*[\)\]\}]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FolderNoise();

    [GeneratedRegex(@"^\(?\d{4}\)?\s*[-–—.]?\s*")]
    private static partial Regex LeadingYear();

    [GeneratedRegex(@"^\d{4}$")]
    private static partial Regex YearOnly();
}
