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
    internal const string ReviewHeading = "Нужна проверка",
        Review = "Проверить",
        Replace = "Заменить",
        ReplaceAnyway = "Заменить всё равно",
        Keep = "Оставить как есть",
        Kept = "Оставлен прежний файл",
        Comparing = "Сравниваем копии…",
        RecordingConflict = "Источник называет другую запись",
        IsrcConflict = "Коды ISRC различаются",
        AddAsNew = "Добавить как новые",
        DecideLater = "Решить позже",
        ReviewExpired = "Срок решения истёк",
        TracksAdded = "Треки добавлены",
        CopiesReplaced = "Копии заменены",
        ListenNew = "Послушать новую";

    /// <summary>
    /// The actions of a previous copy in the trash.
    /// </summary>
    internal const string ReturnPrevious = "Вернуть прежний",
        ReturnAlbum = "Вернуть прежние копии альбома",
        DeleteCopyQuestion = "Удалить копию навсегда?",
        EmptyTrashQuestion = "Очистить корзину?";

    /// <summary>
    /// The row title of a previous copy in the trash.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// «Прежняя копия: исполнитель - название», or «Повреждённая копия: …» for a copy a repair replaced.
    /// </returns>
    internal static string CopyTitle(TrashedFileCopy copy)
    {
        var name = copy.Artist.Length == 0 ? copy.Title : $"{copy.Artist} - {copy.Title}";
        return (copy.Damaged ? "Повреждённая копия: " : "Прежняя копия: ") + name;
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
    internal static string Cancelled(int position) => $"Трек {position} изменён, замена отменена";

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
        (FileSwapService.Changed, { } position) => $"Трек {position} изменён после замены",
        (FileSwapService.Changed, null) => "Трек изменён после замены",
        (FileSwapService.Removed, { } position) => $"Прежняя копия трека {position} уже удалена",
        (FileSwapService.Removed, null) => "Прежняя копия уже удалена",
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
        if (review.Candidates.Any(c => c.Decision is { Decision: PocketMusic.Core.Analysis.CopyDecision.DifferentRecording }))
            return RecheckTexts.Mismatch;
        if (review.Candidates.Select(c => c.Decision).OfType<CopyCheck>().FirstOrDefault(c => c.Decision == PocketMusic.Core.Analysis.CopyDecision.NeedsReview)
            is not { } check)
            return null;
        var why = Check(check.Reason);
        return review.Candidates.Count > 1 ? $"Трек {check.Position}: {char.ToLowerInvariant(why[0])}{why[1..]}" : why;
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
        PocketMusic.Core.Analysis.CopyReason.VersionLabels => "Возможно, другое издание (ремастер)",
        PocketMusic.Core.Analysis.CopyReason.RecordingConflict => RecordingConflict,
        PocketMusic.Core.Analysis.CopyReason.IsrcConflict => IsrcConflict,
        PocketMusic.Core.Analysis.CopyReason.Duration => "Длительность отличается",
        PocketMusic.Core.Analysis.CopyReason.Sound => "Звук отличается",
        PocketMusic.Core.Analysis.CopyReason.ContentRating => "Возможно, другая версия текста",
        PocketMusic.Core.Analysis.CopyReason.ChannelLayout => "Другое число каналов",
        PocketMusic.Core.Analysis.CopyReason.ShortTrack => "Трек слишком короткий для сравнения",
        PocketMusic.Core.Analysis.CopyReason.CandidateTranscode => "Возможно, новая копия перекодирована",
        PocketMusic.Core.Analysis.CopyReason.Unavailable => "Копии не удалось сравнить",
        _ => "Нет уверенности, что запись та же",
    };
}
