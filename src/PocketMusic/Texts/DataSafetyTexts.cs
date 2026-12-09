using System.Globalization;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts of the database problem screens and the restore.
/// </summary>
public static class DataSafetyTexts
{
    /// <summary>
    /// Title when the database could not be updated.
    /// </summary>
    public const string MigrationFailedTitle = "Не удалось обновить базу";

    /// <summary>
    /// What happened to the data when the update failed.
    /// </summary>
    public const string MigrationFailedText = "Прежняя база возвращена на место, данные не потеряны. Повторите или отправьте диагностику.";

    /// <summary>
    /// Title when there is not enough space to update the database.
    /// </summary>
    public const string NoSpaceTitle = "Не хватает места для обновления базы";

    /// <summary>
    /// Title when the database was made by a newer version.
    /// </summary>
    public const string NewerSchemaTitle = "База создана более новой версией PocketMusic.";

    /// <summary>
    /// What to do when the database was made by a newer version.
    /// </summary>
    public const string NewerSchemaText = "Установите новую версию.";

    /// <summary>
    /// The button that exports the diagnostics.
    /// </summary>
    public const string ExportDiagnostics = "Экспорт диагностики";

    /// <summary>
    /// The button that tries again.
    /// </summary>
    public const string Retry = "Повторить";

    /// <summary>
    /// Title of the first-run step and of the restore screen.
    /// </summary>
    public const string RestoreQuestion = "Восстановить?";

    /// <summary>
    /// The button that starts the restore.
    /// </summary>
    public const string Restore = "Восстановить";

    /// <summary>
    /// The button that skips the restore on the first start.
    /// </summary>
    public const string StartOver = "Начать заново";

    /// <summary>
    /// Title of the restore screen.
    /// </summary>
    public const string RestoreTitle = "Восстановление из копии";

    /// <summary>
    /// Heading of the list of snapshots.
    /// </summary>
    public const string SnapshotsHeading = "Копии";

    /// <summary>
    /// The button that closes the restore screen.
    /// </summary>
    public const string Cancel = "Отмена";

    /// <summary>
    /// Heading of the password sheet.
    /// </summary>
    public const string PasswordTitle = "Пароль закрытой копии";

    /// <summary>
    /// Hint of the password field.
    /// </summary>
    public const string PasswordHint = "Пароль";

    /// <summary>
    /// The wrong password message.
    /// </summary>
    public const string WrongPassword = "Неверный пароль";

    /// <summary>
    /// The button that restores without the listening and search history.
    /// </summary>
    public const string RestoreWithoutHistory = "Восстановить без истории";

    /// <summary>
    /// The same button after the owner has been told what is lost.
    /// </summary>
    public const string ConfirmWithoutHistory = "Да, без истории";

    /// <summary>
    /// Warning when only the open part is available.
    /// </summary>
    public const string OpenPartOnly = "История прослушиваний и поиска не будет восстановлена.";

    /// <summary>
    /// Warning that the library of this phone is replaced.
    /// </summary>
    public const string ReplacesLibrary = "Библиотека этого телефона будет заменена. Прежняя база хранится до следующей копии.";

    /// <summary>
    /// A damaged snapshot.
    /// </summary>
    public const string Corrupt = "Копия повреждена";

    /// <summary>
    /// A snapshot of a newer version.
    /// </summary>
    public const string NewerVersion = "Копия сделана более новой версией PocketMusic";

    /// <summary>
    /// The restore failed and nothing changed.
    /// </summary>
    public const string RestoreFailed = "Не удалось восстановить. Библиотека не изменена.";

    /// <summary>
    /// Text of the stage «unpacking».
    /// </summary>
    public const string StageUnpacking = "Распаковка копии";

    /// <summary>
    /// Text of the stage «decrypting».
    /// </summary>
    public const string StageDecrypting = "Проверка пароля и чтение истории";

    /// <summary>
    /// Text of the stage «migrating».
    /// </summary>
    public const string StageMigrating = "Обновление базы";

    /// <summary>
    /// Text of the stage «binding».
    /// </summary>
    public const string StageBinding = "Поиск файлов на телефоне";

    /// <summary>
    /// Text of the stage «switching».
    /// </summary>
    public const string StageSwitching = "Замена библиотеки";

    private static readonly string[] Months =
    [
        "января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря",
    ];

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
        return $"Освободите около {RuNumber.Format(megabytes)} МБ и повторите.";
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
        var local = date.ToLocalTime();
        return $"{local.Day.ToString(CultureInfo.InvariantCulture)} {Months[local.Month - 1]} {local.Year.ToString(CultureInfo.InvariantCulture)}";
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
        return $"Найдена копия от {Date(date)}: {RuPlural.Track.Count(tracks)}";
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
        return $"{RuPlural.Playlist.Count(playlists)}";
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
        return $"Найдено на диске: {RuNumber.Format(found)} из {RuNumber.Format(total)}";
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
        return hasPrivate ? "Закрытая часть (история): есть" : "Закрытая часть (история): нет";
    }
}
