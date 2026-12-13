namespace PocketMusic.Core.Playback;

/// <summary>
/// The selected source, gain and peak for an entry in the playback window.
/// </summary>
public readonly record struct LoudnessInfo(LoudnessBasis Basis, double GainDb = 0, double? Peak = null)
{
    public double DisplayGainDb => Math.Round(GainDb, 1, MidpointRounding.AwayFromZero);
    public bool RequiresLimiter => GainDb > 0 && (Peak is null || Peak * Math.Pow(10, GainDb / 20) > LoudnessPlanner.Ceiling);
}
