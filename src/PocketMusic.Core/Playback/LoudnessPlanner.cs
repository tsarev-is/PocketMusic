using PocketMusic.Core.Analysis;

namespace PocketMusic.Core.Playback;

/// <summary>
/// Selects a ReplayGain tag and preamp for an entry using its neighboring releases.
/// </summary>
public static class LoudnessPlanner
{
    public static readonly double Ceiling = Math.Pow(10, -0.1 / 20);

    /// <summary>
    /// The loudness every track is brought to, LUFS: the level of the streaming services, so that the music is as loud as in
    /// other apps.
    /// </summary>
    public const double TargetLufs = -14;

    /// <summary>
    /// What the gains of the tags and of the analysis lead to, LUFS: the reference of ReplayGain 2.
    /// </summary>
    public const double ReferenceLufs = AnalysisTuning.TargetLufs;

    /// <summary>
    /// The gain added to every stored gain, dB, to reach <see cref="TargetLufs"/> instead of <see cref="ReferenceLufs"/>.
    /// </summary>
    public const double TargetShiftDb = TargetLufs - ReferenceLufs;

    /// <summary>
    /// The loudness taken for a network track before it is measured, LUFS: a loud modern master, as most of them are.
    /// </summary>
    public const double UnmeasuredLufs = -9;

    /// <summary>
    /// Plans the gain of an entry.
    /// </summary>
    /// <param name="mode">
    /// «Выравнивание громкости».
    /// </param>
    /// <param name="available">
    /// Whether the player can apply a gain.
    /// </param>
    /// <param name="tags">
    /// The gains and peaks, relative to <see cref="ReferenceLufs"/>.
    /// </param>
    /// <param name="releaseId">
    /// The release of the entry.
    /// </param>
    /// <param name="previousReleaseId">
    /// The release of the entry before it.
    /// </param>
    /// <param name="nextReleaseId">
    /// The release of the entry after it.
    /// </param>
    /// <param name="preampDb">
    /// «Предусилитель».
    /// </param>
    /// <param name="estimate">
    /// Whether a track without a gain is taken as <see cref="UnmeasuredLufs"/> (a network track that is not measured yet)
    /// instead of playing as it is.
    /// </param>
    /// <returns>
    /// What the player applies.
    /// </returns>
    public static LoudnessInfo Plan(LoudnessMode mode, bool available, ReplayGainTags? tags,
        long? releaseId, long? previousReleaseId, long? nextReleaseId, double preampDb = 0, bool estimate = false)
    {
        if (mode == LoudnessMode.Off)
            return new(LoudnessBasis.Off);
        if (!available)
            return new(LoudnessBasis.Unavailable);

        var preamp = double.IsFinite(preampDb) ? preampDb : 0;
        var album = releaseId is not null && (previousReleaseId == releaseId || nextReleaseId == releaseId);
        if (album && !Finite(tags?.AlbumGain))
            album = false;
        else if (!album && !Finite(tags?.TrackGain))
            album = true;

        var gain = album ? tags?.AlbumGain : tags?.TrackGain;
        if (!Finite(gain))
            return estimate ? new(LoudnessBasis.Estimated, TargetLufs - UnmeasuredLufs + preamp) : new(LoudnessBasis.NoData);

        var total = gain!.Value + TargetShiftDb + preamp;
        if (!double.IsFinite(total) || Math.Pow(10, total / 20) > float.MaxValue)
            return new(LoudnessBasis.NoData);

        var peak = album ? tags?.AlbumPeak : tags?.TrackPeak;
        return new(album ? LoudnessBasis.Album : LoudnessBasis.Track, total, Finite(peak) && peak > 0 ? peak : null);
    }

    private static bool Finite(double? value) => value is { } number && double.IsFinite(number);
}
