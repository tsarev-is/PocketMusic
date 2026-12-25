using System.Globalization;
using System.Resources;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts of the app shell: tabs, mini player, «Сейчас играет», queue, home.
/// </summary>
public static class ShellTexts
{
    /// <summary>
    /// Tab «Главная».
    /// </summary>
    public static string Home => Strings.Shell_Home;

    /// <summary>
    /// Tab «Поиск».
    /// </summary>
    public static string Search => Strings.Shell_Search;

    /// <summary>
    /// Tab «Библиотека».
    /// </summary>
    public static string Library => Strings.Shell_Library;

    /// <summary>
    /// Role word TalkBack hears after a tab's name.
    /// </summary>
    public static string TabRole => Strings.Shell_TabRole;

    /// <summary>
    /// The settings button of the home header.
    /// </summary>
    public static string Settings => Strings.Shell_Settings;

    /// <summary>
    /// The «Сейчас играет» page and the mini player.
    /// </summary>
    public static string NowPlaying => Strings.Shell_NowPlaying;

    /// <summary>
    /// The button that closes «Сейчас играет».
    /// </summary>
    public static string Collapse => Strings.Shell_Collapse;

    /// <summary>
    /// The cross that closes a page over the others on a computer.
    /// </summary>
    public static string Close => Strings.Import_Close;

    /// <summary>
    /// Opens the full player from the mini player.
    /// </summary>
    public static string Expand => Strings.Shell_Expand;

    /// <summary>
    /// The «⋮» buttons.
    /// </summary>
    public static string More => Strings.Shell_More;

    /// <summary>
    /// Transport: next track.
    /// </summary>
    public static string Next => Strings.Shell_Next;

    /// <summary>
    /// Transport: previous track.
    /// </summary>
    public static string Previous => Strings.Shell_Previous;

    /// <summary>
    /// The round button «Текст».
    /// </summary>
    public static string Lyrics => Strings.Shell_Lyrics;

    /// <summary>
    /// The round button «Очередь» and the title of the queue sheet.
    /// </summary>
    public static string Queue => Strings.Shell_Queue;

    /// <summary>
    /// The round button «Вывод звука».
    /// </summary>
    public static string Output => Strings.Shell_Output;

    /// <summary>
    /// Title of the sheet that renames the track of the player.
    /// </summary>
    public static string RenameTrack => Strings.Shell_RenameTrack;

    /// <summary>
    /// Why the title that was held is not renamed: a network track, a station, an episode or a preview.
    /// </summary>
    public static string RenameOwnOnly => Strings.Shell_RenameOwnOnly;

    /// <summary>
    /// The action and the title of the sheet that give a track or an artist the right name of the artist.
    /// </summary>
    public static string CorrectArtist => Strings.Shell_CorrectArtist;

    /// <summary>
    /// Why the artist that was held is not corrected: a network track.
    /// </summary>
    public static string CorrectOwnOnly => Strings.Shell_CorrectOwnOnly;

    /// <summary>
    /// The field of the artist is empty.
    /// </summary>
    public static string ArtistRequired => Strings.Shell_ArtistRequired;

    /// <summary>
    /// The switch of the sheet: every track of {0}, not only the one that plays.
    /// </summary>
    public static string AllTracksOf => Strings.Shell_AllTracksOf;

    /// <summary>
    /// What happens to every track; {0}: how many.
    /// </summary>
    public static string CorrectAllScope => Strings.Shell_CorrectAllScope;

    /// <summary>
    /// What happens to one track.
    /// </summary>
    public static string CorrectOneScope => Strings.Shell_CorrectOneScope;

    /// <summary>
    /// The typed name cannot be the artist of every track.
    /// </summary>
    public static string CorrectArtistRefused => Strings.Shell_CorrectArtistRefused;

    /// <summary>
    /// The correction cannot be undone any more, and what helps instead.
    /// </summary>
    public static string CorrectUndoLate => Strings.Shell_CorrectUndoLate;

    /// <summary>
    /// The artist {0} is {1} now.
    /// </summary>
    public static string ArtistCorrected => Strings.Shell_ArtistCorrected;

