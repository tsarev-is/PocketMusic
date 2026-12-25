using System.Globalization;
using System.Text.RegularExpressions;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// What makes the names of a track untidy.
/// </summary>
[Flags]
public enum TidyReason
{
    /// <summary>
    /// Nothing.
    /// </summary>
    None = 0,

    /// <summary>
    /// A track number in the title: «01 - Song», «A1 Song».
    /// </summary>
    TrackNumber = 1,

    /// <summary>
    /// The artist in the title: «Artist - Song».
    /// </summary>
    ArtistInTitle = 2,

    /// <summary>
    /// The title in the artist: the artist «Artist - Song» with no title of its own.
    /// </summary>
    TitleInArtist = 4,

    /// <summary>
    /// The title is the name of the file: underscores, the extension.
    /// </summary>
    FileName = 8,

    /// <summary>
    /// The junk of a download: «(Official Video)», «[HQ]», «320 kbps».
    /// </summary>
    DownloadNoise = 16,

    /// <summary>
    /// The name of a site or a watermark: «zaycev.net», «Скачано с …».
    /// </summary>
    Watermark = 32,

    /// <summary>
    /// An album tag that names no album: «Unknown Album», «YouTube».
    /// </summary>
    JunkAlbum = 64,
}

/// <summary>
/// The names of one track as the tidy rules see them.
/// </summary>
public sealed record TidyInput
{
    /// <summary>
    /// The title the library shows.
    /// </summary>
    public required string Title { get; init; }

    /// <summary>
    /// The artists as written in the tags; empty for an unknown artist.
    /// </summary>
    public IReadOnlyList<string> Artists { get; init; } = [];

    /// <summary>
    /// The other names the library credits the track to (each artist of a joint credit): the artist in a title may be any of them.
    /// </summary>
    public IReadOnlyList<string> Credits { get; init; } = [];

    /// <summary>
    /// The album tag as written; <see langword="null"/> when the file has none (a folder name does not count).
    /// </summary>
    public string? Album { get; init; }

    /// <summary>
    /// The album artist tag.
    /// </summary>
    public string? AlbumArtist { get; init; }

    /// <summary>
    /// The track number of the tags.
    /// </summary>
    public int? TrackNumber { get; init; }

    /// <summary>
    /// The disc number of the tags.
    /// </summary>
    public int? DiscNumber { get; init; }

    /// <summary>
    /// The name of the file with its extension.
    /// </summary>
    public string? FileName { get; init; }

    /// <summary>
    /// The place of the file among the files of its album, from 1, in the order of their names.
    /// </summary>
    public int? Position { get; init; }

    /// <summary>
    /// Whether most tracks of the album (three at least) start their titles with their own numbers: then «1 Song» with a bare space is a number too.
    /// </summary>
    public bool AlbumNumbered { get; init; }

    /// <summary>
    /// Whether two tracks of the album at least start their titles with the sides of a record («A1», «B2»).
    /// </summary>
    public bool AlbumVinyl { get; init; }

    /// <summary>
    /// The comment of the tags, when it was read.
    /// </summary>
    public string? Comment { get; init; }

    /// <summary>
    /// Whether the comment carries the name of a site, when the comment itself was not read (the library keeps only this fact of it).
    /// </summary>
    public bool CommentWatermark { get; init; }

    /// <summary>
    /// The account that uploaded the file to SoundCloud, where a track is named by the title of its upload; <see langword="null"/> for any other file
    /// and for one whose artists the source named one by one.
    /// </summary>
    public string? UploadAccount { get; init; }

    /// <summary>
    /// The album the library shows it under: a song downloaded by itself has none in its tags and is an album under its own name.
    /// </summary>
    public string? ShownAlbum { get; init; }
}

