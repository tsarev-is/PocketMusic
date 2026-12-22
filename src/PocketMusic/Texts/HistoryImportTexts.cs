using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts for importing an export.
/// </summary>
public static class HistoryImportTexts
{
    /// <summary>
    /// The settings row and the screen title.
    /// </summary>
    public static string SettingsEntry => Strings.HistoryImport_SettingsEntry;

    /// <summary>
    /// The home empty-state action.
    /// </summary>
    public static string HomeButton => Strings.HistoryImport_HomeButton;

    /// <summary>
    /// The file button.
    /// </summary>
    public static string PickFile => Strings.HistoryImport_PickFile;

    /// <summary>
    /// What the intro lists when there is no past import.
    /// </summary>
    public static string Supported => Strings.HistoryImport_Supported;

    /// <summary>
    /// Where the owner gets an export. Shown with <see cref="Supported"/>.
    /// </summary>
    public static string HowTo => Strings.HistoryImport_HowTo;

    /// <summary>
    /// A file could not be read.
    /// </summary>
    public static string ReadFailed => Strings.HistoryImport_ReadFailed;

    /// <summary>
    /// A file that is none of those.
    /// </summary>
    public static string Unrecognized => Loc.Format(Strings.HistoryImport_Unrecognized, Supported);

    /// <summary>
    /// Takeout history that arrived as HTML.
    /// </summary>
    public static string HtmlHistory => Strings.HistoryImport_HtmlHistory;

    /// <summary>
    /// A ZIP that failed the shared archive limits.
    /// </summary>
    public static string UnsafeArchive => Strings.HistoryImport_UnsafeArchive;

    /// <summary>
    /// Stops a parse. The library is left as it was.
    /// </summary>
    public static string CancelParse => Strings.HistoryImport_CancelParse;

    /// <summary>
    /// Leaves the preview without writing.
    /// </summary>
    public static string Cancel => Strings.HistoryImport_Cancel;

    /// <summary>
    /// Writes the preview.
    /// </summary>
    public static string Import => Strings.HistoryImport_Import;

    /// <summary>
    /// Loved tracks that are in the collection become hearts. On by default.
    /// </summary>
    public static string Hearts => Strings.HistoryImport_Hearts;

    /// <summary>
    /// Missing tracks go to «Желаемое». On by default.
    /// </summary>
    public static string ToWishlist => Strings.HistoryImport_ToWishlist;

    /// <summary>
    /// Accepts a review.
    /// </summary>
    public static string ThisOne => Strings.HistoryImport_ThisOne;

    /// <summary>
    /// Rejects a review.
    /// </summary>
    public static string NotThis => Strings.HistoryImport_NotThis;

    /// <summary>
    /// The review heading.
    /// </summary>
    public static string Review => Strings.HistoryImport_Review;

    /// <summary>
    /// An export with no playlists, no loved tracks and no listens.
    /// </summary>
    public static string Empty => Strings.HistoryImport_Empty;

    /// <summary>
    /// The same file was already applied.
    /// </summary>
    public static string AlreadyEverything => Strings.HistoryImport_AlreadyEverything;

    /// <summary>
    /// Shown after a process died during apply, and the way back to the file picker.
    /// </summary>
    public static string Interrupted => Strings.HistoryImport_Interrupted;

    /// <summary>
    /// Removes what an import wrote, after a confirmation.
    /// </summary>
    public static string Delete => Strings.HistoryImport_Delete;

    /// <summary>
    /// The confirmation.
    /// </summary>
    public static string DeleteQuestion => Strings.HistoryImport_DeleteQuestion;

    /// <summary>
    /// Confirms the deletion.
    /// </summary>
    public static string DeleteConfirm => Strings.HistoryImport_DeleteConfirm;

    /// <summary>
    /// A grey row and a missing pair.
    /// </summary>
    public static string NotInCollection => Strings.HistoryImport_NotInCollection;

    /// <summary>
    /// The action on a grey row.
    /// </summary>
    public static string FindOne => Strings.HistoryImport_FindOne;

    /// <summary>
    /// «Желаемое» while a copy is queued. The search itself is not started by the import.
    /// </summary>
    public static string SearchingCopy => Strings.HistoryImport_SearchingCopy;

    public static string SearchResults => Strings.HistoryImport_SearchResults;
    public static string SearchFailed => Strings.HistoryImport_SearchFailed;

    /// <summary>
    /// The column sheet.
    /// </summary>
    public static string ColumnsTitle => Strings.HistoryImport_ColumnsTitle;

    /// <summary>
    /// Applies the chosen columns.
    /// </summary>
    public static string ColumnsApply => Strings.HistoryImport_ColumnsApply;

    /// <summary>
    /// Shown while the import is written.
    /// </summary>
    public static string Applying => Strings.HistoryImport_Applying;