    /// <summary>
    /// The action and the title of the sheet with the names that were joined to an artist.
    /// </summary>
    public static string SeparateArtists => Strings.Shell_SeparateArtists;

    /// <summary>
    /// The name {0} is an artist of its own again.
    /// </summary>
    public static string ArtistSeparated => Strings.Shell_ArtistSeparated;

    /// <summary>
    /// The album of a track is being looked up.
    /// </summary>
    public static string LookingForAlbum => Strings.Shell_LookingForAlbum;

    /// <summary>
    /// No source knows the album of a track.
    /// </summary>
    public static string AlbumNotFound => Strings.Shell_AlbumNotFound;

    /// <summary>
    /// The sources that could know the album of a track do not answer.
    /// </summary>
    public static string AlbumUnavailable => Strings.Shell_AlbumUnavailable;

    /// <summary>
    /// The button of an album with one track or with gaps: every track the album has.
    /// </summary>
    public static string WholeAlbum => Strings.Shell_WholeAlbum;

    /// <summary>
    /// Title of the sheet «О треке».
    /// </summary>
    public static string AboutTrack => Strings.Shell_AboutTrack;

    /// <summary>
    /// Menu: go to the album.
    /// </summary>
    public static string ToAlbum => Strings.Shell_ToAlbum;

    /// <summary>
    /// Menu: go to the artist.
    /// </summary>
    public static string ToArtist => Strings.Shell_ToArtist;

    /// <summary>
    /// Menu: add to a playlist.
    /// </summary>
    public static string ToPlaylist => Strings.Shell_ToPlaylist;

    /// <summary>
    /// Menu: seek back 10 seconds.
    /// </summary>
    public static string SeekBack => Strings.Shell_SeekBack;

    /// <summary>
    /// Menu: seek forward 10 seconds.
    /// </summary>
    public static string SeekForward => Strings.Shell_SeekForward;

    /// <summary>
    /// Timer choices.
    /// </summary>
    public static string Timer15 => Strings.Shell_Timer15;
    public static string Timer30 => Strings.Shell_Timer30;
    public static string Timer45 => Strings.Shell_Timer45;
    public static string Timer60 => Strings.Shell_Timer60;
    public static string TimerEndOfTrack => Strings.Shell_TimerEndOfTrack;
    public static string TimerOff => Strings.Shell_TimerOff;
    public static string TimerTitle => Strings.Shell_TimerTitle;
    public static string TimerIsOff => Strings.Shell_TimerIsOff;

    /// <summary>
    /// Sections of the sheet «О треке».
    /// </summary>
    public static string FileSection => Strings.Shell_FileSection;
    public static string FormatSection => Strings.Shell_FormatSection;
    public static string LoudnessSection => Strings.Shell_LoudnessSection;

    /// <summary>
    /// The MusicBrainz row of the sheet «О треке»: the states and the actions that fit them.
    /// </summary>
    public const string MusicBrainzSection = "MusicBrainz";
    public static string MusicBrainzStatusLabel => Strings.Shell_MusicBrainzStatusLabel;
    public static string MusicBrainzRecordingLabel => Strings.Shell_MusicBrainzRecordingLabel;
    public static string MusicBrainzReleaseLabel => Strings.Shell_MusicBrainzReleaseLabel;
    public static string MusicBrainzCoverLabel => Strings.Shell_MusicBrainzCoverLabel;
    public static string MusicBrainzPending => Strings.Shell_MusicBrainzPending;
    public static string MusicBrainzFound => Strings.Shell_MusicBrainzFound;
    public static string MusicBrainzNotFound => Strings.Shell_MusicBrainzNotFound;
    public static string MusicBrainzUnavailable => Strings.Shell_MusicBrainzUnavailable;
    public static string MusicBrainzNeedsReview => Strings.Shell_MusicBrainzNeedsReview;
    public static string MusicBrainzDisabled => Strings.Shell_MusicBrainzDisabled;
    public static string MusicBrainzKept => Strings.Shell_MusicBrainzKept;
    public static string MusicBrainzSearchAgain => Strings.Shell_MusicBrainzSearchAgain;
    public static string MusicBrainzKeep => Strings.Shell_MusicBrainzKeep;
    public static string MusicBrainzEnable => Strings.Shell_MusicBrainzEnable;
    public static string MusicBrainzChoose => Strings.Shell_MusicBrainzChoose;
    public static string MusicBrainzCoverOff => Strings.Shell_MusicBrainzCoverOff;

