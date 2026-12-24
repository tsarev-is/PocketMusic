using PocketMusic.Core.Sync;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the sync with another device.
/// </summary>
public static class SyncTexts
{
    private const int NamesShown = 5;

    /// <summary>
    /// The name of the sync in the notifications.
    /// </summary>
    public static string Title => Strings.Sync_Title;

    /// <summary>
    /// What to do with the camera.
    /// </summary>
    public static string ScanHint => Strings.Sync_ScanHint;

    /// <summary>
    /// The button that closes the camera.
    /// </summary>
    public static string Cancel => Strings.Sync_Cancel;

    /// <summary>
    /// What the sync is doing now.
    /// </summary>
    /// <param name="status">
    /// Its status.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Phase(SyncStatus status) => status.Phase switch
    {
        SyncPhase.Waiting => status.Device is { } device ? Loc.Format(Strings.Sync_Looking, device) : Strings.Sync_Connecting,
        SyncPhase.Copying => Strings.Sync_Copying,
        SyncPhase.Applying => Strings.Sync_Applying,
        SyncPhase.Question => Strings.Sync_QuestionTitle,
        SyncPhase.QuestionThere => Strings.Sync_QuestionThere,
        _ => Strings.Sync_Comparing,
    };

    internal static string Failure(SyncFailure failure) => failure switch
    {
        SyncFailure.Cancelled => Strings.Sync_Cancelled,
        SyncFailure.CancelledThere => Strings.Sync_CancelledThere,
        SyncFailure.NotFound => Strings.Sync_NotFound,
        SyncFailure.Lost => Strings.Sync_Lost,
        SyncFailure.BadCode => Strings.Sync_BadCode,
        SyncFailure.CodeRefused => Strings.Sync_CodeRefused,
        SyncFailure.NotPaired => Strings.Sync_NotPaired,
        SyncFailure.Busy => Strings.Sync_Busy,
        SyncFailure.Version => Strings.Sync_Version,
        SyncFailure.NoFolder => Strings.Sync_NoFolder,
        SyncFailure.NoFolderThere => Strings.Sync_NoFolderThere,
        SyncFailure.NoSecrets => Strings.Sync_NoSecrets,
        SyncFailure.NoNetwork => Strings.Sync_NoNetwork,
        _ => Strings.Sync_Unexpected,
    };

    internal static IEnumerable<string> Question(SyncStatus status)
    {
        if (status.Question is not { } question)
            yield break;
        if (question.Tracks.Count > 0)
            yield return Loc.Format(Strings.Sync_QuestionTracks, TextFormat.Number(question.Tracks.Count), Named(question.Tracks));
        if (question.Playlists.Count > 0)
            yield return Loc.Format(Strings.Sync_QuestionPlaylists, TextFormat.Number(question.Playlists.Count), Named(question.Playlists));
        yield return Strings.Sync_QuestionHint;
    }

    // The first names, and how many more there are.
    private static string Named(IReadOnlyList<string> names)
    {
        var first = string.Join(", ", names.Take(NamesShown).Select(name => Loc.Format(Strings.Health_Quoted, name)));
        return names.Count <= NamesShown ? first : Loc.Format(Strings.Sync_QuestionMore, first, TextFormat.Number(names.Count - NamesShown));
    }

    internal static IEnumerable<string> Result(SyncResult result)
    {
        if (result is { Added: 0, Changed: 0, Trashed: 0, Failed: 0 })
            yield return Strings.Sync_NothingChanged;
        if (result.Added > 0)
            yield return Loc.Format(Strings.Sync_Added, TextFormat.Number(result.Added));
        if (result.Changed > 0)
            yield return Loc.Format(Strings.Sync_Changed, TextFormat.Number(result.Changed));
        if (result.Trashed > 0)
            yield return Loc.Format(Strings.Sync_Trashed, TextFormat.Number(result.Trashed));
        if (result.NoSpace)
            yield return Strings.Sync_NoSpace;
        if (result.Failed > 0)
        {
            yield return Loc.Format(Strings.Sync_Failed, TextFormat.Number(result.Failed));
            var titles = result.FailedTitles.Where(title => title.Length > 0).ToList();
            if (titles.Count > 0)
                yield return string.Join(", ", titles) + (result.Failed > titles.Count ? "…" : "");
        }
    }

    internal static string Last(SyncDevice device) =>
        device.LastAt is { } at ? Loc.Format(Strings.Sync_Last, DataSafetyTexts.Date(at)) : Strings.Sync_NeverSynced;
}
