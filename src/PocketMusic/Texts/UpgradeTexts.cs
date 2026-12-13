using PocketMusic.Core.Text;
using PocketMusic.Core.Upgrades;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Улучшения»: the pilot of the quality upgrades and the marks for Soulseek.
/// </summary>
public static class UpgradeTexts
{
    internal static string Title => Strings.Upgrades_Title;
    internal static string Pilot => Strings.Upgrades_Pilot;
    internal static string PilotHint => Strings.Upgrades_PilotHint;
    internal static string PilotIntro => Strings.Upgrades_PilotIntro;
    internal static string PilotLimits => Strings.Upgrades_PilotLimits;
    internal static string NothingBelow => Strings.Upgrades_NothingBelow;
    internal static string NothingBelowText => Strings.Upgrades_NothingBelowText;
    internal static string ConfirmList => Strings.Upgrades_ConfirmList;
    internal static string ChangeList => Strings.Upgrades_ChangeList;
    internal static string Allow => Strings.Upgrades_Allow;
    internal static string NotNow => Strings.Upgrades_NotNow;
    internal static string ConsentTitle => Strings.Upgrades_ConsentTitle;
    internal static string ConsentSends => Strings.Upgrades_ConsentSends;
    internal static string ConsentGood => Strings.Upgrades_ConsentGood;
    internal static string ConsentSwap => Strings.Upgrades_ConsentSwap;
    internal static string ConsentStop => Strings.Upgrades_ConsentStop;
    internal static string Stop => Strings.Upgrades_Stop;
    internal static string Report => Strings.Upgrades_Report;
    internal static string CloseReport => Strings.Upgrades_CloseReport;
    internal static string AwaitsCheck => Strings.Upgrades_AwaitsCheck;
    internal static string AwaitsCheckText => Strings.Upgrades_AwaitsCheckText;
    internal static string Decision => Strings.Upgrades_Decision;
    internal static string Passes => Strings.Upgrades_Passes;
    internal static string Failed => Strings.Upgrades_Failed;

    internal static string Marks => Strings.Upgrades_Marks;
    internal static string MarksList => Strings.Upgrades_MarksList;
    internal static string MarksHint => Strings.Upgrades_MarksHint;
    internal static string MarksConsentSends => Strings.Upgrades_MarksConsentSends;
    internal static string MarksConsentWhen => Strings.Upgrades_MarksConsentWhen;
    internal static string MarksConsentPress => Strings.Upgrades_MarksConsentPress;
    internal static string MarksAllow => Strings.Upgrades_MarksAllow;
    internal static string MarksLowYield => Strings.Upgrades_MarksLowYield;
    internal static string MarksEmpty => Strings.Upgrades_MarksEmpty;
    internal static string MarksEmptyText => Strings.Upgrades_MarksEmptyText;
    internal static string MarkTrack => Strings.Upgrades_MarkTrack;
    internal static string Marked => Strings.Upgrades_Marked;
    internal static string MarkedButOff => Strings.Upgrades_MarkedButOff;
    internal static string OpenMarks => Strings.Upgrades_OpenMarks;
    internal static string Unmark => Strings.Upgrades_Unmark;
    internal static string NotSuitable => Strings.Upgrades_NotSuitable;
    internal static string FindChanged => Strings.Upgrades_FindChanged;

    internal static string MarksValue(bool enabled, bool lowYield) => enabled ? Strings.Upgrades_MarksOn
        : lowYield ? Loc.Format(Strings.Upgrades_MarksOffLowYield, MarksLowYield) : Strings.Upgrades_MarksOff;

    internal static string MarkStatus(MarkState state) => state switch
    {
        MarkState.Found => Strings.Upgrades_MarkFound,
        MarkState.NothingYet => Strings.Upgrades_MarkNothingYet,
        MarkState.AtTarget => Strings.Upgrades_MarkAtTarget,
        MarkState.NotMeasured => Strings.Upgrades_MarkNotMeasured,
        _ => Strings.Upgrades_MarkWaiting,
    };

    internal static string Find(MarkFind find) => Loc.Format(Strings.Upgrades_Find, find.Offered, find.Current, TextFormat.Size(find.Size));

