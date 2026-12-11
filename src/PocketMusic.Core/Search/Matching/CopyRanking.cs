using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Matching;

/// <summary>
/// The group of an audio format in the owner's profile.
/// </summary>
public enum QualityGroup
{
    /// <summary>
    /// «Preferred lossy»: MP3 and AAC from 256 kbit/s, Opus from 128 kbit/s.
    /// </summary>
    Preferred = 0,

    /// <summary>
    /// FLAC.
    /// </summary>
    Flac = 1,

    /// <summary>
    /// Other lossy audio: MP3 and AAC below 256, Opus below 128, Vorbis.
    /// </summary>
    OtherLossy = 2,

    /// <summary>
    /// The format is not known.
    /// </summary>
    Unknown = 3,
}

/// <summary>
/// The quality profile: the group of a format, and the score <c>Q</c> inside a group.
/// </summary>
public static class QualityProfile
{
    /// <summary>
    /// Gets the group of a format.
    /// </summary>
    /// <param name="format">
    /// The format, or <see langword="null"/> when the source does not tell it.
    /// </param>
    /// <returns>
    /// The group.
    /// </returns>
    public static QualityGroup GroupOf(AudioFormat? format)
    {
        if (format is null)
            return QualityGroup.Unknown;
        var kbps = format.BitrateKbps ?? 0;
        return Codec(format) switch
        {
            "flac" => QualityGroup.Flac,
            "mp3" or "aac" => kbps >= 256 ? QualityGroup.Preferred : QualityGroup.OtherLossy,
            "opus" => kbps >= 128 ? QualityGroup.Preferred : QualityGroup.OtherLossy,
            _ => QualityGroup.OtherLossy,
        };
    }

    /// <summary>
    /// Gets the score of a format inside its group: MP3 320 and AAC 256 = 1.0; Opus 160 = 0.95; MP3 256 = 0.85; FLAC = 0.7; MP3 192 = 0.5; 128 and below 0.2 to 0.4.
    /// </summary>
    /// <param name="format">
    /// The format.
    /// </param>
    /// <returns>
    /// The score; 0 when the format is not known.
    /// </returns>
    public static double Score(AudioFormat? format)
    {
        if (format is null)
            return 0;
        var kbps = format.BitrateKbps ?? 0;
        return Codec(format) switch
        {
            "mp3" => kbps >= 320 ? 1.0 : kbps >= 256 ? 0.85 : kbps >= 192 ? 0.5 : 0.3,
            "aac" => kbps >= 256 ? 1.0 : kbps >= 192 ? 0.6 : kbps >= 128 ? 0.4 : 0.3,
            "opus" => kbps >= 160 ? 0.95 : kbps >= 128 ? 0.8 : 0.4,
            "flac" => 0.7,
            _ => kbps >= 192 ? 0.5 : 0.3,
        };
    }

    private static string Codec(AudioFormat format) => format.Codec.Trim().ToLowerInvariant() switch
    {
        "m4a" or "mp4a" or "mp4a.40.2" or "aac" => "aac",
        var other => other,
    };
}

/// <summary>
/// Why a copy that came after the card was shown is better: the label «Есть копия лучше» names it.
/// </summary>
public enum BetterCopyReason
{
    /// <summary>
    /// Not better in a way the label names.
    /// </summary>
    None,

    /// <summary>
    /// «официальнее».
    /// </summary>
    Officiality,

    /// <summary>
    /// «качество выше».
    /// </summary>
    Quality,
}

/// <summary>
/// What stage 2 compares in one copy of a recording.
/// </summary>
/// <param name="Officiality">
/// 1.0, 0.8 or 0.2.
/// </param>
/// <param name="Format">
/// The format, when the source tells it.
/// </param>
/// <param name="Availability">
/// How available the copy is, 0 to 1; 1 for a source without queues.
/// </param>
/// <param name="Popularity">
/// Views or plays.
/// </param>
/// <param name="Restricted">
/// Whether the copy cannot be had without an account (a snippet of a subscription, a block of the region): it is never the best.
/// </param>
public sealed record CopyRank(double Officiality, AudioFormat? Format = null, double Availability = 1, long Popularity = 0, bool Restricted = false);

