namespace PocketMusic.Core.Upgrades;

/// <summary>
/// What the pilot counted on one route.
/// </summary>
/// <param name="Route">
/// The route.
/// </param>
/// <param name="Below">
/// The tracks below the target the route was tried for.
/// </param>
/// <param name="Available">
/// The tracks with a candidate that is a gain by what the source declares.
/// </param>
/// <param name="SameVersion">
/// The decisions «та же версия».
/// </param>
/// <param name="Applied">
/// The files replaced.
/// </param>
/// <param name="Bytes">
/// The traffic, failures and looks included.
/// </param>
/// <param name="Requests">
/// The steps that went to the network.
/// </param>
/// <param name="RequestsOnTarget">
/// The steps for a track that had already reached the target; any of them fails the route.
/// </param>
public sealed record RouteReport(UpgradeRoute Route, int Below, int Available, int SameVersion, int Applied, long Bytes, int Requests, int RequestsOnTarget)
{
    /// <summary>
    /// The share of the tracks below the target that got an applied upgrade.
    /// </summary>
    public double Share => Below == 0 ? 0 : (double)Applied / Below;

    /// <summary>
    /// The traffic of one applied upgrade.
    /// </summary>
    public long? BytesPerUpgrade => Applied == 0 ? null : Bytes / Applied;
}

/// <summary>
/// The run of the labelled hard negatives: pairs that sound alike and are other recordings.
/// </summary>
/// <param name="Pairs">
/// The pairs checked.
/// </param>
/// <param name="FalseReplacements">
/// The pairs the check would have replaced.
/// </param>
public sealed record HardNegatives(int Pairs, int FalseReplacements);

/// <summary>
/// The report of the pilot and its decision for each route.
/// </summary>
/// <param name="Routes">
/// The counts of each route.
/// </param>
/// <param name="BaselineP95Ms">
/// The time to the first playable copy before the first request, 95th percentile.
/// </param>
/// <param name="BaselineSamples">
/// The downloads it was measured on.
/// </param>
/// <param name="PilotP95Ms">
/// The same time during the pilot.
/// </param>
/// <param name="PilotSamples">
/// The downloads during the pilot.
/// </param>
public sealed record PilotReport(IReadOnlyList<RouteReport> Routes, long? BaselineP95Ms, int BaselineSamples, long? PilotP95Ms, int PilotSamples)
{
    /// <summary>
    /// The least share of applied upgrades.
    /// </summary>
    public const double LeastShare = 0.15;

    /// <summary>
    /// The most traffic of one applied upgrade.
    /// </summary>
    public const long MostBytes = 25_000_000;

    /// <summary>
    /// The most the time to the first playable copy may grow.
    /// </summary>
    public const double MostSlowdown = 0.05;

    /// <summary>
    /// The least number of labelled hard negatives.
    /// </summary>
    public const int LeastPairs = 100;

    /// <summary>
    /// Whether the downloads of the owner stayed as fast as before; <see langword="null"/> without a measurement on both sides.
    /// </summary>
    public bool? KeptSpeed => BaselineP95Ms is { } before && PilotP95Ms is { } during ? during <= before * (1 + MostSlowdown) : null;

    /// <summary>
    /// Decides whether a route may work without a press. Anything not measured keeps it off.
    /// </summary>
    /// <param name="route">
    /// The counts of the route.
    /// </param>
    /// <param name="negatives">
    /// The run of the hard negatives, or <see langword="null"/> while it has not been made.
    /// </param>
    /// <returns>
    /// The decision with the thresholds that stand in the way.
    /// </returns>
    public RouteDecision Judge(RouteReport route, HardNegatives? negatives)
    {
        (PilotThreshold Threshold, bool? Holds)[] thresholds =
        [
            (PilotThreshold.Share, route.Below == 0 ? null : route.Share >= LeastShare),
            (PilotThreshold.Traffic, route.BytesPerUpgrade is { } bytes ? bytes <= MostBytes : null),
            (PilotThreshold.FalseReplacements, negatives switch
            {
                { FalseReplacements: > 0 } => false,
                { Pairs: >= LeastPairs } => true,
                _ => null,
            }),
            (PilotThreshold.OnTarget, route.RequestsOnTarget == 0),
            (PilotThreshold.Speed, KeptSpeed),
        ];
        return new RouteDecision(route.Route, thresholds.Where(t => t.Holds == false).Select(t => t.Threshold).ToList(),
            thresholds.Where(t => t.Holds is null).Select(t => t.Threshold).ToList());
    }
}

/// <summary>
/// The five thresholds of a route.
/// </summary>
public enum PilotThreshold
{
    /// <summary>
    /// At least 15 % of the tracks below the target got an applied upgrade.
    /// </summary>
    Share,

    /// <summary>
    /// At most 25 MB of traffic for one applied upgrade.
    /// </summary>
    Traffic,

    /// <summary>
    /// No false replacement on at least 100 labelled hard negatives.
    /// </summary>
    FalseReplacements,

    /// <summary>
    /// No request for a track that reached the target.
    /// </summary>
    OnTarget,

    /// <summary>
    /// The first playable copy of the owner's downloads comes at most 5 % later than before.
    /// </summary>
    Speed,
}

/// <summary>
/// The decision about a route.
/// </summary>
/// <param name="Route">
/// The route.
/// </param>
/// <param name="Failed">
/// The thresholds it did not reach.
/// </param>
/// <param name="Missing">
/// The thresholds without evidence.
/// </param>
public sealed record RouteDecision(UpgradeRoute Route, IReadOnlyList<PilotThreshold> Failed, IReadOnlyList<PilotThreshold> Missing)
{
    /// <summary>
    /// Whether the route may work without a press: all five thresholds hold.
    /// </summary>
    public bool Passed => Failed.Count == 0 && Missing.Count == 0;
}

/// <summary>
/// What the pilot needs from the copy check before its first request (it starts after the calibration).
/// </summary>
/// <param name="Calibrated">
/// Whether the check may confirm «та же версия» by itself. Until then every copy waits for the owner, so the pilot could measure nothing.
/// </param>
/// <param name="Negatives">
/// The run of the labelled hard negatives, or <see langword="null"/> while it has not been made.
/// </param>
public sealed record CopyCheckEvidence(bool Calibrated, HardNegatives? Negatives = null)
{
    /// <summary>
    /// The evidence this version of the app ships with. The routes of the pilot take their copies from YouTube, so the pilot
    /// waits for the calibration of that class, whatever other classes passed.
    /// </summary>
    public static CopyCheckEvidence Shipped { get; } = new(Analysis.CopyVerdict.CalibrationPassed
        && Analysis.CopyCalibration.Shipped.YouTubeCounterpart);
}
