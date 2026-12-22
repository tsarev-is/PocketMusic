using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts of the database problem screens and the restore.
/// </summary>
public static class DataSafetyTexts
{
    /// <summary>
    /// Title when the database could not be updated.
    /// </summary>
    public static string MigrationFailedTitle => Strings.DataSafety_MigrationFailedTitle;

    /// <summary>
    /// What happened to the data when the update failed.
    /// </summary>
    public static string MigrationFailedText => Strings.DataSafety_MigrationFailedText;

    /// <summary>
    /// Title when there is not enough space to update the database.
    /// </summary>
    public static string NoSpaceTitle => Strings.DataSafety_NoSpaceTitle;

    /// <summary>
    /// Title when the database was made by a newer version.
    /// </summary>
    public static string NewerSchemaTitle => Strings.DataSafety_NewerSchemaTitle;

    /// <summary>
    /// What to do when the database was made by a newer version.
    /// </summary>
    public static string NewerSchemaText => Strings.DataSafety_NewerSchemaText;

    /// <summary>
    /// The button that exports the diagnostics.
    /// </summary>
    public static string ExportDiagnostics => Strings.DataSafety_ExportDiagnostics;

    /// <summary>
    /// The button that tries again.
    /// </summary>
    public static string Retry => Strings.DataSafety_Retry;

    /// <summary>
    /// Title of the first-run step and of the restore screen.
    /// </summary>
    public static string RestoreQuestion => Strings.DataSafety_RestoreQuestion;

    /// <summary>
    /// The button that starts the restore.
    /// </summary>
    public static string Restore => Strings.DataSafety_Restore;

    /// <summary>
    /// The button that skips the restore on the first start.
    /// </summary>
    public static string StartOver => Strings.DataSafety_StartOver;

    /// <summary>
    /// Title of the restore screen.
    /// </summary>
    public static string RestoreTitle => Strings.DataSafety_RestoreTitle;

    /// <summary>
    /// Heading of the list of snapshots.
    /// </summary>
    public static string SnapshotsHeading => Strings.DataSafety_SnapshotsHeading;

    /// <summary>
    /// The button that closes the restore screen.
    /// </summary>
    public static string Cancel => Strings.DataSafety_Cancel;

    /// <summary>
    /// Heading of the password sheet.
    /// </summary>
    public static string PasswordTitle => Strings.DataSafety_PasswordTitle;

    /// <summary>
    /// Hint of the password field.
    /// </summary>
    public static string PasswordHint => Strings.DataSafety_PasswordHint;

    /// <summary>
    /// The wrong password message.
    /// </summary>
    public static string WrongPassword => Strings.DataSafety_WrongPassword;

    /// <summary>
    /// The button that restores without the listening and search history.
    /// </summary>
    public static string RestoreWithoutHistory => Strings.DataSafety_RestoreWithoutHistory;

    /// <summary>
    /// The same button after the owner has been told what is lost.
    /// </summary>
    public static string ConfirmWithoutHistory => Strings.DataSafety_ConfirmWithoutHistory;

    /// <summary>
    /// Warning when only the open part is available.
    /// </summary>
    public static string OpenPartOnly => Strings.DataSafety_OpenPartOnly;

    /// <summary>
    /// Warning that the library of this phone is replaced.
    /// </summary>
    public static string ReplacesLibrary => Strings.DataSafety_ReplacesLibrary;

    /// <summary>
    /// A damaged snapshot.
    /// </summary>
    public static string Corrupt => Strings.DataSafety_Corrupt;

    /// <summary>
    /// A snapshot of a newer version.
    /// </summary>
    public static string NewerVersion => Strings.DataSafety_NewerVersion;

    /// <summary>
    /// A snapshot that could not be read just now: nothing is known about it yet.
    /// </summary>
    public static string NotReadable => Strings.DataSafety_NotReadable;

    /// <summary>
    /// The library of the snapshot is fine, its private part could not be read just now.
    /// </summary>
    public static string PrivateNotReadable => Strings.DataSafety_PrivateNotReadable;