/// <summary>
/// The names after the tidy rules. A field that is <see langword="null"/> does not change.
/// </summary>
/// <param name="Title">
/// The new title.
/// </param>
/// <param name="Artist">
/// The new artist.
/// </param>
/// <param name="Album">
/// The new album.
/// </param>
/// <param name="ClearAlbum">
/// Whether the album tag goes.
/// </param>
/// <param name="Comment">
/// The new comment.
/// </param>
/// <param name="ClearComment">
/// Whether the comment goes.
/// </param>
/// <param name="TrackNumber">
/// The number taken out of the title, when no tag has it: the album keeps its order.
/// </param>
public sealed record TidyFields(string? Title = null, string? Artist = null, string? Album = null, bool ClearAlbum = false, string? Comment = null,
    bool ClearComment = false, int? TrackNumber = null)
{
    /// <summary>
    /// Whether nothing changes.
    /// </summary>
    public bool IsEmpty => Title is null && Artist is null && Album is null && !ClearAlbum && Comment is null && !ClearComment;
}

/// <summary>
/// What the tidy rules found in the names of a track.
/// </summary>
/// <param name="Reasons">
/// Every kind of noise found.
/// </param>
/// <param name="Sure">
/// The changes of the safe rules: they take out only what repeats another tag exactly or is on a list of junk.
/// </param>
/// <param name="Full">
/// The changes of every rule, the doubtful ones too: what is offered to the owner.
/// </param>
public sealed record TidyProposal(TidyReason Reasons, TidyFields Sure, TidyFields Full)
{
    /// <summary>
    /// The names of a clean track.
    /// </summary>
    public static TidyProposal Clean { get; } = new(TidyReason.None, new TidyFields(), new TidyFields());

    /// <summary>
    /// Whether anything is to be changed.
    /// </summary>
    public bool IsUntidy => !Full.IsEmpty;

    /// <summary>
    /// Whether the safe rules leave something for the owner to decide.
    /// </summary>
    public bool HasDoubt => Full != Sure;
}

