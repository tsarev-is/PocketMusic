using PocketMusic.Core.Background;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Фоновые процессы».
/// </summary>
internal static class BackgroundTexts
{
    internal static string Title => Strings.Background_Title;
    internal static string Hint => Strings.Background_Hint;
    internal static string Battery => Strings.Background_Battery;
    internal static string BatteryHint => Strings.Background_BatteryHint;
    internal static string SectionMixes => Strings.Background_SectionMixes;
    internal static string SectionCollection => Strings.Background_SectionCollection;
    internal static string SectionUpdates => Strings.Background_SectionUpdates;
    internal static string Editions => Strings.Background_Editions;
    internal static string EditionsHint => Strings.Background_EditionsHint;
    internal static string NewMusic => Strings.Background_NewMusic;
    internal static string NewMusicHint => Strings.Background_NewMusicHint;
    internal static string Releases => Strings.Background_Releases;
    internal static string ReleasesHint => Strings.Background_ReleasesHint;
    internal static string Wishlist => Strings.Background_Wishlist;
    internal static string WishlistHint => Strings.Background_WishlistHint;
    internal static string Analysis => Strings.Background_Analysis;
    internal static string AnalysisHint => Strings.Background_AnalysisHint;
    internal static string ExtractorHint => Strings.Background_ExtractorHint;
    internal static string Tidy => Strings.Background_Tidy;
    internal static string TidyHint => Strings.Background_TidyHint;

    /// <summary>
    /// What came of the wish to run a process now.
    /// </summary>
    internal static string Start(string process, BackgroundStart start) => Loc.Format(start switch
    {
        BackgroundStart.Started => Strings.Background_Started,
        BackgroundStart.Running => Strings.Background_Running,
        BackgroundStart.NoWifi => Strings.Background_NoWifi,
        BackgroundStart.Music => Strings.Background_Music,
        _ => Strings.Background_Refused,
    }, process);

    /// <summary>
    /// The process is switched off.
    /// </summary>
    internal static string Off(string process) => Loc.Format(Strings.Background_Off, process);

    /// <summary>
    /// How a process ended.
    /// </summary>
    internal static string Result(string process, BackgroundResult result) => Loc.Format(result switch
    {
        BackgroundResult.Done => Strings.Background_Done,
        BackgroundResult.Later => Strings.Background_Later,
        _ => Strings.Background_Failed,
    }, process);
}
