using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Искать музыку в лучшем качестве»: the switch with its sheet and its choices, and the better copies found.
/// </summary>
internal static class AlbumQualityTexts
{
    internal static string Operation => Strings.AlbumQuality_Operation;
    internal static string Switch => Strings.AlbumQuality_Switch;
    internal static string SwitchHint => Strings.AlbumQuality_SwitchHint;
    internal static string Prompt => Strings.AlbumQuality_Prompt;
    internal static string Sends => Strings.AlbumQuality_Sends;
    internal static string When => Loc.Format(Strings.AlbumQuality_When, TextFormat.Number(AlbumQualityCheck.PerDay));
    internal static string Result => Strings.AlbumQuality_Result;
    internal static string Never => Strings.AlbumQuality_Never;
    internal static string ServiceConnects => Strings.AlbumQuality_ServiceConnects;
    internal static string Found => Strings.AlbumQuality_Found;
    internal static string Refuse => Strings.AlbumQuality_Refuse;
    internal static string Unavailable => Strings.AlbumQuality_Unavailable;
    internal static string LooksForAnother => Strings.AlbumQuality_LooksForAnother;
    internal static string Checking => Strings.ExtractorChecking;
    internal static string Goal => Strings.AlbumQuality_Goal;
    internal static string GoalHint => Strings.AlbumQuality_GoalHint;
    internal static string ReplacementOperation => Strings.AlbumQuality_ReplacementOperation;
    internal static string WhenFound => Strings.AlbumQuality_WhenFound;
    internal static string WhenFoundHint => Strings.AlbumQuality_WhenFoundHint;
    internal static string ReplaceTitle => Strings.AlbumQuality_ReplaceTitle;
    internal static string ReplaceDownloads => Strings.AlbumQuality_ReplaceDownloads;
    internal static string ReplaceKept => Strings.AlbumQuality_ReplaceKept;
    internal static string Replaced => Strings.AlbumQuality_Replaced;
    internal static string Restore => Strings.AlbumQuality_Restore;

    /// <summary>
    /// The limits of «Заменять автоматически»: «не больше 20 копий и 250 МБ в день».
    /// </summary>
    internal static string ReplaceWhen => Loc.Format(Strings.AlbumQuality_ReplaceWhen, TextFormat.Number(QualityReplacements.Limit.Items),
        TextFormat.Size(QualityReplacements.Limit.Bytes));

    /// <summary>
    /// The value of «Когда найдена копия лучше»: «Предлагать» or «Заменять автоматически».
    /// </summary>
    internal static string WhenFoundName(bool automatic) => automatic ? Strings.AlbumQuality_WhenFoundReplace : Strings.AlbumQuality_WhenFoundOffer;

    /// <summary>
    /// The line of an automatic replacement: «MP3 320 · Soulseek вместо Opus 138».
    /// </summary>
    internal static string Replacement(AutoReplaced replaced) =>
        Loc.Format(Strings.AlbumQuality_Offer, replaced.Quality, replaced.Source, replaced.PreviousQuality);

    /// <summary>
    /// The value of «Достаточное качество» on its row: «Обычное», «MP3 320», «Без потерь».
    /// </summary>
    internal static string GoalName(QualityGoal goal) => goal switch
    {
        QualityGoal.High => Strings.AlbumQuality_GoalHigh,
        QualityGoal.Lossless => Strings.AlbumQuality_GoalLossless,
        _ => Strings.AlbumQuality_GoalStandard,
    };

    /// <summary>
    /// A choice of «Достаточное качество» with what it takes: «Обычное: Opus 128, MP3 и AAC 256».
    /// </summary>
    internal static string GoalChoice(QualityGoal goal) => goal switch
    {
        QualityGoal.High => Strings.AlbumQuality_GoalHighChoice,
        QualityGoal.Lossless => Strings.AlbumQuality_GoalLosslessChoice,
        _ => Strings.AlbumQuality_GoalStandardChoice,
    };

    /// <summary>
    /// The line of an offer: «MP3 320 · Soulseek вместо Opus 138».
    /// </summary>
    internal static string Offer(QualityOffer offer) => Loc.Format(Strings.AlbumQuality_Offer, offer.Quality, offer.Source, offer.CurrentQuality);

    /// <summary>
    /// The button on the page of the album: «Есть копия лучше: MP3 320».
    /// </summary>
    internal static string AlbumButton(string quality) => Loc.Format(Strings.AlbumQuality_AlbumButton, quality);
}