    /// <summary>
    /// Loudness without ReplayGain tags.
    /// </summary>
    public static string LoudnessNoData => Strings.Shell_LoudnessNoData;

    /// <summary>
    /// The loudness processor did not start.
    /// </summary>
    public static string LoudnessUnavailable => Strings.Shell_LoudnessUnavailable;

    /// <summary>
    /// Queue sections.
    /// </summary>
    public static string History => Strings.Shell_History;
    public static string Upcoming => Strings.Shell_Upcoming;

    /// <summary>
    /// Queue actions.
    /// </summary>
    public static string Remove => Strings.Shell_Remove;
    public static string MoveUp => Strings.Shell_MoveUp;
    public static string MoveDown => Strings.Shell_MoveDown;
    public static string Clear => Strings.Shell_Clear;
    public static string SaveAsPlaylist => Strings.Shell_SaveAsPlaylist;

    /// <summary>
    /// Empty «Далее».
    /// </summary>
    public static string NothingNext => Strings.Shell_NothingNext;

    /// <summary>
    /// Hint under the empty «Далее».
    /// </summary>
    public static string NothingNextHint => HostFeatures.Current.IsPhone ? Strings.Shell_NothingNextHint : Strings.Shell_NothingNextHintComputer;

    /// <summary>
    /// Handle of a queue row.
    /// </summary>
    public static string DragHandle => Strings.Shell_DragHandle;

    /// <summary>
    /// The playlist name sheet.
    /// </summary>
    public static string NewPlaylistTitle => Strings.Shell_NewPlaylistTitle;
    public static string PlaylistName => Strings.Shell_PlaylistName;
    public static string Save => Strings.Shell_Save;
    public static string EnterName => Strings.Shell_EnterName;

    /// <summary>
    /// The action of the «Сохранено в ...» snackbar.
    /// </summary>
    public static string Open => Strings.Shell_Open;

    /// <summary>
    /// The chip that resumes following the lyrics.
    /// </summary>
    public static string ReturnToLine => Strings.Shell_ReturnToLine;

    /// <summary>
    /// Share the selected lyrics lines.
    /// </summary>
    public static string Share => Strings.Shell_Share;

    /// <summary>
    /// The sections of the sheet «О треке», in their order, and the captions inside «Звук».
    /// </summary>
    public static string SoundSection => Strings.Shell_SoundSection;
    public static string ProvenanceSection => Strings.Shell_ProvenanceSection;
    public static string CreditsSection => Strings.Shell_CreditsSection;
    public static string PlaylistsSection => Strings.Shell_PlaylistsSection;

    /// <summary>
    /// «Происхождение и проверка»: the labels of the lines and the texts of a file without a known source or a check.
    /// </summary>
    public static string SourceLabel => Strings.Shell_SourceLabel;
    public static string SourceLinkLabel => Strings.Shell_SourceLinkLabel;
    public static string SourceIdLabel => Strings.Shell_SourceIdLabel;
    public static string ReceivedLabel => Strings.Shell_ReceivedLabel;
    public static string OriginalFormatLabel => Strings.Shell_OriginalFormatLabel;
    public static string VerificationLabel => Strings.Shell_VerificationLabel;
    public static string NotVerified => Strings.Shell_NotVerified;
    public static string AcoustIdVerified => Strings.Shell_AcoustIdVerified;
    public static string AcoustIdMismatch => Strings.Shell_AcoustIdMismatch;
    public static string FullBand => Strings.Shell_FullBand;