    /// <summary>
    /// Shown while the snapshots are being found and checked.
    /// </summary>
    public static string Checking => Strings.ExtractorChecking;

    /// <summary>
    /// Why a part of a snapshot cannot be used.
    /// </summary>
    /// <param name="status">
    /// Status of the part; <see langword="null"/> when it is missing.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Problem(PartStatus? status)
    {
        return status switch
        {
            PartStatus.NewerVersion => NewerVersion,
            PartStatus.Unreadable => NotReadable,
            _ => Corrupt,
        };
    }

    /// <summary>
    /// The restore failed and nothing changed.
    /// </summary>
    public static string RestoreFailed => Strings.DataSafety_RestoreFailed;

    /// <summary>
    /// Text of the stage «unpacking».
    /// </summary>
    public static string StageUnpacking => Strings.DataSafety_StageUnpacking;

    /// <summary>
    /// Text of the stage «decrypting».
    /// </summary>
    public static string StageDecrypting => Strings.DataSafety_StageDecrypting;

    /// <summary>
    /// Text of the stage «migrating».
    /// </summary>
    public static string StageMigrating => Strings.DataSafety_StageMigrating;

    /// <summary>
    /// Text of the stage «binding».
    /// </summary>
    public static string StageBinding => Strings.DataSafety_StageBinding;

    /// <summary>
    /// Text of the stage «switching».
    /// </summary>
    public static string StageSwitching => Strings.DataSafety_StageSwitching;

    /// <summary>
    /// How much space to free, rounded up to whole megabytes.
    /// </summary>
    /// <param name="bytes">
    /// Bytes to free.
    /// </param>
    /// <returns>
    /// «Освободите около 120 МБ и повторите».
    /// </returns>
    public static string NoSpaceText(long bytes)
    {
        var megabytes = Math.Max(1, (bytes + 1024 * 1024 - 1) / (1024 * 1024));
        return Loc.Format(Strings.DataSafety_NoSpaceText, TextFormat.Number(megabytes));
    }

    /// <summary>
    /// A date as the owner reads it: «9 декабря 2026».
    /// </summary>
    /// <param name="date">
    /// The time of the snapshot.
    /// </param>
    /// <returns>
    /// The date in the phone's time zone.
    /// </returns>
    public static string Date(DateTimeOffset date)
    {
        return TextFormat.Current.Date(date.ToLocalTime().DateTime, withYear: true);
    }

    /// <summary>
    /// The line of the first-run step: «Найдена копия от 9 декабря 2026: 1 240 треков».
    /// </summary>
    /// <param name="date">
    /// The time of the snapshot.
    /// </param>
    /// <param name="tracks">
    /// Tracks in it.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string OfferText(DateTimeOffset date, int tracks)
    {
        return Loc.Format(Strings.DataSafety_OfferText, Date(date), Nouns.Track.Count(tracks));
    }

    /// <summary>
    /// «12 плейлистов».
    /// </summary>
    /// <param name="playlists">
    /// Number of playlists.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Playlists(int playlists)
    {
        return $"{Nouns.Playlist.Count(playlists)}";
    }

    /// <summary>
    /// «Найдено на диске: 3 из 5».
    /// </summary>
    /// <param name="found">
    /// Files found.
    /// </param>
    /// <param name="total">
    /// Files in the snapshot.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string FoundOnDisk(int found, int total)
    {
        return Loc.Format(Strings.DataSafety_FoundOnDisk, TextFormat.Number(found), TextFormat.Number(total));
    }

    /// <summary>
    /// Whether the private part is in the snapshot.
    /// </summary>
    /// <param name="hasPrivate">
    /// Whether a whole private part is there.
    /// </param>
    /// <returns>
    /// «История прослушиваний: в копии есть» or «История прослушиваний: в копии нет».
    /// </returns>
    public static string PrivatePart(bool hasPrivate)
    {
        return hasPrivate ? Strings.DataSafety_PrivatePartYes : Strings.DataSafety_PrivatePartNo;
    }
}
