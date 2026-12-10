using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// Russian copy for importing an export.
/// </summary>
public static class HistoryImportTexts
{
    /// <summary>
    /// The settings row and the screen title.
    /// </summary>
    public const string SettingsEntry = "Импорт выгрузок";

    /// <summary>
    /// The home empty-state action.
    /// </summary>
    public const string HomeButton = "Импорт истории";

    /// <summary>
    /// The file button.
    /// </summary>
    public const string PickFile = "Выбрать файл";

    /// <summary>
    /// What the intro lists when there is no past import.
    /// </summary>
    public const string Supported =
        "Поддерживаются: Spotify (плейлисты, библиотека, история), Google Takeout (YouTube Music), M3U, CSV и текст, в котором исполнитель и название разделены тире";

    /// <summary>
    /// Where the owner gets an export. Shown with <see cref="Supported"/>.
    /// </summary>
    public const string HowTo =
        "Spotify: сайт, учётная запись, конфиденциальность, «Загрузить данные». Google: Takeout, YouTube и YouTube Music, история в JSON.";

    /// <summary>
    /// A file could not be read.
    /// </summary>
    public const string ReadFailed = "Не удалось прочитать файл. Выберите его ещё раз.";

    /// <summary>
    /// A file that is none of those.
    /// </summary>
    public const string Unrecognized = "Не похоже на выгрузку Spotify, Google Takeout или список треков · " + Supported;

    /// <summary>
    /// Takeout history that arrived as HTML.
    /// </summary>
    public const string HtmlHistory = "История в формате HTML не поддерживается · При выгрузке выберите формат JSON";

    /// <summary>
    /// A ZIP that failed the shared archive limits.
    /// </summary>
    public const string UnsafeArchive = "Архив повреждён или небезопасен";

    /// <summary>
    /// Stops a parse. The library is left as it was.
    /// </summary>
    public const string CancelParse = "Отменить";

    /// <summary>
    /// Leaves the preview without writing.
    /// </summary>
    public const string Cancel = "Отмена";

    /// <summary>
    /// Writes the preview.
    /// </summary>
    public const string Import = "Импортировать";

    /// <summary>
    /// Loved tracks that are in the collection become hearts. On by default.
    /// </summary>
    public const string Hearts = "Отметить любимым";

    /// <summary>
    /// Missing tracks go to «Желаемое». On by default.
    /// </summary>
    public const string ToWishlist = "Недостающее в желаемое";

    /// <summary>
    /// Accepts a review.
    /// </summary>
    public const string ThisOne = "Это он";

    /// <summary>
    /// Rejects a review.
    /// </summary>
    public const string NotThis = "Не он";

    /// <summary>
    /// The review heading.
    /// </summary>
    public const string Review = "Проверьте";

    /// <summary>
    /// An export with no playlists, no loved tracks and no listens.
    /// </summary>
    public const string Empty = "В выгрузке нет музыки для импорта";

    /// <summary>
    /// The same file was already applied.
    /// </summary>
    public const string AlreadyEverything = "Уже импортировано: всё";

    /// <summary>
    /// Shown after a process died during apply, and the way back to the file picker.
    /// </summary>
    public const string Interrupted = "Импорт прерван · Начать снова";

    /// <summary>
    /// Removes what an import wrote, after a confirmation.
    /// </summary>
    public const string Delete = "Удалить импортированное";

    /// <summary>
    /// The confirmation.
    /// </summary>
    public const string DeleteQuestion = "Удалить импортированное?";

    /// <summary>
    /// Confirms the deletion.
    /// </summary>
    public const string DeleteConfirm = "Удалить";

    /// <summary>
    /// A grey row and a missing pair.
    /// </summary>
    public const string NotInCollection = "Нет в коллекции";

    /// <summary>
    /// The action on a grey row.
    /// </summary>
    public const string FindOne = "Найти и скачать";

    /// <summary>
    /// «Желаемое» while a copy is queued. The search itself is not started by the import.
    /// </summary>
    public const string SearchingCopy = "ищем копию";

    public const string SearchResults = "Результаты в «Желаемом»";
    public const string SearchFailed = "Не удалось найти копии";

    /// <summary>
    /// The column sheet.
    /// </summary>
    public const string ColumnsTitle = "Столбцы";

    /// <summary>
    /// Applies the chosen columns.
    /// </summary>
    public const string ColumnsApply = "Дальше";

