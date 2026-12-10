using System.Text.RegularExpressions;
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
/// The title without noise («Official Video», hashtags, emoji); version marks stay.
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
        var title = Clean(raw.Title);
        // The version is read from the title without the noise: «[4K Remaster]» is the picture of a video, not a remastered recording.
        var cleaned = title;
        var artists = raw.Artists.Select(a => a.Trim()).Where(a => a.Length > 0).ToList();
        if (raw.ArtistIsChannel && Split(title) is var (left, right))
        {
            artists = SplitNames(left);
            title = right;
        }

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
        return new NormalizedCopy(raw, title, artists, RecordingMatcher.VersionOf(cleaned) | RecordingMatcher.VersionOf(title));
    }

    private static string Clean(string title)
    {
        var text = Brackets().Replace(title, m => NoiseInside().IsMatch(m.Groups["inner"].Value.Trim()) ? string.Empty : m.Value);
        text = TrailingNoise().Replace(text, string.Empty);
        text = Hashtags().Replace(text, string.Empty);
        text = Emoji().Replace(text, string.Empty);
        text = Spaces().Replace(text, " ").Trim();
        return text.Length == 0 ? title.Trim() : text;
    }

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
        + @"премьера клипа|клип|официальный клип|текст|prod\.? by .*|prod\. .*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NoiseInside();

    [GeneratedRegex(@"\s*[-–—|]\s*(official( music)?( video| audio)|lyrics?|lyric video|music video)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingNoise();

    [GeneratedRegex(@"#\S+")]
    private static partial Regex Hashtags();

    [GeneratedRegex(@"[\p{So}\p{Cs}\uFE0F\u200D]")]
    private static partial Regex Emoji();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(?<artist>[^-–—]{1,80}?)\s+[-–—]\s+(?<title>.+)$")]
    private static partial Regex ArtistDashTitle();

    [GeneratedRegex(@"\s*[\(\[]\s*(?:feat|ft|featuring|при уч|при участии)\.?\s+(?<names>[^\)\]]+)[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Guests();

    [GeneratedRegex("^[\"«“'](.+)[\"»”']$")]
    private static partial Regex Quoted();
}