    /// <summary>
    /// Shown while a file is read and nothing is counted yet.
    /// </summary>
    public static string Reading => Strings.HistoryImport_Reading;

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
    /// «Разбираем: 42 000 из ~120 000 записей», or <see cref="Reading"/> before the first record.
    /// </returns>
    public static string Progress(long done, long estimated)
    {
        return done <= 0 && estimated <= 0 ? Reading : Loc.Format(Strings.HistoryImport_Progress, TextFormat.Number(done), TextFormat.Number(Math.Max(done, estimated)));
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
            parts.Add(Nouns.Playlist.Count(newPlaylists));
        }

        if (numbers.AlreadyPlaylists > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_AlreadyThere, TextFormat.Number(numbers.AlreadyPlaylists)));
        }

        parts.Add(Loc.Format(Strings.HistoryImport_Found, Nouns.Track.Count(numbers.Found)));
        if (numbers.Review > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_ToCheck, TextFormat.Number(numbers.Review)));
        }

        if (numbers.Missing > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_Missing, TextFormat.Number(numbers.Missing)));
        }

        var newListens = Math.Max(0, numbers.Listens - numbers.AlreadyListens);
        if (newListens > 0)
        {
            parts.Add(Loc.Count("HistoryImport.Listens", newListens));
        }

        if (numbers.AlreadyListens > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_AlreadyInHistory, TextFormat.Number(numbers.AlreadyListens)));
        }

        if (numbers.Loved > 0)
        {
            parts.Add(Loc.Count("HistoryImport.Loved", numbers.Loved));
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
        return Loc.Count("HistoryImport.UnrecognizedLines", count);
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
        return sourceLabel + " · " + at.ToString("d", TextFormat.Current.Culture);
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
        return Loc.Format(Strings.HistoryImport_FindMissing, TextFormat.Number(count));
    }

    /// <summary>
    /// The export side of a review row.
    /// </summary>
    /// <param name="label">
    /// Artist and title as the export wrote them.
    /// </param>
    /// <returns>
    /// «В выгрузке: ...».
    /// </returns>
    public static string InExport(string label) => Loc.Format(Strings.HistoryImport_InExport, label);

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
    /// «В коллекции: ... · альбом · длительность».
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
            parts.Add(TextFormat.TrackTime(TimeSpan.FromMilliseconds(durationMs.Value)));
        }

        return Loc.Format(Strings.HistoryImport_InCollection, string.Join(" · ", parts));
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
            added.Add(Nouns.Playlist.Count(playlists));
        }

        if (hearts > 0)
        {
            added.Add(Loc.Count("HistoryImport.Loved", hearts));
        }

        if (listens > 0)
        {
            added.Add(Loc.Count("HistoryImport.Listens", listens));
        }

        if (wishes > 0)
        {
            added.Add(Loc.Format(Strings.HistoryImport_InWishlist, TextFormat.Number(wishes)));
        }

        var parts = new List<string>
        {
            added.Count == 0 ? Strings.HistoryImport_NothingAdded : Loc.Format(Strings.HistoryImport_Added, string.Join(" · ", added)),
        };
        if (unmatched > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_Unmatched, TextFormat.Number(unmatched)));
        }

        if (skippedPlaylists > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_AlreadyThere, TextFormat.Number(skippedPlaylists)));
        }

        if (skippedListens > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_AlreadyInHistory, TextFormat.Number(skippedListens)));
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
            parts.Add(Nouns.Playlist.Count(import.PlaylistCount));
        }

        if (import.ListenCount > 0)
        {
            parts.Add(Loc.Count("HistoryImport.Listens", import.ListenCount));
        }

        if (import.LovedCount > 0)
        {
            parts.Add(Loc.Count("HistoryImport.Loved", import.LovedCount));
        }

        if (import.WishlistCount > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_InWishlist, TextFormat.Number(import.WishlistCount)));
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
            return Strings.HistoryImport_DeleteDetailUnknown;
        }

        var parts = new List<string>();
        if (import.PlaylistCount > 0)
        {
            parts.Add(Nouns.Playlist.Count(import.PlaylistCount));
        }

        if (import.ListenCount > 0)
        {
            parts.Add(Loc.Count("HistoryImport.Listens", import.ListenCount));
        }

        if (import.LovedCount > 0)
        {
            parts.Add(Loc.Count("HistoryImport.Loved", import.LovedCount));
        }

        if (import.WishlistCount > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_InWishlist, TextFormat.Number(import.WishlistCount)));
        }

        var list = parts.Count == 0 ? Strings.HistoryImport_ThisImportRecords : string.Join(", ", parts);
        return Loc.Format(Strings.HistoryImport_DeleteDetail, list);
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