/// <summary>
/// The rules that find noise in the names of a track: a number of the track, the artist, the name of the file, the junk of a download and the
/// names of sites. They keep what belongs to the name: «Remix», «Live», «Acoustic», «Radio Edit», «Remastered 2011», «feat. X», «Taylor's Version».
/// A title that only looks like a number («99 Problems», «1979», «7 Rings») stays as it is.
/// </summary>
public static partial class TagNoise
{
    /// <summary>
    /// Finds the noise in the names of a track.
    /// </summary>
    /// <param name="input">
    /// The names.
    /// </param>
    /// <returns>
    /// The proposal; <see cref="TidyProposal.Clean"/> for clean names.
    /// </returns>
    public static TidyProposal Propose(TidyInput input)
    {
        var reasons = TidyReason.None;
        var originalTitle = input.Title.Trim();
        if (Uploaded(input, originalTitle) is { } uploaded)
        {
            return uploaded;
        }

        var sure = originalTitle;

        // The name of the file: the extension and the underscores go.
        if (Extension().Match(sure) is { Success: true } extension && extension.Index > 0)
        {
            sure = sure[..extension.Index].TrimEnd();
            reasons |= TidyReason.FileName;
        }

        if (sure.Contains('_', StringComparison.Ordinal) && !sure.Contains(' ', StringComparison.Ordinal))
        {
            // «06_karma_police»: the underscore after the number separates it like a dash.
            sure = NumberUnderscore().Replace(sure, "$1 - ", 1);
            sure = Spaces().Replace(sure.Replace('_', ' '), " ").Trim();
            reasons |= TidyReason.FileName;
        }

        if (sure.Contains("_-_", StringComparison.Ordinal))
        {
            sure = Spaces().Replace(sure.Replace("_-_", " - ", StringComparison.Ordinal).Replace('_', ' '), " ").Trim();
            reasons |= TidyReason.FileName;
        }

        sure = StripNoise(sure, ref reasons, out var doubtfulTitle);
        var full = doubtfulTitle;

        // The number of the track.
        var (numberSure, numberDoubt, number) = StripNumber(sure, input);
        int? trackSure = null;
        int? trackFull = null;
        if (number is not null && input.TrackNumber is null && !string.IsNullOrWhiteSpace(input.Album) && !IsJunkAlbum(input.Album))
        {
            trackSure = numberSure is null ? null : number;
            trackFull = number;
        }

        if (numberSure is not null)
        {
            sure = numberSure;
            full = StripNumber(full, input).Sure ?? full;
            reasons |= TidyReason.TrackNumber;
        }
        else if (numberDoubt is not null)
        {
            full = StripNumber(full, input).Doubt ?? full;
            reasons |= TidyReason.TrackNumber;
        }

        // The artist in the title, then the title in the artist.
        string? artistSure = null;
        string? artistFull = null;
        if (Split(sure) is var (left, right))
        {
            if (IsArtist(left, input))
            {
                sure = right;
                full = Split(full) is var (_, fullRight) ? fullRight : right;
                reasons |= TidyReason.ArtistInTitle;
            }
            else if (input.Artists.Count == 0 && !Generic(left))
            {
                // A file without an artist: «Artist - Song» is likely, but a title may have a dash of its own.
                full = Split(full) is var (_, fullRight) ? fullRight : right;
                artistFull = left;
                reasons |= TidyReason.ArtistInTitle;
            }
            else if (IsArtistName(right, input) && !IsArtistName(left, input))
            {
                full = Split(full) is var (fullLeft, _) ? fullLeft : left;
                reasons |= TidyReason.ArtistInTitle;
            }
        }

        if (input.Artists is [var single] && Split(single) is var (artistLeft, artistRight) && !Generic(artistLeft))
        {
            var stem = FileStem(input.FileName);
            var title = NameNormalizer.Normalize(originalTitle);
            if (title.Length == 0 || title == NameNormalizer.Normalize(stem) || title == NameNormalizer.Normalize(single)
                || title == NameNormalizer.Normalize(artistRight) || NameNormalizer.Normalize(sure) == NameNormalizer.Normalize(artistRight))
            {
                artistSure = artistLeft;
                artistFull = artistLeft;
                sure = artistRight;
                full = artistRight;
                reasons |= TidyReason.TitleInArtist;
            }
        }

        // Sites in the artist.
        if (artistSure is null && input.Artists is [var named])
        {
            var cleanArtist = StripWatermarks(named);
            if (cleanArtist != named && cleanArtist.Length > 0)
            {
                artistSure = cleanArtist;
                artistFull ??= cleanArtist;
                reasons |= TidyReason.Watermark;
            }
        }

        // The album.
        string? albumSure = null;
        var clearAlbum = false;
        if (input.Album is { } album && album.Trim().Length > 0)
        {
            if (IsJunkAlbum(album))
            {
                clearAlbum = true;
                reasons |= IsWatermark(album) ? TidyReason.Watermark : TidyReason.JunkAlbum;
            }
            else if (StripWatermarks(album) is var cleanAlbum && cleanAlbum != album.Trim() && cleanAlbum.Length > 0)
            {
                albumSure = cleanAlbum;
                reasons |= TidyReason.Watermark;
            }
        }

        // The comment.
        string? commentSure = null;
        var clearComment = false;
        if (input.Comment is { } comment && HasWatermark(comment))
        {
            var cleanComment = StripWatermarks(comment);
            if (cleanComment.Length == 0 || HasWatermark(cleanComment) || IsWatermarkPhrase(cleanComment))
            {
                clearComment = true;
            }
            else
            {
                commentSure = cleanComment;
            }

            reasons |= TidyReason.Watermark;
        }

        else if (input.Comment is null && input.CommentWatermark)
        {
            clearComment = true;
            reasons |= TidyReason.Watermark;
        }

        if (sure.Length == 0 || !HasLetterOrDigit(sure))
        {
            // Nothing would be left of the name: it stays as it is.
            sure = originalTitle;
        }

        if (full.Length == 0 || !HasLetterOrDigit(full))
        {
            full = sure;
        }

        var sureTitle = Changed(sure, originalTitle);
        var fullTitle = Changed(full, originalTitle);
        var sureFields = new TidyFields(sureTitle, artistSure, albumSure, clearAlbum, commentSure, clearComment, sureTitle is null ? null : trackSure);
        var fullFields = new TidyFields(fullTitle, artistFull ?? artistSure, albumSure, clearAlbum, commentSure, clearComment, fullTitle is null ? null : trackFull);
        return fullFields.IsEmpty ? TidyProposal.Clean : new TidyProposal(reasons, sureFields, fullFields);
    }

