using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

internal static class AccountTransferTexts
{
    internal static string Transfer => Strings.Transfer_Transfer;
    internal static string History => Strings.Transfer_History;
    internal static string Vk => Strings.Transfer_Vk;
    internal static string VkHelp => Strings.Transfer_VkHelp;
    internal static string VkNoHistory => Strings.Transfer_VkNoHistory;
    internal static string VkGaps => Strings.Transfer_VkGaps;
    internal static string Structure => Strings.Transfer_Structure;
    internal static string Spotify => Strings.Transfer_Spotify;
    internal const string Takeout = "YouTube Music · Google Takeout";
    internal static string SpotifyHelp => Strings.Transfer_SpotifyHelp;
    internal static string TakeoutHelp => Strings.Transfer_TakeoutHelp;
    internal static string TakeoutGaps => Strings.Transfer_TakeoutGaps;
    internal static string HistoryNotice => Strings.Transfer_HistoryNotice;
    internal static string Empty => Strings.Transfer_Empty;
    internal static string HistoryOnly => Strings.Transfer_HistoryOnly;
    internal static string Unrecognized => Strings.Transfer_Unrecognized;
    internal static string Damaged => Strings.Transfer_Damaged;
    internal static string Interrupted => Strings.Transfer_Interrupted;
    internal static string NothingNew => Strings.Transfer_NothingNew;
    internal static string SelectItems => Strings.Transfer_SelectItems;
    internal static string PreviouslySkipped => Strings.Transfer_PreviouslySkipped;
    internal static string PreviouslyRemoved => Strings.Transfer_PreviouslyRemoved;
    internal static string Heart => Strings.Transfer_Heart;
    internal static string Wishlist => Strings.Transfer_Wishlist;
    internal static string SavedFilter => Strings.Transfer_SavedFilter;
    internal static string RemoveImport => Strings.Transfer_RemoveImport;
    internal static string FollowDisclosure => Strings.Transfer_FollowDisclosure;
    internal static string ImportedArtists => Strings.Transfer_ImportedArtists;

    internal static string Problem(LibraryExport export, bool vk = false) => export.Problem switch
    {
        ExportProblem.VkNoMusic => Strings.Transfer_VkNoMusic,
        ExportProblem.VkUnknownFormat => Strings.Transfer_VkUnknownFormat,
        ExportProblem.Unrecognized when vk => Strings.Transfer_VkUnrecognized,
        ExportProblem.Unsafe when export.Kind == ExportArchiveKind.VkArchive => Strings.Transfer_VkUnsafe,
        ExportProblem.None when export.Kind == ExportArchiveKind.VkArchive => Strings.Transfer_VkEmpty,
        ExportProblem.Corrupt => Damaged,
        ExportProblem.Unsafe => Strings.Transfer_Unsafe,
        ExportProblem.Unrecognized => Unrecognized,
        _ when export.Empty && export.HasHistory => HistoryOnly,
        _ => Empty,
    };

    internal static string Summary(TransferPreviewNumbers numbers, ExportArchiveKind kind)
    {
        var takeout = kind == ExportArchiveKind.Takeout;
        var parts = new List<string>
        {
            numbers.Playlists == 0 ? Strings.Transfer_NoPlaylists : Nouns.Playlist.Count(numbers.Playlists),
        };
        if (numbers.Playlists > 0)
        {
            parts.Add(Loc.Format(Strings.HistoryImport_Found, Nouns.Track.Count(numbers.Found)));
            parts.Add(Loc.Format(Strings.HistoryImport_ToCheck, TextFormat.Number(numbers.Review)));
            parts.Add(Loc.Format(Strings.HistoryImport_Missing, TextFormat.Number(numbers.Missing)));
        }
        if (takeout)
            parts.Add(numbers.Saved == 0 ? Strings.Transfer_NoSavedSongs :
                Loc.Count("Transfer.SavedSongs", numbers.Saved));
        else
            parts.Add(numbers.Saved == 0 ? Strings.Transfer_NoSavedTracks : Loc.Format(Strings.Transfer_SavedCount, TextFormat.Number(numbers.Saved)));
        if (kind == ExportArchiveKind.VkArchive)
            return string.Join(" · ", parts);
        parts.Add(numbers.Albums == 0 ? Strings.Transfer_NoAlbums :
            Loc.Format(Strings.Transfer_AlbumsOwned, Nouns.Album.Count(numbers.Albums), TextFormat.Number(numbers.OwnedAlbums),
                TextFormat.Number(numbers.Albums - numbers.OwnedAlbums)));
        if (takeout)
            parts.Add(numbers.Artists == 0 ? Strings.Transfer_NoSubscriptions :
                Loc.Count("Transfer.Subscriptions", numbers.Artists));
        else
            parts.Add(numbers.Artists == 0 ? Strings.Transfer_NoArtists : Nouns.Artist.Count(numbers.Artists));
        return string.Join(" · ", parts);
    }

    internal static string Skipped(int pages, int rows)
    {
        var parts = new List<string>();
        if (pages > 0) parts.Add(Loc.Count("Transfer.Pages", pages));
        if (rows > 0) parts.Add(Loc.Count("Transfer.Rows", rows));
        return Loc.Format(Strings.Transfer_Skipped, string.Join(", ", parts));
    }

    internal static string ResultCounts(TransferCounts counts, bool includeSkipped = true)
    {
        var parts = new List<string>();
        if (counts.Playlists > 0) parts.Add(Nouns.Playlist.Count(counts.Playlists));
        if (counts.Tracks > 0) parts.Add(Nouns.Track.Count(counts.Tracks));
        if (counts.Albums > 0) parts.Add(Nouns.Album.Count(counts.Albums));
        if (counts.Artists > 0) parts.Add(Nouns.Artist.Count(counts.Artists));
        if (counts.Hearts > 0) parts.Add(Loc.Format(Strings.Transfer_ToLiked, TextFormat.Number(counts.Hearts)));
        if (counts.Wishes > 0) parts.Add(Loc.Format(Strings.Transfer_ToWishlist, TextFormat.Number(counts.Wishes)));
        if (includeSkipped && counts.SkippedPages + counts.SkippedRows > 0)
            parts.Add(Skipped(counts.SkippedPages, counts.SkippedRows));
        return parts.Count == 0 ? Strings.Transfer_ChoiceSaved : string.Join(" · ", parts);
    }

    internal static string SavedIn(string source) => Loc.Format(Strings.Transfer_SavedIn, AccountTransferService.SourceName(source));
}
