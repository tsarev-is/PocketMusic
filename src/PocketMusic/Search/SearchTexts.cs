using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Search;

/// <summary>
/// Interface texts of the search screen («трек», «исполнитель», «плейлист», «скрыть»).
/// </summary>
public static class SearchTexts
{
    /// <summary>
    /// Placeholder of the query field.
    /// </summary>
    public static string Placeholder => Strings.Search_Placeholder;

    /// <summary>
    /// Accessible name of the field.
    /// </summary>
    public static string FieldName => Strings.Search_FieldName;

    /// <summary>
    /// Name of the button that clears the field.
    /// </summary>
    public static string Clear => Strings.Search_Clear;

    /// <summary>
    /// Name of the microphone button.
    /// </summary>
    public static string Voice => Strings.Search_Voice;

    /// <summary>
    /// Text of the field while the phone listens.
    /// </summary>
    public static string Listening => Strings.Search_Listening;

    /// <summary>
    /// Chip «Всё».
    /// </summary>
    public static string ChipAll => Strings.Search_ChipAll;

    /// <summary>
    /// Chip «Исполнители».
    /// </summary>
    public static string ChipArtists => Strings.Search_ChipArtists;

    /// <summary>
    /// Chip «Альбомы».
    /// </summary>
    public static string ChipAlbums => Strings.Search_ChipAlbums;

    /// <summary>
    /// Chip «Треки».
    /// </summary>
    public static string ChipTracks => Strings.Search_ChipTracks;

    /// <summary>
    /// Chip «Плейлисты».
    /// </summary>
    public static string ChipPlaylists => Strings.Search_ChipPlaylists;

    /// <summary>
    /// Chip «Тексты».
    /// </summary>
    public static string ChipLyrics => Strings.Search_ChipLyrics;

    /// <summary>
    /// Section «В текстах»: its title, the button of a result, and what it says while the index of the lyrics is built.
    /// </summary>
    public static string InLyrics => Strings.Search_InLyrics;
    public static string PlayFromLine => Strings.Search_PlayFromLine;
    public static string LyricsIndexing => Strings.Search_LyricsIndexing;

    /// <summary>
    /// The chip «Тексты» without results.
    /// </summary>
    public static string NoLyricsFound => Strings.Search_NoLyricsFound;

    /// <summary>
    /// The button of the empty chip «Тексты»: «Найти "группа крови" в сети».
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string FindInNetwork(string query) => Loc.Format(Strings.Search_FindInNetwork, query);

    /// <summary>
    /// What TalkBack reads for a result of «В текстах»: «Трек "Группа крови", Кино, в тексте: "Группа крови на рукаве"».
    /// </summary>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <param name="artist">
    /// The artists.
    /// </param>
    /// <param name="line">
    /// The found line.
    /// </param>
    /// <param name="reason">
    /// Why the track cannot be played, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakLyricsHit(string title, string artist, string line, string? reason = null) =>
        Loc.Format(Strings.Search_SpeakLyricsHit, title, artist, line) + (reason is null ? string.Empty : ", " + reason);

    /// <summary>
    /// What TalkBack reads for «Играть с этой строки» of a result.
    /// </summary>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakPlayFromLine(string title) => PlayFromLine + ": " + title;

    /// <summary>
    /// Heading of the best result.
    /// </summary>
    public static string BestResult => Strings.Search_BestResult;

    /// <summary>
    /// Section of folders.
    /// </summary>
    public static string Folders => Strings.Search_Folders;

    /// <summary>
    /// Button of a section that has more results.
    /// </summary>
    public static string ShowAll => Strings.Search_ShowAll;

    /// <summary>
    /// Button that plays the best result.
    /// </summary>
    public static string Play => Strings.Search_Play;

    /// <summary>
    /// Section of recent queries.
    /// </summary>
    public static string RecentQueries => Strings.Search_RecentQueries;

    /// <summary>
    /// Section of recently opened objects.
    /// </summary>
    public static string RecentObjects => Strings.Search_RecentObjects;

    /// <summary>
    /// Section of genre tiles.
    /// </summary>
    public static string Genres => Strings.Search_Genres;

    /// <summary>
    /// Button that clears the history.
    /// </summary>
    public static string ClearHistory => Strings.Search_ClearHistory;

    /// <summary>
    /// Title of the confirmation sheet.
    /// </summary>
    public static string ClearHistoryTitle => Strings.Search_ClearHistoryTitle;

    /// <summary>
    /// Text of the confirmation sheet.
    /// </summary>
    public static string ClearHistoryText => Strings.Search_ClearHistoryText;

    /// <summary>
    /// Confirming button of the sheet.
    /// </summary>
    public static string ClearConfirm => Strings.Search_ClearConfirm;

    /// <summary>
    /// Cancelling button of the sheet.
    /// </summary>
    public static string Cancel => Strings.Search_Cancel;

    /// <summary>
    /// Title while the index is being built and nothing was found.
    /// </summary>
    public static string IndexingTitle => Strings.Search_IndexingTitle;