    /// <summary>
    /// Tells whether a text carries the name of a site or a watermark («zaycev.net», «www.…», «vk.com/…», «Скачано с …»).
    /// </summary>
    /// <param name="text">
    /// A tag.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it does.
    /// </returns>
    public static bool HasWatermark(string? text) =>
        !string.IsNullOrWhiteSpace(text) && (Domain().IsMatch(text) || KnownSite().IsMatch(text) || WatermarkPhrase().IsMatch(text));

    /// <summary>
    /// Tells whether an album tag names no album: «Unknown Album», «YouTube», the name of a site.
    /// </summary>
    /// <param name="album">
    /// The album tag.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for junk.
    /// </returns>
    public static bool IsJunkAlbum(string? album)
    {
        if (string.IsNullOrWhiteSpace(album))
        {
            return false;
        }

        var text = album.Trim();
        return JunkAlbum().IsMatch(NameNormalizer.Normalize(text)) || IsWatermark(text);
    }

    /// <summary>
    /// Takes the junk out of a title the way the safe rules do (brackets of a video, the names of sites), without the number and the artist.
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <returns>
    /// The title without the junk; the title itself when nothing would be left.
    /// </returns>
    public static string WithoutNoise(string title)
    {
        var reasons = TidyReason.None;
        var clean = StripNoise(title.Trim(), ref reasons, out var doubtful);
        return doubtful.Length > 0 && HasLetterOrDigit(doubtful) ? doubtful : clean.Length > 0 ? clean : title;
    }

    /// <summary>
    /// Takes the artist out of a title like «Artist - Song».
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="artists">
    /// The artists of the track.
    /// </param>
    /// <returns>
    /// The name of the song; the title itself when it does not begin with the artist.
    /// </returns>
    internal static string WithoutArtist(string title, IReadOnlyList<string> artists) =>
        Split(title) is var (left, right) && IsAnyOf(artists, left) ? right : title;

    /// <summary>
    /// The mark of the words of a song in a title: «(Explicit)», «[Clean Version]».
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <returns>
    /// The mark with its brackets, or <see langword="null"/> when there is none.
    /// </returns>
    public static string? ExplicitMark(string title) =>
        Brackets().Matches(title).FirstOrDefault(match => ExplicitInside().IsMatch(match.Groups["inner"].Value.Trim()))?.Value;