    /// <summary>
    /// «Кредиты»: the four groups, the states without credits and their actions.
    /// </summary>
    public static string CreditsWriters => Strings.Shell_CreditsWriters;
    public static string CreditsPerformers => Strings.Shell_CreditsPerformers;
    public static string CreditsProducers => Strings.Shell_CreditsProducers;
    public static string CreditsEngineers => Strings.Shell_CreditsEngineers;
    public static string CreditsNotLoaded => Strings.Shell_CreditsNotLoaded;
    public static string LoadCredits => Strings.Shell_LoadCredits;
    public static string CreditsNotMatched => Strings.Shell_CreditsNotMatched;
    public static string CreditsEmpty => Strings.Shell_CreditsEmpty;
    public static string CreditsUnavailable => Strings.Shell_CreditsUnavailable;
    public static string CreditsRetry => Strings.Shell_CreditsRetry;
    public static string CreditsDisabled => Strings.Shell_CreditsDisabled;
    public static string CreditsEnable => Strings.Shell_CreditsEnable;
    public static string CreditsLoading => Strings.Shell_CreditsLoading;

    /// <summary>
    /// «В плейлистах» of a track that is in none, and the actions under the sections of the sheet.
    /// </summary>
    public static string NotInPlaylists => Strings.Shell_NotInPlaylists;
    public static string FindBetterCopy => Strings.Shell_FindBetterCopy;
    public static string EditTags => Strings.Shell_EditTags;
    public static string CompleteAlbum => Strings.Shell_CompleteAlbum;
    public static string ActionNotAvailable => Strings.Shell_ActionNotAvailable;

    /// <summary>
    /// The source of a file the scanner found in the collection folder: «Источник неизвестен · найден в папке коллекции 12 марта 2026».
    /// </summary>
    /// <param name="found">
    /// The date the file was found.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string UnknownSource(string found) => Loc.Format(Strings.Shell_UnknownSource, found);

    /// <summary>
    /// The mark of a file whose spectrum ends early: «Срез на 16 кГц. Возможно, из 128 кбит/с».
    /// </summary>
    /// <param name="bandLimitHz">
    /// The highest frequency of the file.
    /// </param>
    /// <returns>
    /// The mark, or <see langword="null"/> for a file with the full band.
    /// </returns>
    public static string? BandLimit(int bandLimitHz)
    {
        var bitrate = bandLimitHz switch
        {
            <= 11_500 => 64,
            <= 16_500 => 128,
            <= 19_200 => 192,
            _ => 0,
        };
        return bitrate == 0 ? null : Loc.Format(Strings.Shell_BandLimit, Math.Round(bandLimitHz / 1000.0), bitrate);
    }

    /// <summary>
    /// What a credited person did, in the words of the interface: «музыка», «слова», «сведение», an instrument or the kind of vocals.
    /// </summary>
    /// <param name="role">
    /// The relationship type of MusicBrainz.
    /// </param>
    /// <param name="attributes">
    /// The instruments or the kind of vocals, as MusicBrainz names them.
    /// </param>
    /// <returns>
    /// The detail after the name, or <see langword="null"/> when the group says it all.
    /// </returns>
    public static string? CreditDetail(string role, IReadOnlyList<string> attributes)
    {
        var parts = attributes.Select(Instrument).ToList();
        return role switch
        {
            "composer" => Strings.Shell_CreditComposer,
            "lyricist" => Strings.Shell_CreditLyricist,
            "writer" => Strings.Shell_CreditWriter,
            "vocal" => parts.Count > 0 ? string.Join(", ", parts) : Strings.Shell_CreditVocals,
            "instrument" => parts.Count > 0 ? string.Join(", ", parts) : null,
            "mix" => Strings.Shell_CreditMix,
            "mastering" => Strings.Shell_CreditMastering,
            "recording" => Strings.Shell_CreditRecording,
            _ => null,
        };
    }