    /// <summary>
    /// Explanation while the index is being built and nothing was found.
    /// </summary>
    public static string IndexingText => Strings.Search_IndexingText;

    /// <summary>
    /// Line above results that may be incomplete.
    /// </summary>
    public static string IndexingPartial => Strings.Search_IndexingPartial;

    /// <summary>
    /// Hint of the «Ничего не найдено» state.
    /// </summary>
    public static string NothingFoundHint => Strings.Search_NothingFoundHint;

    /// <summary>
    /// Button of the «Ничего не найдено» state.
    /// </summary>
    public static string ClearQuery => Strings.Search_ClearQuery;

    /// <summary>
    /// Title of the state of an empty collection.
    /// </summary>
    public static string CollectionEmptyTitle => Strings.Search_CollectionEmptyTitle;

    /// <summary>
    /// Explanation of the state of an empty collection.
    /// </summary>
    public static string CollectionEmptyText => Strings.Search_CollectionEmptyText;

    /// <summary>
    /// Button of the state of an empty collection.
    /// </summary>
    public static string AddFiles => Strings.Search_AddFiles;

    /// <summary>
    /// Title of the error state.
    /// </summary>
    public static string ErrorTitle => Strings.Search_ErrorTitle;

    /// <summary>
    /// Explanation of the error state.
    /// </summary>
    public static string ErrorText => Strings.Search_ErrorText;

    /// <summary>
    /// Button of the error state.
    /// </summary>
    public static string Retry => Strings.Search_Retry;

    /// <summary>
    /// Message when the microphone is not allowed.
    /// </summary>
    public static string NoMicrophone => Strings.Search_NoMicrophone;

    /// <summary>
    /// Message when the phone cannot recognise speech on the device.
    /// </summary>
    public static string VoiceUnavailable => Strings.Search_VoiceUnavailable;

    /// <summary>
    /// Message when nothing was recognised.
    /// </summary>
    public static string NothingHeard => Strings.Search_NothingHeard;

    /// <summary>
    /// Title of a search state, for example «Ничего не найдено по "qwzx"».
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The title.
    /// </returns>
    public static string NothingFound(string query) => Loc.Format(Strings.Search_NothingFound, query);

    /// <summary>
    /// Name of the source of a queue started from the results, for «Играет из ...».
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string PlayingFrom(string query) => Loc.Format(Strings.Search_PlayingFrom, query.Trim());

    /// <summary>
    /// Name of the button that removes a recent query.
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string RemoveQuery(string query) => Loc.Format(Strings.Search_RemoveQuery, query);

    /// <summary>
    /// Name of a «Показать все» button.
    /// </summary>
    /// <param name="section">
    /// The section.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string ShowAllName(string section) => $"{ShowAll}: {section}";

    /// <summary>
    /// Second line of an artist.
    /// </summary>
    /// <param name="albums">
    /// Number of albums.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string ArtistLine(int albums, int tracks) => $"{Nouns.Album.Count(albums)} · {Nouns.Track.Count(tracks)}";

    /// <summary>
    /// Second line of an album.
    /// </summary>
    /// <param name="artist">
    /// The album artist.
    /// </param>
    /// <param name="date">
    /// The release date as tagged.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string AlbumLine(string artist, string? date)
    {
        var year = date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), out var parsed) ? parsed.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return string.Join(" · ", new[] { artist, year }.Where(s => !string.IsNullOrEmpty(s)));
    }

    /// <summary>
    /// Phrase TalkBack reads for an artist.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakArtist(string name) => Loc.Format(Strings.Search_SpeakArtist, name);

    /// <summary>
    /// Phrase TalkBack reads for an album.
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="artist">
    /// The album artist.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakAlbum(string title, string artist) =>
        string.IsNullOrEmpty(artist) ? Loc.Format(Strings.Search_SpeakAlbum, title) : Loc.Format(Strings.Search_SpeakAlbumWithArtist, title, artist);

    /// <summary>
    /// Phrase TalkBack reads for a track.
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="artist">
    /// The artists.
    /// </param>
    /// <param name="duration">
    /// The duration.
    /// </param>
    /// <param name="reason">
    /// Why the track cannot be played, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakTrack(string title, string artist, TimeSpan duration, string? reason) =>
        TrackSpeech.Format(title, artist, duration, TrackState.Idle, reason);

    /// <summary>
    /// Phrase TalkBack reads for a playlist.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakPlaylist(string name, int tracks) => Loc.Format(Strings.Search_SpeakPlaylist, name, Nouns.Track.Count(tracks));

    /// <summary>
    /// Phrase TalkBack reads for a folder.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakFolder(string name, int tracks) => Loc.Format(Strings.Search_SpeakFolder, name, Nouns.Track.Count(tracks));

    /// <summary>
    /// Phrase TalkBack reads for a genre tile.
    /// </summary>
    /// <param name="name">
    /// The genre.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakGenre(string name, int tracks) => Loc.Format(Strings.Search_SpeakGenre, name, Nouns.Track.Count(tracks));
}
