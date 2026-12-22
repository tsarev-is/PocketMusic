using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of replacing a track's file with another copy: «Нужна проверка», the previous
/// copy in the trash, «Вернуть прежний» and why it is not available.
/// </summary>
public static class FileSwapTexts
{
    /// <summary>
    /// The section of replacements that wait for the owner's decision, and its actions.
    /// </summary>
    internal static string ReviewHeading => Strings.FileSwap_ReviewHeading;
    internal static string Review => Strings.FileSwap_Review;
    internal static string Replace => Strings.FileSwap_Replace;
    internal static string ReplaceAnyway => Strings.FileSwap_ReplaceAnyway;
    internal static string Keep => Strings.FileSwap_Keep;
    internal static string Kept => Strings.FileSwap_Kept;
    internal static string Comparing => Strings.FileSwap_Comparing;
    internal static string RecordingConflict => Strings.FileSwap_RecordingConflict;
    internal static string IsrcConflict => Strings.FileSwap_IsrcConflict;
    internal static string AddAsNew => Strings.FileSwap_AddAsNew;
    internal static string DecideLater => Strings.FileSwap_DecideLater;
    internal static string ReviewExpired => Strings.FileSwap_ReviewExpired;
    internal static string TracksAdded => Strings.FileSwap_TracksAdded;
    internal static string CopiesReplaced => Strings.FileSwap_CopiesReplaced;
    internal static string ListenNew => Strings.FileSwap_ListenNew;

    /// <summary>
    /// The actions of a previous copy in the trash.
    /// </summary>
    internal static string ReturnPrevious => Strings.FileSwap_ReturnPrevious;
    internal static string ReturnAlbum => Strings.FileSwap_ReturnAlbum;
    internal static string DeleteCopyQuestion => Strings.FileSwap_DeleteCopyQuestion;
    internal static string EmptyTrashQuestion => Strings.FileSwap_EmptyTrashQuestion;

    /// <summary>
    /// The row title of a previous copy in the trash.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// «Прежняя копия: исполнитель - название», or «Повреждённая копия: ...» for a copy a repair replaced.
    /// </returns>
    internal static string CopyTitle(TrashedFileCopy copy)
    {
        var name = copy.Artist.Length == 0 ? copy.Title : $"{copy.Artist} - {copy.Title}";
        return Loc.Format(copy.Damaged ? Strings.FileSwap_DamagedCopy : Strings.FileSwap_PreviousCopy, name);
    }

    /// <summary>
    /// Why a replacement waiting for a decision was cancelled.
    /// </summary>
    /// <param name="position">
    /// The number of the changed track.
    /// </param>
    /// <returns>
    /// «Трек 3 изменён, замена отменена».
    /// </returns>
    internal static string Cancelled(int position) => Loc.Format(Strings.FileSwap_Cancelled, position);

    /// <summary>
    /// Why «Вернуть прежний» or the album undo is not available.
    /// </summary>
    /// <param name="result">
    /// The unavailable undo.
    /// </param>
    /// <returns>
    /// «Трек 3 изменён после замены», «Прежняя копия трека 7 уже удалена» and the like.
    /// </returns>
    internal static string UndoUnavailable(FileSwapResult result) => (result.Reason, result.TrackPosition) switch
    {
        (FileSwapService.Changed, { } position) => Loc.Format(Strings.FileSwap_TrackChanged, position),
        (FileSwapService.Changed, null) => Strings.FileSwap_Changed,
        (FileSwapService.Removed, { } position) => Loc.Format(Strings.FileSwap_TrackPreviousDeleted, position),
        (FileSwapService.Removed, null) => Strings.FileSwap_PreviousDeleted,
        _ => Strings.SettingsFailed,
    };
    /// <summary>
    /// Why a replacement waits in «Нужна проверка»: the conflict the journal names, or what the copy check found, with the track of an
    /// album that needs the owner's look.
    /// </summary>
    /// <param name="review">
    /// The waiting replacement.
    /// </param>
    /// <returns>
    /// «Источник называет другую запись», «Трек 3: возможно, другое издание (ремастер)», or <see langword="null"/>.
    /// </returns>
    internal static string? Reason(FileSwapReview review)
    {
        if (review.Status.Reason == FileSwapService.RecordingConflict)
            return RecordingConflict;
        if (review.Status.Reason == FileSwapService.IsrcConflict)
            return IsrcConflict;
        if (review.Candidates.Select(c => c.Decision).FirstOrDefault(c => c is { Decision: PocketMusic.Core.Analysis.CopyDecision.DifferentRecording }) is { } other)
        {
            var found = Check(other.Reason);
            return other.Reason is PocketMusic.Core.Analysis.CopyReason.Sound or PocketMusic.Core.Analysis.CopyReason.Duration
                ? Loc.Format(Strings.FileSwap_OtherRecording, RecheckTexts.Mismatch, char.ToLowerInvariant(found[0]) + found[1..]) : RecheckTexts.Mismatch;
        }
        if (review.Candidates.Select(c => c.Decision).OfType<CopyCheck>().FirstOrDefault(c => c.Decision == PocketMusic.Core.Analysis.CopyDecision.NeedsReview)
            is not { } check)
            return null;
        var why = Check(check.Reason);
        return review.Candidates.Count > 1 ? Loc.Format(Strings.FileSwap_TrackReason, check.Position, char.ToLowerInvariant(why[0]) + why[1..]) : why;
    }

    /// <summary>
    /// What the copy check found.
    /// </summary>
    /// <param name="reason">
    /// The reason of the check.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string Check(PocketMusic.Core.Analysis.CopyReason reason) => reason switch
    {
        PocketMusic.Core.Analysis.CopyReason.VersionLabels => Strings.FileSwap_CheckVersionLabels,
        PocketMusic.Core.Analysis.CopyReason.RecordingConflict => RecordingConflict,
        PocketMusic.Core.Analysis.CopyReason.IsrcConflict => IsrcConflict,
        PocketMusic.Core.Analysis.CopyReason.Duration => Strings.FileSwap_CheckDuration,
        PocketMusic.Core.Analysis.CopyReason.Sound => Strings.FileSwap_CheckSound,
        PocketMusic.Core.Analysis.CopyReason.ContentRating => Strings.FileSwap_CheckContentRating,
        PocketMusic.Core.Analysis.CopyReason.ChannelLayout => Strings.FileSwap_CheckChannelLayout,
        PocketMusic.Core.Analysis.CopyReason.ShortTrack => Strings.FileSwap_CheckShortTrack,
        PocketMusic.Core.Analysis.CopyReason.CandidateTranscode => Strings.FileSwap_CheckCandidateTranscode,
        PocketMusic.Core.Analysis.CopyReason.Unavailable => Strings.FileSwap_CheckUnavailable,
        _ => Strings.FileSwap_CheckUnsure,
    };
}