    // The instruments and voices MusicBrainz names most often; any other keeps the name MusicBrainz gave it.
    private static string Instrument(string name) => name.ToLowerInvariant() switch
    {
        "vocals" or "lead vocals" => Strings.Shell_CreditVocals,
        "background vocals" or "backing vocals" => Strings.Shell_InstrumentBackingVocals,
        "guitar" => Strings.Shell_InstrumentGuitar,
        "electric guitar" => Strings.Shell_InstrumentElectricGuitar,
        "acoustic guitar" => Strings.Shell_InstrumentAcousticGuitar,
        "bass" or "bass guitar" or "electric bass guitar" => Strings.Shell_InstrumentBass,
        "drums" or "drums (drum set)" or "drum set" => Strings.Shell_InstrumentDrums,
        "percussion" => Strings.Shell_InstrumentPercussion,
        "piano" => Strings.Shell_InstrumentPiano,
        "keyboard" or "keyboards" => Strings.Shell_InstrumentKeyboards,
        "synthesizer" => Strings.Shell_InstrumentSynthesizer,
        "violin" => Strings.Shell_InstrumentViolin,
        "cello" => Strings.Shell_InstrumentCello,
        "saxophone" => Strings.Shell_InstrumentSaxophone,
        "trumpet" => Strings.Shell_InstrumentTrumpet,
        "flute" => Strings.Shell_InstrumentFlute,
        "accordion" => Strings.Shell_InstrumentAccordion,
        "harmonica" => Strings.Shell_InstrumentHarmonica,
        _ => name,
    };

    /// <summary>
    /// The lyrics screen without lyrics: the states and their actions.
    /// </summary>
    public static string LyricsNone => Strings.Shell_LyricsNone;
    public static string FindLyrics => Strings.Shell_FindLyrics;
    public static string LyricsInstrumental => Strings.Shell_LyricsInstrumental;
    public static string LyricsNotFound => Strings.Shell_LyricsNotFound;
    public static string LyricsOfflineTitle => Strings.Shell_LyricsOfflineTitle;
    public static string LyricsOfflineText => Strings.Shell_LyricsOfflineText;
    public static string LyricsUnavailableTitle => Strings.Shell_LyricsUnavailableTitle;
    public static string LyricsUnavailableText => Strings.Shell_LyricsUnavailableText;
    public static string LyricsDisabled => Strings.Shell_LyricsDisabled;
    public static string LyricsEnable => Strings.Shell_LyricsEnable;
    public static string LyricsRetry => Strings.Shell_LyricsRetry;
    public static string LyricsSearching => Strings.Shell_LyricsSearching;

    /// <summary>
    /// The lyrics screen: the menu item that starts the selection, the hint at the sixth line, the TalkBack action of a timed line.
    /// </summary>
    public static string SelectLines => Strings.Shell_SelectLines;
    public static string SelectionLimit => Strings.Shell_SelectionLimit;
    public static string SeekToLine => Strings.Shell_SeekToLine;
    public static string PlayFromLine => Strings.Shell_PlayFromLine;
    public static string CancelSelection => Strings.Shell_CancelSelection;
    public static string LyricsMenu => Strings.Shell_LyricsMenu;
    public static string SelectLinesPrompt => Strings.Shell_SelectLinesPrompt;

    /// <summary>
    /// The selection bar of the lyrics screen: «Выбрано 3».
    /// </summary>
    /// <param name="count">
    /// How many lines are selected.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string SelectedLines(int count) => Loc.Format(Strings.Shell_SelectedLines, count);

    /// <summary>
    /// What TalkBack reads for the heading of the lyrics screen: «Текст: Группа крови».
    /// </summary>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string LyricsOf(string title) => string.IsNullOrWhiteSpace(title) ? Lyrics : Lyrics + ": " + title;