    internal static string Chosen(int tracks, long bytes) =>
        tracks == 0 ? Strings.Upgrades_NothingChosen : Loc.Format(Strings.Upgrades_Chosen, Nouns.Track.Count(tracks), TextFormat.Size(bytes));

    internal static string Stage(PilotStatus status) => status.Stage switch
    {
        PilotStage.AwaitsCheck => AwaitsCheck,
        PilotStage.NoList => Strings.Upgrades_StageNotStarted,
        PilotStage.NeedsConsent => Loc.Format(Strings.Upgrades_StageNeedsConsent, Nouns.Track.Count(status.Tracks)),
        PilotStage.Measuring => Loc.Format(Strings.Upgrades_StageMeasuring,
            TextFormat.Number(Math.Min(status.BaselineSamples, UpgradePilot.LeastSamples)), UpgradePilot.LeastSamples),
        PilotStage.Running => Loc.Format(Strings.Upgrades_StageRunning, TextFormat.Number(status.Done), Nouns.Track.Count(status.Tracks)),
        _ => Strings.Upgrades_StageFinished,
    };

    internal static string Today(UpgradeDay day) =>
        Loc.Format(Strings.Upgrades_TodayValue, Nouns.Track.Count(day.Tracks), UpgradeLimits.Pilot.Tracks, TextFormat.Size(day.Bytes),
            TextFormat.Size(UpgradeLimits.Pilot.Bytes));

    internal static string Route(UpgradeRoute route) => route == UpgradeRoute.Album ? Strings.Upgrades_RouteAlbum : Strings.Upgrades_RouteStream;

    internal static string Counts(RouteReport route) =>
        Loc.Format(Strings.Upgrades_Counts, TextFormat.Number(route.Below), TextFormat.Number(route.Available), TextFormat.Number(route.SameVersion),
            TextFormat.Number(route.Applied), TextFormat.Size(route.Bytes), TextFormat.Number(route.RequestsOnTarget));

    internal static string Yield(RouteReport route) =>
        Loc.Format(Strings.Upgrades_Yield, TextFormat.Number((decimal)Math.Round(route.Share * 100)))
        + (route.BytesPerUpgrade is { } bytes ? " · " + Loc.Format(Strings.Upgrades_PerUpgrade, TextFormat.Size(bytes)) : "");

    internal static string Decide(RouteDecision decision)
    {
        if (decision.Passed)
            return Passes;
        var reasons = new List<string>();
        if (decision.Failed.Count > 0)
            reasons.Add(Loc.Format(Strings.Upgrades_WontTurnOn, string.Join(", ", decision.Failed.Select(FailedThreshold))));
        if (decision.Missing.Count > 0)
            reasons.Add(Loc.Format(decision.Failed.Count > 0 ? Strings.Upgrades_NoData : Strings.Upgrades_WontTurnOnNoData,
                string.Join(", ", decision.Missing.Select(MissingThreshold))));
        return string.Join(". ", reasons);
    }

    private static string FailedThreshold(PilotThreshold threshold) => threshold switch
    {
        PilotThreshold.Share => Strings.Upgrades_FailedShare,
        PilotThreshold.Traffic => Strings.Upgrades_FailedTraffic,
        PilotThreshold.FalseReplacements => Strings.Upgrades_FailedFalseReplacements,
        PilotThreshold.OnTarget => Strings.Upgrades_FailedOnTarget,
        _ => Strings.Upgrades_FailedSpeed,
    };

    private static string MissingThreshold(PilotThreshold threshold) => threshold switch
    {
        PilotThreshold.Share => Strings.Upgrades_MissingShare,
        PilotThreshold.Traffic => Strings.Upgrades_MissingTraffic,
        PilotThreshold.FalseReplacements => Strings.Upgrades_MissingFalseReplacements,
        PilotThreshold.OnTarget => Strings.Upgrades_MissingOnTarget,
        _ => Strings.Upgrades_MissingSpeed,
    };

    internal static string Speed(PilotReport report) =>
        Loc.Format(Strings.Upgrades_Speed, Seconds(report.BaselineP95Ms), Seconds(report.PilotP95Ms));

    private static string Seconds(long? milliseconds) => milliseconds is { } ms
        ? Loc.Format(Strings.Upgrades_Seconds, TextFormat.Number(Math.Round(ms / 1000m, 1))) : Strings.Upgrades_NotMeasured;
}
