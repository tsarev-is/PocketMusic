namespace PocketMusic.Core.Playback;

/// <summary>
/// Selects a ReplayGain tag and preamp for an entry using its neighboring releases.
/// </summary>
public static class LoudnessPlanner
{
    public static readonly double Ceiling = Math.Pow(10, -0.1 / 20);

    public static LoudnessInfo Plan(LoudnessMode mode, bool available, ReplayGainTags? tags,
        long? releaseId, long? previousReleaseId, long? nextReleaseId, double preampDb = 0)
    {
        if (mode == LoudnessMode.Off)
            return new(LoudnessBasis.Off);
        if (!available)
            return new(LoudnessBasis.Unavailable);

        var album = releaseId is not null && (previousReleaseId == releaseId || nextReleaseId == releaseId);
        if (album && !Finite(tags?.AlbumGain))
            album = false;
        else if (!album && !Finite(tags?.TrackGain))
            album = true;

        var gain = album ? tags?.AlbumGain : tags?.TrackGain;
        if (!Finite(gain))
            return new(LoudnessBasis.NoData);

        var total = gain!.Value + (double.IsFinite(preampDb) ? preampDb : 0);
        if (!double.IsFinite(total) || Math.Pow(10, total / 20) > float.MaxValue)
            return new(LoudnessBasis.NoData);

        var peak = album ? tags?.AlbumPeak : tags?.TrackPeak;
        return new(album ? LoudnessBasis.Album : LoudnessBasis.Track, total, Finite(peak) && peak > 0 ? peak : null);
    }

    private static bool Finite(double? value) => value is { } number && double.IsFinite(number);
}