    /// <summary>
    /// Tells whether a title says nothing of the song: «Track 01», «Unknown», «Без названия», a number.
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for such a title.
    /// </returns>
    public static bool IsGenericTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) || GenericTitle().IsMatch(NameNormalizer.Normalize(title)) || !title.Any(char.IsLetter);

    /// <summary>
    /// Reads the number a title starts with, as an album numbered by its titles has it: «01 - Song», «1 Song», «(01) Song».
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <returns>
    /// The number, or <see langword="null"/> when the title starts with none followed by a name.
    /// </returns>
    public static int? NumberAtStart(string title) =>
        LeadingNumber().Match(title.Trim()) is { Success: true } match && Letters(match.Groups["rest"].Value)
            ? int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture)
            : null;

    /// <summary>
    /// Tells whether a title starts with the side of a record and a number: «A1 Song», «B2 - Song».
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for such a title.
    /// </returns>
    public static bool HasSidePrefix(string title) => Vinyl().Match(title.Trim()) is { Success: true } match && Letters(match.Groups["rest"].Value);

    private static string? Changed(string value, string original) =>
        string.Equals(value, original, StringComparison.Ordinal) ? null : value;

    private static bool HasLetterOrDigit(string text) => text.Any(char.IsLetterOrDigit);

    // The brackets and tails of a download and the names of sites; «[Explicit]» is junk only when the owner says so.
    private static string StripNoise(string title, ref TidyReason reasons, out string doubtful)
    {
        var found = TidyReason.None;
        var explicitMark = false;
        var text = Brackets().Replace(title, match =>
        {
            var inner = match.Groups["inner"].Value.Trim();
            if (IsWatermark(inner) || WatermarkPhrase().IsMatch(inner))
            {
                found |= TidyReason.Watermark;
                return " ";
            }

            // «[4K Remaster]» is a remaster of the picture of a video, not of the sound.
            if (PictureRemaster().IsMatch(inner))
            {
                found |= TidyReason.DownloadNoise;
                return " ";
            }

            if (RecordingMatcher.VersionOf(inner) != RecordingVersion.Original || Featuring().IsMatch(inner))
            {
                return match.Value;
            }

            if (NoiseInside().IsMatch(inner))
            {
                found |= TidyReason.DownloadNoise;
                return " ";
            }

            if (ExplicitInside().IsMatch(inner))
            {
                explicitMark = true;
            }

            return match.Value;
        });

        var tail = TrailingNoise().Match(text);
        if (tail.Success && tail.Index > 0)
        {
            text = text[..tail.Index];
            found |= TidyReason.DownloadNoise;
        }

        var token = TrailingToken().Match(text);
        if (token.Success && token.Index > 0)
        {
            text = text[..token.Index];
            found |= TidyReason.DownloadNoise;
        }

        var withoutSites = StripWatermarks(text);
        if (withoutSites != text.Trim())
        {
            found |= TidyReason.Watermark;
            text = withoutSites;
        }

        text = Spaces().Replace(text, " ").Trim().TrimEnd('-', '–', '—', '|', ' ').Trim();
        if (text.Length == 0 || !HasLetterOrDigit(text))
        {
            doubtful = title;
            return title;
        }

        if (found == TidyReason.None)
        {
            // Nothing was found: the title is left exactly as it is written.
            text = title;
        }

        reasons |= found;
        doubtful = text;
        if (explicitMark)
        {
            var withoutExplicit = Spaces().Replace(Brackets().Replace(text, m => ExplicitInside().IsMatch(m.Groups["inner"].Value.Trim()) ? " " : m.Value), " ").Trim();
            if (withoutExplicit.Length > 0 && HasLetterOrDigit(withoutExplicit))
            {
                doubtful = withoutExplicit;
                reasons |= TidyReason.DownloadNoise;
            }
        }

        return text;
    }

    // A site as a part of a name: in brackets, after a dash or a bar, or as a word of its own; the rest of the name stays.
    private static string StripWatermarks(string text)
    {
        if (!HasWatermark(text))
        {
            return text.Trim();
        }

        var result = Brackets().Replace(text, m => IsWatermark(m.Groups["inner"].Value) || WatermarkPhrase().IsMatch(m.Groups["inner"].Value) ? " " : m.Value);
        result = WatermarkPhraseTail().Replace(result, " ");
        var parts = Separators().Split(result);
        if (parts.Length > 1)
        {
            var kept = parts.Where(part => !IsWatermark(part.Trim())).ToList();
            if (kept.Count < parts.Length && kept.Count > 0)
            {
                result = string.Join(" - ", kept.Select(part => part.Trim()));
            }
        }

        result = Domain().Replace(result, match => match.Value == result.Trim() ? match.Value : " ");
        return Spaces().Replace(result, " ").Trim().Trim('-', '–', '—', '|', '@', ' ');
    }

    // The names of an upload were cut at the dash of its title with the number of the track left in the artist: «6. Artist» and «Song» of
    // «6. Artist - Song», «01. Song» and «live» of «01. Song - live». The number tells it was so.
    private static TidyProposal? Uploaded(TidyInput input, string title)
    {
        if (input.UploadAccount?.Trim() is not { Length: > 0 } account || input.Artists is not [var credit] || input.Credits.Count > 1 || Same(account, credit)
            || UploadTitle.WithoutNumber(credit) is not { Numbered: true, Text: var name })
        {
            return null;
        }

        string? song = null;
        var artist = name;
        if (UploadTitle.IsVersion(title))
        {
            (song, artist) = (name + " - " + title, account);
        }

        // A track by itself is an album under its own name.
        var album = Same(string.IsNullOrWhiteSpace(input.Album) ? input.ShownAlbum ?? string.Empty : input.Album, title) ? song : null;
        var fields = new TidyFields(song, artist, album == input.Album ? null : album);
        return new TidyProposal(song is null ? TidyReason.TrackNumber : TidyReason.TrackNumber | TidyReason.TitleInArtist, fields, fields);
    }

    private static bool IsWatermark(string text)
    {
        var trimmed = text.Trim().Trim('@', '.', ',', '-', '|', ' ');
        return trimmed.Length > 0 && (WholeDomain().IsMatch(trimmed) || WholeKnownSite().IsMatch(trimmed) || IsWatermarkPhrase(trimmed));
    }

    private static bool IsWatermarkPhrase(string text) => WatermarkPhrase().IsMatch(text) && WatermarkPhrase().Match(text).Index == 0;

    /// <summary>
    /// The number at the start of a title: what the safe rules take out and what only the owner may, and the number itself (the side of a record
    /// has none, the place of the file among the files of the album stands for it).
    /// </summary>
    private static (string? Sure, string? Doubt, int? Number) StripNumber(string title, TidyInput input)
    {
        if (Vinyl().Match(title) is { Success: true } vinyl && Letters(vinyl.Groups["rest"].Value))
        {
            var rest = vinyl.Groups["rest"].Value.Trim();
            return input.AlbumVinyl ? (rest, rest, input.Position) : (null, rest, null);
        }

        if (LeadingNumber().Match(title) is not { Success: true } match || !Letters(match.Groups["rest"].Value))
        {
            return (null, null, null);
        }

        var number = int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
        var restText = match.Groups["rest"].Value.Trim();
        var separator = match.Groups["sep"].Value;
        var bracketed = match.Groups["open"].Success;
        var disc = match.Groups["disc"].Success ? int.Parse(match.Groups["disc"].Value, CultureInfo.InvariantCulture) : (int?)null;

        // «1-01 Song» names the disc and the track; «1.5 Degrees» does not.
        var explicitSeparator = bracketed || separator.Trim().Length > 0 || disc is not null && match.Groups["number"].Value.Length > 1;
        var discAgrees = disc is null || disc == (input.DiscNumber ?? 1);
        var agrees = discAgrees && (number == input.TrackNumber || number == FileNumber(input.FileName) || number == input.Position);
        if (disc is null && match.Groups["number"].Value[0] != '0' && Movement().IsMatch(NameNormalizer.Normalize(restText)))
        {
            // «1. Allegro» is the first movement: its number belongs to its name whatever the tags say, and nobody is asked to take it out.
            return (null, null, null);
        }

        if (agrees && !bracketed && disc is null && separator.Trim() == "." && match.Groups["number"].Value[0] != '0' && !input.AlbumNumbered)
        {
            // «1. Song» may be a name of its own kind, and as the first track its number agrees either way.
            return (null, restText, number);
        }

        if (agrees && (explicitSeparator || input.AlbumNumbered))
        {
            return (restText, restText, number);
        }

        // «05 - Song» is a number all the same, only the owner knows whether it is this one.
        var padded = match.Groups["number"].Value.Length > 1 && match.Groups["number"].Value[0] == '0';
        return explicitSeparator && (padded || disc is not null || separator.Contains('-') || separator.Contains('–') || separator.Contains('—'))
            ? (null, restText, number)
            : (null, null, null);
    }

    private static bool Letters(string text) => text.Any(char.IsLetter);

    private static int? FileNumber(string? fileName)
    {
        if (fileName is null)
        {
            return null;
        }

        var match = FileLeadingNumber().Match(Path.GetFileNameWithoutExtension(fileName));
        return match.Success ? int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture) : null;
    }

    private static string FileStem(string? fileName) => fileName is null ? string.Empty : Path.GetFileNameWithoutExtension(fileName).Replace('_', ' ').Trim();

    private static (string Left, string Right)? Split(string title)
    {
        var match = ArtistDashTitle().Match(title);
        return match.Success ? (match.Groups["left"].Value.Trim(), match.Groups["right"].Value.Trim()) : null;
    }

    // The left side of «Artist - Song» is the artist of the tags, the album artist, all the artists together, in either alphabet.
    private static bool IsArtist(string text, TidyInput input)
    {
        var names = new List<string>(input.Artists);
        names.AddRange(input.Credits);
        if (input.Artists.Count > 1)
        {
            names.Add(string.Join(", ", input.Artists));
            names.Add(string.Join(" & ", input.Artists));
            names.Add(string.Join(" feat. ", input.Artists));
        }

        if (!string.IsNullOrWhiteSpace(input.AlbumArtist))
        {
            names.Add(input.AlbumArtist);
        }

        return IsAnyOf(names, text);
    }

    // «A x B», «A feat. B», «A и B»: a joint credit is the artist when every name of it is one of the track.
    private static bool IsAnyOf(IReadOnlyList<string> names, string text)
    {
        if (names.Any(name => Same(name, text)))
        {
            return true;
        }

        var parts = CreditText.Names(text);
        return parts.Count > 1 && names.SelectMany(name => CreditText.Names(name).Append(name)).ToList() is var known && parts.All(part => known.Exists(name => Same(name, part)));
    }

    private static bool IsArtistName(string text, TidyInput input) => input.Artists.Concat(input.Credits).Any(name => Same(name, text));

    private static bool Same(string a, string b)
    {
        var left = NameNormalizer.Normalize(a);
        var right = NameNormalizer.Normalize(b);
        if (left.Length == 0 || right.Length == 0)
        {
            return false;
        }

        if (left == right)
        {
            return true;
        }

        var translitLeft = TranslitKey.Compute(a);
        return translitLeft.Length > 1 && translitLeft == TranslitKey.Compute(b);
    }

    private static bool Generic(string text) => GenericTitle().IsMatch(NameNormalizer.Normalize(text)) || !text.Any(char.IsLetter);

    [GeneratedRegex(@"\.(mp3|flac|m4a|aac|ogg|oga|opus|wav|wma|ape|wv|alac|aiff?|webm|mp4)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Extension();

    // What a movement of a larger work is named by: its tempo, its dance or form, its place in a mass, or the word itself.
    [GeneratedRegex(@"^(?:molto |poco |un poco |più |piu |tempo |non |quasi |sehr |etwas |nicht |ziemlich |très |tres |assez |un peu )*(?:allegr|adagi|andant|prest|larg|lent|vivac|moderat|grave|menuet|minuet|scherz|rondo|finale|"
        + @"maestos|sostenut|allemand|courant|saraband|gigue|gavott|bourr|prelud|prélud|fug|aria|overtur|ouvertur|introduction|recitativ|con |"
        + @"langsam|lebhaft|schnell|mäßig|massig|mässig|ruhig|bewegt|rasch|feierlich|gemächlich|vif\b|modéré|modere|animé|anime\b|passacagl|chaconn|ciaccon|toccat|"
        + @"intermezz|sicilian|rondeau|cadenz|kyrie|sanctus|agnus dei|benedictus|introitus|dies irae|lacrimosa|variation|satz\b|movement|mouvement|mvt\b|часть\b|аллегр|адаж|анданте|престо|ларго|менуэт|скерцо|рондо|финал)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Movement();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(\(?[0-9]{1,3}\)?)_(?=\S)")]
    private static partial Regex NumberUnderscore();

    [GeneratedRegex(@"[\(\[\{](?<inner>[^\(\)\[\]\{\}]*)[\)\]\}]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"\b(feat|ft|featuring|при уч|при участии|prod)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Featuring();

    // The junk of a video or an upload in brackets. Versions («Live», «Remix», «Remastered») never reach this test.
    [GeneratedRegex(
        @"^(official( (hd|hq|4k|uhd))?( music)?( video| audio| lyric video| lyrics video| visuali[sz]er| clip| video clip)?|music video|lyric video|lyrics video|"
        + @"lyrics?|with lyrics|audio|video|video ?clip|hd|hq|4k|uhd|full hd|1080p|720p|clip|visuali[sz]er|hq audio|high quality|best quality|"
        + @"\d{2,3} ?kbps|\d{2,3} ?kbit/?s|320|mp3|free download|"
        + @"премьера( клипа| песни| трека| видео)?( \d{4})?|клип|видеоклип|официальный клип|официальное видео|официальное аудио|аудио|видео|"
        + @"текст|текст песни|с текстом|слова|lyric)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoiseInside();

    [GeneratedRegex(@"^((4k|8k|hd|uhd|hq|full hd)( video)? (remaster(ed)?|restored|upscaled?)|remaster(ed)? in (4k|8k|hd|uhd)|video remaster(ed)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PictureRemaster();

    [GeneratedRegex(@"^(explicit( version| content)?|clean( version)?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitInside();

    [GeneratedRegex(@"\s*[-–—|]\s*(official( music)?( video| audio)|lyrics?|lyric video|music video|премьера клипа|клип|текст песни)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingNoise();

    [GeneratedRegex(@"\s+(hq|hd|\d{2,3} ?kbps|\d{2,3} ?kbit/?s)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingToken();

    // «01 - », «01. », «1-01 », «(01) », «[01] », «01_», «1 » (the bare space only for an album numbered so).
    [GeneratedRegex(@"^(?:(?<open>[\(\[])(?<number>[0-9]{1,3})[\)\]]\s*(?<sep>)|(?:(?<disc>[0-9])[-.])?(?<number>[0-9]{1,3})(?<sep>\s*[-–—._)]+\s*|\s+))(?<rest>\S.*)$")]
    private static partial Regex LeadingNumber();

    [GeneratedRegex(@"^[A-Da-d](?<number>[0-9]{1,2})(?:\s*[-–—._)]\s*|\s+)(?<rest>\S.*)$")]
    private static partial Regex Vinyl();

    [GeneratedRegex(@"^(?<number>[0-9]{1,3})\s*[-._ ]")]
    private static partial Regex FileLeadingNumber();

    // A hyphen inside a name (Би-2, Jay-Z, Blink-182) belongs to it; the dash between spaces separates the artist.
    [GeneratedRegex(@"^(?<left>(?:[^-–—]|(?<=\S)-(?=\S)){1,80}?)\s+[-–—]{1,2}\s+(?<right>.+)$")]
    private static partial Regex ArtistDashTitle();

    [GeneratedRegex(@"\s+[-–—|]\s+|\s*\|\s*")]
    private static partial Regex Separators();

    private const string TopDomains = "net|com|ru|org|fm|me|info|su|biz|io|cc|to|tv|ua|kz|by|pro|club|top|xyz|site|online|mobi|pw|ws|cx|рф";

    [GeneratedRegex(@"(?<![\p{L}\d.])(?:https?://)?(?:www\.)?[\p{L}\d][\p{L}\d-]+(?:\.[\p{L}\d-]+)*\.(?:" + TopDomains + @")(?:/[^\s\)\]]*)?(?![\p{L}\d])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Domain();

    [GeneratedRegex(@"^(?:https?://)?(?:www\.)?[\p{L}\d][\p{L}\d-]+(?:\.[\p{L}\d-]+)*\.(?:" + TopDomains + @")(?:/\S*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WholeDomain();

    private const string Sites = "zaycev|muzofond|mp3party|hitmotop|hitmo|muzmo|drivemusic|musify|myzuka|mp3cc|ipleer|prostopleer|primemusic|mp3bob|muzlo|" +
        "zvukoff|mp3xa|bestmusic|mp3-tut|musicmp3|mixmuz|mp3iq|muzofon|wwv\\.music";

    [GeneratedRegex(@"(?<![\p{L}\d])(?:" + Sites + @")(?![\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownSite();

    [GeneratedRegex(@"^(?:" + Sites + @")(?:\.\w+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WholeKnownSite();

    [GeneratedRegex(@"(?:скачано|скачан|скачать|загружено|downloaded|download|uploaded)\s+(?:с|со|на|from|by|at|бесплатно)\b.*|(?:^|\s)(?:www\.|vk\.com/|t\.me/)\S*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WatermarkPhrase();

    [GeneratedRegex(@"\s*[-–—|,]?\s*(?:скачано|скачан|загружено|downloaded|uploaded)\s+(?:с|со|на|from|by|at)\s+\S+.*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WatermarkPhraseTail();

    [GeneratedRegex(@"^(unknown album|unknown|неизвестный альбом|неизвестен|неизвестно|без альбома|no album|untitled album|youtube|youtube music|" +
        @"soundcloud|vk|vkontakte|вконтакте|вк|tiktok|tik tok|<unknown>|\[unknown\]|\(unknown\)|новая папка|new folder)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JunkAlbum();

    [GeneratedRegex(@"^(track|трек|дорожка|audio ?track|unknown|untitled|без названия|неизвестн\w*|new recording|запись|аудио)?\s*\d*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericTitle();
}
