using PocketMusic.Core.Text;
using PocketMusic.Core.Upgrades;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the marks for Soulseek and of the copies they find.
/// </summary>
public static class UpgradeTexts
{
    internal static string NotNow => Strings.Upgrades_NotNow;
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
}