    /// <summary>
    /// Progress while a history is read. The numbers use a non-breaking thousands separator.
    /// </summary>
    /// <param name="done">
    /// Records read.
    /// </param>
    /// <param name="estimated">
    /// A guess of the total.
    /// </param>
    /// <returns>
    /// «Разбираем: 42 000 из ~120 000 записей».
    /// </returns>
    public static string Progress(long done, long estimated)
    {
        return "Разбираем: " + RuNumber.Format(done) + " из ~" + RuNumber.Format(Math.Max(done, estimated)) + " записей";
    }

    /// <summary>
    /// The preview line. Zero parts are left out, so an export without history does not mention listens.
    /// </summary>
    /// <param name="numbers">
    /// The counts for the answers so far.
    /// </param>
    /// <returns>
    /// The line, or «Уже импортировано: всё».
    /// </returns>
    public static string Summary(PreviewNumbers numbers)
    {
        if (numbers.EverythingAlready && !numbers.Empty)
        {
            return AlreadyEverything;
        }

        if (numbers.Empty)
        {
            return Empty;
        }

        var parts = new List<string>();
        var newPlaylists = Math.Max(0, numbers.Playlists - numbers.AlreadyPlaylists);
        if (newPlaylists > 0)
        {
            parts.Add(RuPlural.Playlist.Count(newPlaylists));
        }

        if (numbers.AlreadyPlaylists > 0)
        {
            parts.Add(RuNumber.Format(numbers.AlreadyPlaylists) + " уже есть");
        }

        parts.Add(RuPlural.Track.Count(numbers.Found) + " найдено");
        if (numbers.Review > 0)
        {
            parts.Add(RuNumber.Format(numbers.Review) + " проверьте");
        }

        if (numbers.Missing > 0)
        {
            parts.Add(RuNumber.Format(numbers.Missing) + " нет в коллекции");
        }

        var newListens = Math.Max(0, numbers.Listens - numbers.AlreadyListens);
        if (newListens > 0)
        {
            parts.Add(new RuPlural("прослушивание", "прослушивания", "прослушиваний").Count(newListens));
        }

        if (numbers.AlreadyListens > 0)
        {
            parts.Add(RuNumber.Format(numbers.AlreadyListens) + " уже в истории");
        }

        if (numbers.Loved > 0)
        {
            parts.Add(new RuPlural("любимый", "любимых", "любимых").Count(numbers.Loved));
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Lines that were not read.
    /// </summary>
    /// <param name="count">
    /// How many.
    /// </param>
    /// <returns>
    /// «3 строки не распознаны».
    /// </returns>
    public static string UnrecognizedLines(int count)
    {
        return new RuPlural("строка не распознана", "строки не распознаны", "строк не распознаны").Count(count);
    }

    /// <summary>
    /// One past import: where it came from and the day it was written.
    /// </summary>
    /// <param name="sourceLabel">
    /// «Из Spotify» and the other origin labels.
    /// </param>
    /// <param name="createdAtUtcMs">
    /// When the import was written, in unix milliseconds.
    /// </param>
    /// <returns>
    /// The row text.
    /// </returns>
    public static string PastLine(string sourceLabel, long createdAtUtcMs)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(createdAtUtcMs).ToLocalTime();
        return sourceLabel + " · " + at.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The button that queues «Желаемое» without opening the network.
    /// </summary>
    /// <param name="count">
    /// Idle rows.
    /// </param>
    /// <returns>
    /// «Найти и скачать недостающее (N)».
    /// </returns>
    public static string FindMissing(int count)
    {
        return "Найти и скачать недостающее (" + RuNumber.Format(count) + ")";
    }

    /// <summary>
    /// The export side of a review row.
    /// </summary>
    /// <param name="label">
    /// Artist and title as the export wrote them.
    /// </param>
    /// <returns>
    /// «В выгрузке: …».
    /// </returns>
    public static string InExport(string label) => "В выгрузке: " + label;

    /// <summary>
    /// The collection side of a review row.
    /// </summary>
    /// <param name="candidate">
    /// The collection artist and title.
    /// </param>
    /// <param name="album">
    /// The album, when the row has one.
    /// </param>
    /// <param name="durationMs">
    /// The collection duration, when it is known.
    /// </param>
    /// <returns>
    /// «В коллекции: … · альбом · длительность».
    /// </returns>
    public static string InCollection(string candidate, string album, long? durationMs)
    {
        var parts = new List<string> { candidate };
        if (!string.IsNullOrWhiteSpace(album))
        {
            parts.Add(album);
        }

        if (durationMs is > 0)
        {
            parts.Add(RuDuration.Track(TimeSpan.FromMilliseconds(durationMs.Value)));
        }

        return "В коллекции: " + string.Join(" · ", parts);
    }

    /// <summary>
    /// What was written, and what was left out. Shown under the preview once the import has finished.
    /// </summary>
    /// <param name="playlists">
    /// Playlists written.
    /// </param>
    /// <param name="hearts">
    /// Hearts written.
    /// </param>
    /// <param name="listens">
    /// Plays written.
    /// </param>
    /// <param name="wishes">
    /// «Желаемое» rows written.
    /// </param>
    /// <param name="unmatched">
    /// Pairs left unmatched.
    /// </param>
    /// <param name="skippedPlaylists">
    /// Playlists already stored.
    /// </param>
    /// <param name="skippedListens">
    /// Plays already stored.
    /// </param>
    /// <returns>
    /// The result line.
    /// </returns>
    public static string Result(int playlists, int hearts, int listens, int wishes, int unmatched, int skippedPlaylists, int skippedListens)
    {
        var added = new List<string>();
        if (playlists > 0)
        {
            added.Add(RuPlural.Playlist.Count(playlists));
        }

        if (hearts > 0)
        {
            added.Add(new RuPlural("любимый", "любимых", "любимых").Count(hearts));
        }

        if (listens > 0)
        {
            added.Add(new RuPlural("прослушивание", "прослушивания", "прослушиваний").Count(listens));
        }

        if (wishes > 0)
        {
            added.Add(RuNumber.Format(wishes) + " в «Желаемом»");
        }

        var parts = new List<string>
        {
            added.Count == 0 ? "Ничего нового не добавлено" : "Добавлено: " + string.Join(" · ", added),
        };
        if (unmatched > 0)
        {
            parts.Add(RuNumber.Format(unmatched) + " не сопоставлено");
        }

        if (skippedPlaylists > 0)
        {
            parts.Add(RuNumber.Format(skippedPlaylists) + " уже есть");
        }

        if (skippedListens > 0)
        {
            parts.Add(RuNumber.Format(skippedListens) + " уже в истории");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// One past import, with the counts in words.
    /// </summary>
    /// <param name="import">
    /// The stored batch.
    /// </param>
    /// <returns>
    /// «Из Spotify · 10.12.2026 · 1 плейлист».
    /// </returns>
    public static string PastSummary(PastImport import)
    {
        var parts = new List<string> { PastLine(HistoryImportService.OriginLabel(Kind(import.Source)), import.CreatedAt) };
        if (import.PlaylistCount > 0)
        {
            parts.Add(RuPlural.Playlist.Count(import.PlaylistCount));
        }

        if (import.ListenCount > 0)
        {
            parts.Add(new RuPlural("прослушивание", "прослушивания", "прослушиваний").Count(import.ListenCount));
        }

        if (import.LovedCount > 0)
        {
            parts.Add(new RuPlural("любимый", "любимых", "любимых").Count(import.LovedCount));
        }

        if (import.WishlistCount > 0)
        {
            parts.Add(RuNumber.Format(import.WishlistCount) + " в «Желаемом»");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// The confirmation, naming what the delete removes.
    /// </summary>
    /// <param name="import">
    /// The batch, or <see langword="null"/> when only the question is known.
    /// </param>
    /// <returns>
    /// The question.
    /// </returns>
    public static string DeleteDetail(PastImport? import)
    {
        if (import is null)
        {
            return DeleteQuestion + " Треки коллекции останутся.";
        }

        var parts = new List<string>();
        if (import.PlaylistCount > 0)
        {
            parts.Add(RuPlural.Playlist.Count(import.PlaylistCount));
        }

        if (import.ListenCount > 0)
        {
            parts.Add(new RuPlural("прослушивание", "прослушивания", "прослушиваний").Count(import.ListenCount));
        }

        if (import.LovedCount > 0)
        {
            parts.Add(new RuPlural("любимый", "любимых", "любимых").Count(import.LovedCount));
        }

        if (import.WishlistCount > 0)
        {
            parts.Add(RuNumber.Format(import.WishlistCount) + " в «Желаемом»");
        }

        var list = parts.Count == 0 ? "записи этого импорта" : string.Join(", ", parts);
        return "Удалить импортированное? Будут удалены " + list + ". Треки коллекции останутся.";
    }

    private static ExportKind Kind(string source) => source switch
    {
        "youtube_music" => ExportKind.YouTubeMusic,
        "spotify_extended" => ExportKind.SpotifyExtended,
        "m3u" => ExportKind.M3u,
        "csv" => ExportKind.Csv,
        "text" => ExportKind.Text,
        _ => ExportKind.Spotify,
    };
}