/// <summary>
/// Stage 2 of the matching: which copy of one confirmed recording is better. The order is lexicographic: officiality, the quality group
/// (an unknown format last), the score <c>Q</c> (when both tell their format), availability, and last the popularity.
/// </summary>
public sealed class CopyRanking : IComparer<CopyRank>
{
    /// <summary>
    /// The shared instance.
    /// </summary>
    public static CopyRanking Instance { get; } = new();

    /// <summary>
    /// Compares two copies: negative when <paramref name="x"/> is better.
    /// </summary>
    /// <param name="x">
    /// A copy.
    /// </param>
    /// <param name="y">
    /// Another copy.
    /// </param>
    /// <returns>
    /// Negative when the first is better, positive when the second is, 0 when they are equal.
    /// </returns>
    public int Compare(CopyRank? x, CopyRank? y)
    {
        if (x is null || y is null)
            return (x is null ? 1 : 0) - (y is null ? 1 : 0);
        if (x.Restricted != y.Restricted)
            return x.Restricted ? 1 : -1;
        var byOfficiality = y.Officiality.CompareTo(x.Officiality);
        if (byOfficiality != 0)
            return byOfficiality;
        // One order for every pair, so that it never runs in a circle: an unknown format is a group of its own after the known ones.
        var byGroup = QualityProfile.GroupOf(x.Format).CompareTo(QualityProfile.GroupOf(y.Format));
        if (byGroup != 0)
            return byGroup;
        if (x.Format is not null && y.Format is not null)
        {
            var byScore = QualityProfile.Score(y.Format).CompareTo(QualityProfile.Score(x.Format));
            if (byScore != 0)
                return byScore;
        }

        var byAvailability = y.Availability.CompareTo(x.Availability);
        return byAvailability != 0 ? byAvailability : y.Popularity.CompareTo(x.Popularity);
    }

    /// <summary>
    /// Tells why a copy that came later is better than the copy a card shows, from what the sources declared.
    /// </summary>
    /// <param name="better">
    /// The copy that came later and ranks higher.
    /// </param>
    /// <param name="shown">
    /// The copy the card shows.
    /// </param>
    /// <returns>
    /// <see cref="BetterCopyReason.Officiality"/> when it is more official, <see cref="BetterCopyReason.Quality"/> when it is higher in the
    /// quality profile, otherwise <see cref="BetterCopyReason.None"/> (only more available or more popular: no mark).
    /// </returns>
    public static BetterCopyReason ReasonOf(CopyRank better, CopyRank shown)
    {
        if (shown.Restricted && !better.Restricted)
            return BetterCopyReason.None;
        if (better.Officiality > shown.Officiality)
            return BetterCopyReason.Officiality;
        if (better.Officiality < shown.Officiality || better.Format is null || shown.Format is null)
            return BetterCopyReason.None;
        var byGroup = QualityProfile.GroupOf(better.Format).CompareTo(QualityProfile.GroupOf(shown.Format));
        if (byGroup != 0)
            return byGroup < 0 ? BetterCopyReason.Quality : BetterCopyReason.None;
        return QualityProfile.Score(better.Format) > QualityProfile.Score(shown.Format) ? BetterCopyReason.Quality : BetterCopyReason.None;
    }

    /// <summary>
    /// Gets what stage 2 compares in a result.
    /// </summary>
    /// <param name="raw">
    /// The result.
    /// </param>
    /// <returns>
    /// The rank.
    /// </returns>
    public static CopyRank Of(RawResult raw) =>
        new(raw.Officiality, raw.Format, CopyAvailability.Of(raw), raw.Popularity ?? 0, Unavailable(raw));

    /// <summary>
    /// Tells whether a copy cannot be had as it is: a snippet of a subscription, a block of the region, or a release whose page offers no
    /// stream (a Bandcamp track only for buyers).
    /// </summary>
    /// <param name="raw">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is never the best copy of a card.
    /// </returns>
    public static bool Unavailable(RawResult raw) => raw.Restriction != SourceRestriction.None || raw.StreamAvailable == false;
}