    /// <summary>
    /// The text «Поделиться» sends: the selected lines, then the artist and the title.
    /// </summary>
    /// <param name="lines">
    /// The selected lines.
    /// </param>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string SharedLyrics(IEnumerable<string> lines, string artist, string title)
    {
        var text = string.Join('\n', lines);
        var credit = string.Join(" · ", new[] { artist, title }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return credit.Length == 0 ? text : text + "\n\n" + credit;
    }

    /// <summary>
    /// Home sections.
    /// </summary>
    public static string Continue => Strings.Shell_Continue;
    public static string RecentlyAdded => Strings.Shell_RecentlyAdded;
    public static string Favorites => Strings.Shell_Favorites;

    /// <summary>
    /// Empty home: title.
    /// </summary>
    public static string HomeEmptyTitle => Strings.Shell_HomeEmptyTitle;

    /// <summary>
    /// Empty home: where the music goes.
    /// </summary>
    public static string HomeEmptyText => HostFeatures.Current.IsPhone ? Strings.Shell_HomeEmptyText : Strings.Shell_HomeEmptyTextComputer;

    /// <summary>
    /// Shown for 1 s in the mini player after tracks were added to the queue.
    /// </summary>
    /// <param name="count">
    /// Number of tracks added.
    /// </param>
    /// <returns>
    /// «+1 в очереди», «+12 в очереди».
    /// </returns>
    public static string QueueIncrement(int count) => Loc.Format(Strings.Shell_QueueIncrement, count);

    /// <summary>
    /// Name TalkBack reads for a tab.
    /// </summary>
    /// <param name="title">
    /// Tab title.
    /// </param>
    /// <param name="position">
    /// Position, from 1.
    /// </param>
    /// <param name="count">
    /// Number of tabs.
    /// </param>
    /// <returns>
    /// «Поиск, вкладка, 2 из 3».
    /// </returns>
    public static string TabName(string title, int position, int count) =>
        Loc.Format(Strings.Shell_TabName, title, TabRole, position, count);

    /// <summary>
    /// Name TalkBack reads for the mini player.
    /// </summary>
    /// <param name="title">
    /// Track title.
    /// </param>
    /// <param name="artist">
    /// Artist, if known.
    /// </param>
    /// <param name="playing">
    /// Whether the track plays.
    /// </param>
    /// <returns>
    /// «Сейчас играет: "Karma Police", Radiohead».
    /// </returns>
    public static string MiniPlayerName(string title, string? artist, bool playing) =>
        Loc.Format(Strings.Shell_MiniPlayerName, title) + (string.IsNullOrWhiteSpace(artist) ? string.Empty : ", " + artist)
        + (playing ? string.Empty : ", " + Strings.Shell_Paused);

    /// <summary>
    /// The line «Играет из ...» of the «Сейчас играет» header.
    /// </summary>
    /// <param name="source">
    /// The source of the queue.
    /// </param>
    /// <param name="mixes">
    /// The numbers the mixes are called by now; without them a mix is called by its slot.
    /// </param>
    /// <returns>
    /// «Играет из альбома "..."», «Играет из плейлиста "..."», «Играет из очереди».
    /// </returns>
    public static string PlayingFrom(QueueSource? source, MixNumbers? mixes = null)
    {
        if (EditionTexts.Source(source, mixes) is { } generated)
            return Loc.Format(Strings.Shell_PlayingFromGenerated, generated);
        var title = Title(source);
        return (source?.Type, title) switch
        {
            (PlaybackSurfaces.Album, { } t) => Loc.Format(Strings.Shell_PlayingFromAlbum, t),
            (PlaybackSurfaces.Playlist, { } t) => Loc.Format(Strings.Shell_PlayingFromPlaylist, t),
            (PlaybackSurfaces.Artist, { } t) => Loc.Format(Strings.Shell_PlayingFromArtist, t),
            (PlaybackSurfaces.Folder, { } t) => Loc.Format(Strings.Shell_PlayingFromFolder, t),
            (PlaybackSurfaces.Favorites, _) => Strings.Shell_PlayingFromFavorites,
            (_, { } t) => Loc.Format(Strings.Shell_PlayingFromTitle, t),
            _ => Strings.Shell_PlayingFromQueue,
        };
    }

    /// <summary>
    /// The interface languages: the names a queue was saved with can be in any of them.
    /// </summary>
    private static readonly CultureInfo[] Languages = [CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("ru")];

    /// <summary>
    /// The names the app gives a queue of tracks itself, kept with the queue in the language of that moment.
    /// </summary>
    private static readonly (ResourceManager Resources, string Key)[] AppNames =
    [
        (Strings.ResourceManager, "LibSectionTracks"),
        (Strings.ResourceManager, "Stats.TopTracks"),
        (Strings.ResourceManager, "Health.Title"),
        (new ResourceManager("PocketMusic.Core.Resources.CoreStrings", typeof(ContinueService).Assembly), "Queue.Title"),
    ];

    /// <summary>
    /// The title of a queue source in the current language. A queue keeps the title it got when it started, so a name the app
    /// gave it («Tracks», «Queue», «search “...”») would stay in the old language after the language is switched.
    /// </summary>
    /// <param name="source">
    /// The source of the queue.
    /// </param>
    /// <returns>
    /// The title, or <see langword="null"/> when the source has none.
    /// </returns>
    internal static string? Title(QueueSource? source)
    {
        var title = string.IsNullOrWhiteSpace(source?.Title) ? null : source!.Title;
        if (title is null)
            return null;
        foreach (var (resources, key) in source!.Type == PlaybackSurfaces.Tracks ? AppNames : [])
        {
            if (Languages.Any(language => resources.GetString(key, language) == title))
                return resources.GetString(key, CultureInfo.CurrentUICulture) ?? title;
        }

        if (source.Type == PlaybackSurfaces.Search && source.Id is { } query && !query.Contains(':')
            && Languages.Any(language => Strings.ResourceManager.GetString("Search.PlayingFrom", language) is { } format
                && string.Format(language, format, query.Trim()) == title))
            return PocketMusic.Search.SearchTexts.PlayingFrom(query);
        return title;
    }

    /// <summary>
    /// The subheading of the source part of «Далее».
    /// </summary>
    /// <param name="source">
    /// The source of the queue.
    /// </param>
    /// <param name="mixes">
    /// The numbers the mixes are called by now; without them a mix is called by its slot.
    /// </param>
    /// <returns>
    /// «Из альбома "..."», «Из плейлиста "..."».
    /// </returns>
    public static string FromSource(QueueSource? source, MixNumbers? mixes = null)
    {
        if (EditionTexts.Source(source, mixes) is { } generated)
            return Loc.Format(Strings.Shell_FromGenerated, generated);
        var title = Title(source);
        return (source?.Type, title) switch
        {
            (PlaybackSurfaces.Album, { } t) => Loc.Format(Strings.Shell_FromAlbum, t),
            (PlaybackSurfaces.Playlist, { } t) => Loc.Format(Strings.Shell_FromPlaylist, t),
            (PlaybackSurfaces.Artist, { } t) => Loc.Format(Strings.Shell_FromArtist, t),
            (PlaybackSurfaces.Folder, { } t) => Loc.Format(Strings.Shell_FromFolder, t),
            (PlaybackSurfaces.Favorites, _) => Strings.Shell_FromFavorites,
            (_, { } t) => Loc.Format(Strings.Shell_FromTitle, t),
            _ => Strings.Shell_FromSource,
        };
    }

    /// <summary>
    /// The total line of the queue.
    /// </summary>
    /// <param name="count">
    /// Tracks in the current track and «Далее».
    /// </param>
    /// <param name="duration">
    /// Their total duration.
    /// </param>
    /// <returns>
    /// «18 треков · 1 ч 12 мин».
    /// </returns>
    public static string QueueTotal(int count, TimeSpan duration) => Nouns.Track.Count(count) + " · " + TextFormat.TotalTime(duration);

    /// <summary>
    /// The position TalkBack announces after «Выше» or «Ниже».
    /// </summary>
    /// <param name="position">
    /// New position in «Далее», from 1.
    /// </param>
    /// <param name="count">
    /// Tracks in «Далее».
    /// </param>
    /// <returns>
    /// «Позиция 2 из 7».
    /// </returns>
    public static string QueuePosition(int position, int count) => Loc.Format(Strings.Shell_QueuePosition, position, count);

    /// <summary>
    /// The snackbar after «Сохранить как плейлист».
    /// </summary>
    /// <param name="name">
    /// Playlist name.
    /// </param>
    /// <returns>
    /// «Сохранено в "Дорога"».
    /// </returns>
    public static string SavedTo(string name) => Loc.Format(Strings.Shell_SavedTo, name);

    /// <summary>
    /// Card «Любимое · N треков».
    /// </summary>
    /// <param name="count">
    /// Favorite tracks.
    /// </param>
    /// <returns>
    /// «Любимое · 124 трека».
    /// </returns>
    public static string FavoritesCard(int count) => Favorites + " · " + Nouns.Track.Count(count);

    /// <summary>
    /// Name TalkBack reads for the output button.
    /// </summary>
    /// <param name="output">
    /// Current route.
    /// </param>
    /// <returns>
    /// «Вывод звука: Bluetooth».
    /// </returns>
    public static string OutputName(OutputDevice output) => Output + ": " + output.Kind switch
    {
        OutputKind.Car => Strings.Shell_OutputCar,
        OutputKind.Bluetooth => "Bluetooth",
        OutputKind.Wired => Strings.Shell_OutputWired,
        OutputKind.Speaker => Strings.Shell_OutputSpeaker,
        _ => string.IsNullOrWhiteSpace(output.Name) ? Strings.Shell_OutputOther : output.Name,
    };

    /// <summary>
    /// The line «Громкость» of «О треке».
    /// </summary>
    /// <param name="info">
    /// What the player applies.
    /// </param>
    /// <returns>
    /// «По альбому, применено -7,2 дБ», «Нет данных, усиление не применяется», «Выравнивание громкости недоступно»,
    /// «Оценка до замера, применено -5,0 дБ».
    /// </returns>
    public static string Loudness(LoudnessInfo info) => info.Basis switch
    {
        LoudnessBasis.NoData => LoudnessNoData,
        LoudnessBasis.Unavailable => LoudnessUnavailable,
        LoudnessBasis.Off => Strings.Shell_LoudnessOff,
        LoudnessBasis.Album => Loc.Format(Strings.Shell_LoudnessAlbum, PlaybackTexts.AppliedGain(info)),
        LoudnessBasis.Estimated => Loc.Format(Strings.Shell_LoudnessEstimated, PlaybackTexts.AppliedGain(info)),
        _ => Loc.Format(Strings.Shell_LoudnessTrack, PlaybackTexts.AppliedGain(info)),
    };

    /// <summary>
    /// Where a file came from.
    /// </summary>
    /// <param name="provenance">
    /// Provenance source.
    /// </param>
    /// <returns>
    /// A phrase for «О треке».
    /// </returns>
    public static string Provenance(string? provenance) => provenance switch
    {
        "share" => Strings.Shell_ProvenanceShare,
        "picker" => Strings.Shell_ProvenancePicker,
        "folder_move" => Strings.Shell_ProvenanceFolderMove,
        "folder_copy" => Strings.Shell_ProvenanceFolderCopy,
        "inbox" => Strings.Shell_ProvenanceInbox,
        "download" => Strings.Shell_ProvenanceDownload,
        _ => Strings.Shell_ProvenanceCollection,
    };

    /// <summary>
    /// A decibel value with the typographic minus.
    /// </summary>
    /// <param name="db">
    /// Gain in dB.
    /// </param>
    /// <returns>
    /// «-7,2 дБ».
    /// </returns>
    public static string Decibels(double db) => Loc.Format(Strings.Shell_Decibels,
        Math.Round(db, 1, MidpointRounding.AwayFromZero).ToString("+0.0;-0.0;0.0", TextFormat.Current.Culture).Replace('-', '−'));

    /// <summary>
    /// Channel count in words.
    /// </summary>
    /// <param name="channels">
    /// Number of channels.
    /// </param>
    /// <returns>
    /// «стерео», «моно» or «6 каналов».
    /// </returns>
    public static string Channels(int channels) => channels switch
    {
        1 => Strings.Shell_ChannelsMono,
        2 => Strings.Shell_ChannelsStereo,
        _ => Loc.Count("Shell.Channels", channels),
    };
}
