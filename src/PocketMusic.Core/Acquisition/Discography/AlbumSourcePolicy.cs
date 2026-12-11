using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// «Приоритет источников для альбомов» in «Настройки → Источники».
/// </summary>
public enum AlbumSourcePriority
{
    /// <summary>
    /// «официальные»: the album of YouTube Music, then Bandcamp of the artist, then a Soulseek folder, SoundCloud and Telegram.
    /// </summary>
    Official,

    /// <summary>
    /// «качество»: the quality profile first (a Soulseek folder in MP3 320 before the album of YouTube Music), the order of the sources
    /// between equals.
    /// </summary>
    Quality,
}

/// <summary>
/// The order in which the source of an album is chosen. The setting is read when a source is chosen:
/// a download that runs keeps the candidate it started with.
/// </summary>
public static class AlbumSourcePolicy
{
    /// <summary>
    /// The key of the setting.
    /// </summary>
    public const string SettingKey = "sources.album-priority";

    /// <summary>
    /// The ID of Soulseek in references.
    /// </summary>
    public const string Soulseek = "Soulseek";

    /// <summary>
    /// The ID of Telegram in references.
    /// </summary>
    public const string Telegram = "Telegram";

    private static readonly string[] Order = ["YouTubeMusic", SourceIds.Bandcamp, Soulseek, "SoundCloud", Telegram];

    /// <summary>
    /// Reads the setting.
    /// </summary>
    /// <param name="settings">
    /// The settings, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The priority; «официальные» when it was never set.
    /// </returns>
    public static AlbumSourcePriority Read(IAppSettings? settings) =>
        settings?.Get(SettingKey) == nameof(AlbumSourcePriority.Quality) ? AlbumSourcePriority.Quality : AlbumSourcePriority.Official;

    /// <summary>
    /// Saves the setting; it applies to the next choices of a source.
    /// </summary>
    /// <param name="settings">
    /// The settings.
    /// </param>
    /// <param name="priority">
    /// The priority.
    /// </param>
    public static void Write(IAppSettings settings, AlbumSourcePriority priority) => settings.Set(SettingKey, priority.ToString());

    /// <summary>
    /// Gets the place of a source in the default order.
    /// </summary>
    /// <param name="source">
    /// The ID of the source.
    /// </param>
    /// <returns>
    /// 0 for YouTube Music, then Bandcamp, Soulseek, SoundCloud, Telegram; other sources after them.
    /// </returns>
    public static int RankOf(string source) => Array.IndexOf(Order, source) is >= 0 and var index ? index : Order.Length;

    /// <summary>
    /// Gets the format of a candidate: what the source tells, or Opus 160 for an album of YouTube Music.
    /// </summary>
    /// <param name="copy">
    /// The copy of the album.
    /// </param>
    /// <returns>
    /// The format, or <see langword="null"/> when it is not known.
    /// </returns>
    public static AudioFormat? FormatOf(AlbumCopy copy) =>
        copy.Format ?? AlbumFormats.Uniform(copy) ?? (copy.Source == "YouTubeMusic" ? YouTubeMusicFormat : null);

    /// <summary>
    /// What a download from YouTube Music gives: its search results tell no format.
    /// </summary>
    public static AudioFormat YouTubeMusicFormat { get; } = new("opus", 160);

    /// <summary>
    /// Orders candidates by the priority. Inside one source the order stage 2 gave stays.
    /// </summary>
    /// <param name="candidates">
    /// The candidates in the order of stage 2.
    /// </param>
    /// <param name="priority">
    /// The priority.
    /// </param>
    /// <returns>
    /// The candidates, the first chosen first.
    /// </returns>
    public static IReadOnlyList<AlbumCandidate> Apply(IEnumerable<AlbumCandidate> candidates, AlbumSourcePriority priority)
    {
        var list = candidates.Select((c, i) => (Candidate: c, Index: i)).ToList();
        IOrderedEnumerable<(AlbumCandidate Candidate, int Index)> ordered = priority == AlbumSourcePriority.Quality
            ? list.OrderBy(x => FormatOf(x.Candidate.Copy) is { } format ? (int)QualityProfile.GroupOf(format) : (int)QualityGroup.Unknown)
                .ThenByDescending(x => QualityProfile.Score(FormatOf(x.Candidate.Copy)))
                .ThenBy(x => RankOf(x.Candidate.Copy.Source))
            : list.OrderBy(x => RankOf(x.Candidate.Copy.Source));
        return ordered.ThenBy(x => x.Index).Select(x => x.Candidate).ToList();
    }
}

/// <summary>
/// The formats of the files of an album copy.
/// </summary>
public static class AlbumFormats
{
    /// <summary>
    /// Gets the one format of the files of a copy.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The format of the first file when every file with a known format has one codec and one quality group; <see langword="null"/> when
    /// the files tell no format or are mixed.
    /// </returns>
    public static AudioFormat? Uniform(AlbumCopy copy)
    {
        var formats = copy.Tracks.Select(t => t.Format).OfType<AudioFormat>().ToList();
        return formats.Count > 0 && Mixed(copy) is false ? formats[0] : null;
    }

    /// <summary>
    /// Tells whether the files of a copy are of more than one codec or quality group (a folder with FLAC and MP3): such a copy is not a
    /// candidate of an album.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for mixed formats.
    /// </returns>
    public static bool Mixed(AlbumCopy copy) => copy.Tracks.Select(t => t.Format).OfType<AudioFormat>()
        .Select(f => (Codec(f), QualityProfile.GroupOf(f))).Distinct().Count() > 1;

    private static string Codec(AudioFormat format) => format.Codec.Trim().ToLowerInvariant() switch
    {
        "m4a" or "mp4a" or "aac" => "aac",
        var other => other,
    };
}
