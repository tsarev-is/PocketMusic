using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Search;

/// <summary>
/// Interface texts of the mode «Найти и скачать».
/// </summary>
public static class OnlineSearchTexts
{
    internal static string? WishlistNotice(WishlistOutcome outcome) => outcome switch
    {
        WishlistOutcome.NoSpace => Strings.Search_OnlineNoSpace,
        WishlistOutcome.NoSource => WishlistNoSource,
        WishlistOutcome.Unavailable => Unreachable,
        WishlistOutcome.NeedsChoice => WishlistNeedsChoice,
        _ => null,
    };

    /// <summary>
    /// The first segment of the mode switch.
    /// </summary>
    public static string ModeCollection => Strings.Search_OnlineModeCollection;

    /// <summary>
    /// The second segment of the mode switch.
    /// </summary>
    public static string ModeFindAndDownload => Strings.Search_OnlineModeFindAndDownload;

    /// <summary>
    /// Accessible name of the mode switch.
    /// </summary>
    public static string ModeName => Strings.Search_OnlineModeName;

    /// <summary>
    /// Placeholder of the field in the mode «Найти и скачать».
    /// </summary>
    public static string Placeholder => Strings.Search_OnlinePlaceholder;

    /// <summary>
    /// Accessible name of the field in the mode «Найти и скачать».
    /// </summary>
    public static string FieldName => Strings.Search_OnlineFieldName;

    /// <summary>
    /// The hint of an empty field or a text that is not sent yet.
    /// </summary>
    public static string Hint => Strings.Search_OnlineHint;

    /// <summary>
    /// The button that sends the text.
    /// </summary>
    public static string Find => Strings.Search_OnlineFind;

    /// <summary>
    /// The line under results while a source is still answering.
    /// </summary>
    public static string SearchingMore => Strings.Search_OnlineSearchingMore;

    /// <summary>
    /// The state of a search that is running without results yet.
    /// </summary>
    public static string Searching => Strings.Search_OnlineSearching;
    internal static string SearchingSources => Strings.Search_OnlineSearchingSources;

    /// <summary>
    /// The title of a search without results.
    /// </summary>
    public static string NothingFoundTitle => Strings.Search_OnlineNothingFoundTitle;

    /// <summary>
    /// The text of a search without results.
    /// </summary>
    public static string NothingFoundText => Strings.Search_OnlineNothingFoundText;

    /// <summary>
    /// The title of the state without network.
    /// </summary>
    public static string NoNetworkTitle => Strings.Search_OnlineNoNetworkTitle;

    /// <summary>
    /// The text of the state without network.
    /// </summary>
    public static string NoNetworkText => Strings.Search_OnlineNoNetworkText;

    /// <summary>
    /// The source status when it is blocked or does not answer.
    /// </summary>
    public static string Unreachable => Strings.Search_OnlineUnreachable;

    /// <summary>
    /// The source status when the owner switched it off.
    /// </summary>
    public static string Disabled => Strings.Search_OnlineDisabled;

    /// <summary>
    /// The source status when the answer could not be read.
    /// </summary>
    public static string Broken => Strings.Search_OnlineBroken;

    /// <summary>
    /// The button that repeats the search.
    /// </summary>
    public static string Retry => Strings.Search_OnlineRetry;

    /// <summary>
    /// The button of an empty collection search.
    /// </summary>
    public static string FindInNetworkButton => Strings.Search_OnlineFindInNetworkButton;
    internal static string FindElsewhere => Strings.Search_OnlineFindElsewhere;

    internal static string? CopyOriginLabel(RawResult copy) => copy.CopyOrigin switch
    {
        SearchCopyReason.Opened => Strings.Search_OnlineOpenedFromHere,
        SearchCopyReason.DownloadFailed => CopyDownloadFailed,
        _ => null,
    };

    /// <summary>
    /// The action «Скачать».
    /// </summary>
    public static string Download => Strings.Search_OnlineDownload;

    /// <summary>
    /// The action «Послушать фрагмент».
    /// </summary>
    public static string Preview => Strings.Search_OnlinePreview;

    /// <summary>
    /// The action «В список желаний».
    /// </summary>
    public static string AddToWishlist => Strings.Search_OnlineAddToWishlist;

    /// <summary>
    /// The action that opens the artist.
    /// </summary>
    public static string ToArtist => Strings.Search_OnlineToArtist;

    /// <summary>
    /// The action that downloads the whole album.
    /// </summary>
    public static string DownloadAlbum => Strings.Search_OnlineDownloadAlbum;

    /// <summary>
    /// The title of the sheet of other copies.
    /// </summary>
    public static string OtherCopiesTitle => Strings.Search_OnlineOtherCopiesTitle;

    /// <summary>
    /// The mark of the copy the owner could not download.
    /// </summary>
    public static string CopyDownloadFailed => Strings.Search_OnlineCopyDownloadFailed;

    /// <summary>
    /// The mark of a card that has a better copy than the shown one.
    /// </summary>
    public static string BetterCopy => Strings.Search_OnlineBetterCopy;

    /// <summary>
    /// The mark of a copy whose length was not checked.
    /// </summary>
    public static string DurationUnchecked => Strings.Search_OnlineDurationUnchecked;

    /// <summary>
    /// The text of an item that is already in the collection.
    /// </summary>
    public static string Owned => Strings.Search_OnlineOwned;

    /// <summary>
    /// The name of the source on a card.
    /// </summary>
    public const string SourceName = "YouTube Music";

    internal static string BandcampPurchase => Strings.Search_OnlineBandcampPurchase;
    internal static string OpenBandcamp => Strings.Search_OnlineOpenBandcamp;
    internal static string OpenInSource => Strings.Search_OnlineOpenInSource;
    internal static string OpenIn(string name) => Loc.Format(Strings.Search_OnlineOpenIn, name);
    internal static string BandcampFree => Strings.Search_OnlineBandcampFree;
    internal static string BandcampLimited => Strings.Search_OnlineBandcampLimited;
    internal static string BandcampPageMissing => Strings.Search_OnlineBandcampPageMissing;
    internal static string BandcampPageMoved => Strings.Search_OnlineBandcampPageMoved;
    internal static string BackToSearch => Strings.Search_OnlineBackToSearch;
    internal static string SourcesDidNotRespond => Strings.Search_OnlineSourcesDidNotRespond;
    internal static string SourcesFailed => Strings.Search_OnlineSourcesFailed;
    internal static string BandcampUnreachable => Strings.Search_OnlineBandcampUnreachable;
    internal static string BandcampBlocked => Strings.Search_OnlineBandcampBlocked;
    internal static string BandcampBroken => Strings.Search_OnlineBandcampBroken;
    internal static string SourceLabel(string source) => source == "YouTubeMusic" ? SourceName : source;

    /// <summary>
    /// The caption of a copy that is a song of the source or of an official channel.
    /// </summary>
    public static string Official => Strings.Search_OnlineOfficial;

    /// <summary>
    /// The caption of a copy that is a reupload or a video.
    /// </summary>
    public static string Reupload => Strings.Search_OnlineReupload;

    /// <summary>
    /// The compact label of a reupload or a video after the title.
    /// </summary>
    public static string ReuploadLabel => Strings.Search_OnlineReuploadLabel;

    /// <summary>
    /// The status of a source that does not answer, in the line of the sources.
    /// </summary>
    public static string StatusUnreachable => Strings.Search_OnlineStatusUnreachable;

    /// <summary>
    /// The status of a source that the owner switched off, in the line of the sources.
    /// </summary>
    public static string StatusDisabled => Strings.Search_OnlineStatusDisabled;

    /// <summary>
    /// The status of a source whose answer could not be read, in the line of the sources.
    /// </summary>
    public static string StatusBroken => Strings.Search_OnlineStatusBroken;

    /// <summary>
    /// The status of a source that is still answering, in the line of the sources.
    /// </summary>
    public static string StatusSearching => Strings.Search_OnlineStatusSearching;

    /// <summary>
    /// The status of a source that the network blocks, in the line of the sources.
    /// </summary>
    public static string StatusBlocked => Strings.Search_OnlineStatusBlocked;

    /// <summary>
    /// The status of a source that did not answer in its time, in the line of the sources.
    /// </summary>
    public static string StatusNoAnswer => Strings.Search_OnlineStatusNoAnswer;

    /// <summary>
    /// The action that searches the network for the artist by the name when the copy has no page of the artist.
    /// </summary>
    public static string FindArtist => Strings.Search_OnlineFindArtist;

    /// <summary>
    /// The mark of an artist that is in the collection.
    /// </summary>
    public static string OwnedArtist => Strings.Search_OnlineOwnedArtist;

    /// <summary>
    /// The mark of an album track that is missing.
    /// </summary>
    public static string Missing => Strings.Search_OnlineMissing;

    /// <summary>
    /// The heading of the discography on the page of an artist.
    /// </summary>
    public static string Discography => Strings.Search_OnlineDiscography;

    /// <summary>
    /// The text under a card while the preview is being prepared.
    /// </summary>
    public static string PreparingPreview => Strings.Search_OnlinePreparingPreview;

    /// <summary>
    /// The snackbar when a preview cannot be played.
    /// </summary>
    public static string PreviewUnavailable => Strings.Search_OnlinePreviewUnavailable;

    /// <summary>
    /// The badge of the mini-player and the player in preview.
    /// </summary>
    public static string PreviewBadge => Strings.Search_OnlinePreviewBadge;

    /// <summary>
    /// The button that closes a preview.
    /// </summary>
    public static string ClosePreview => Strings.Search_OnlineClosePreview;

    /// <summary>
    /// The snackbar after «В список желаний».
    /// </summary>
    public static string AddedToWishlist => Strings.Search_OnlineAddedToWishlist;

    /// <summary>
    /// The snackbar when the item is already in the wishlist.
    /// </summary>
    public static string AlreadyInWishlist => Strings.Search_OnlineAlreadyInWishlist;

    /// <summary>
    /// The action of a snackbar that opens a list.
    /// </summary>
    public static string Open => Strings.Search_OnlineOpen;

    /// <summary>
    /// The snackbar after «Скачать».
    /// </summary>
    public static string DownloadStarted => Strings.Search_OnlineDownloadStarted;

    /// <summary>
    /// The album has no track that a copy fits.
    /// </summary>
    public static string AlbumNothingFits => Strings.Search_OnlineAlbumNothingFits;

    /// <summary>
    /// The album started, and some of its tracks were left out.
    /// </summary>
    /// <param name="skipped">
    /// The number of tracks that no copy fits.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string AlbumStartedWithSkipped(int skipped) => Loc.Format(Strings.Search_OnlineAlbumStartedWithSkipped, skipped);

    /// <summary>
    /// The snackbar when the track is already in the collection.
    /// </summary>
    public static string AlreadyOwned => Strings.Search_OnlineAlreadyOwned;

    /// <summary>
    /// The snackbar when the app cannot download from the source of the copy yet.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string NoDownloader(string source) => Loc.Format(Strings.Search_OnlineNoDownloader, source);

    /// <summary>
    /// The snackbar when the source is off.
    /// </summary>
    public static string SourceOff => Strings.Search_OnlineSourceOff;

    /// <summary>
    /// The wishlist segment: the action that finds a copy and downloads it.
    /// </summary>
    public static string WishlistDownload => Strings.Search_OnlineWishlistDownload;

    /// <summary>
    /// The wishlist segment: the action that removes an item.
    /// </summary>
    public static string WishlistRemove => Strings.Search_OnlineWishlistRemove;

    /// <summary>
    /// The snackbar when no copy was found for a wishlist item.
    /// </summary>
    public static string WishlistNoSource => Strings.Search_OnlineWishlistNoSource;

    /// <summary>
    /// The snackbar when the choice of a copy is needed.
    /// </summary>
    public static string WishlistNeedsChoice => Strings.Search_OnlineWishlistNeedsChoice;

    /// <summary>
    /// The accessible name of the menu button of a row.
    /// </summary>
    public static string Actions => Strings.Search_OnlineActions;

    /// <summary>
    /// The label of a section of artists.
    /// </summary>
    public static string Artists => Strings.Search_OnlineArtists;

    /// <summary>
    /// The label of a section of albums.
    /// </summary>
    public static string Albums => Strings.Search_OnlineAlbums;

    /// <summary>
    /// The label of a section of tracks.
    /// </summary>
    public static string Tracks => Strings.Search_OnlineTracks;

    /// <summary>
    /// The text for a search with the button «Найти "..." в сети».
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string FindInNetwork(string query) => Loc.Format(Strings.Search_OnlineFindInNetwork, query);

    /// <summary>
    /// «Найти „…“» of the mode «Найти и скачать» for a text that is typed but not searched for.
    /// </summary>
    /// <param name="query">
    /// The text.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string FindQuery(string query) => Loc.Format(Strings.Search_FindQuery, query);

    /// <summary>
    /// Gets the caption of the number of other copies of a card.
    /// </summary>
    /// <param name="count">
    /// The number of alternatives.
    /// </param>
    /// <returns>
    /// «Другие копии (N)».
    /// </returns>
    public static string CopiesCaption(int count) => $"{OtherCopiesTitle} ({count})";

    /// <summary>
    /// Gets the caption of the officiality of a copy.
    /// </summary>
    /// <param name="officiality">
    /// The officiality of the source.
    /// </param>
    /// <returns>
    /// The caption.
    /// </returns>
    public static string OfficialityCaption(double officiality) => officiality >= 0.8 ? Official : officiality >= 0.7 ? ArtistAccount : Reupload;

    /// <summary>
    /// Gets the line of the sheet of a SoundCloud album or playlist: the source, the kind, the account and how many tracks it has.
    /// </summary>
    /// <param name="set">
    /// The album or playlist.
    /// </param>
    /// <returns>
    /// «SoundCloud · Плейлист · Patros15 · 12 треков».
    /// </returns>
    public static string SetLine(RawResult set) => string.Join(" · ", new[]
    {
        "SoundCloud", ReleaseKind(set.ReleaseType), set.Artists.FirstOrDefault() ?? "",
        set.TrackCount is > 0 and var count ? Core.Text.Nouns.Track.Count(count) : "",
    }.Where(p => p.Length > 0));

    /// <summary>
    /// Gets the spoken officiality of a copy of a source: SoundCloud has no videos, so its copy of another account is a reupload.
    /// </summary>
    /// <param name="officiality">
    /// The officiality.
    /// </param>
    /// <param name="source">
    /// The source of the copy.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string OfficialityCaption(double officiality, string source) =>
        source == "SoundCloud" && officiality < 0.7 ? ReuploadLabel : OfficialityCaption(officiality);

    /// <summary>
    /// Gets the compact label of the officiality of a copy, shown after the title.
    /// </summary>
    /// <param name="officiality">
    /// The officiality of the source.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string OfficialityLabel(double officiality) => officiality >= 0.8 ? Official : officiality >= 0.7 ? ArtistAccount : ReuploadLabel;

    /// <summary>
    /// The label of a copy uploaded by the account of the artist (SoundCloud).
    /// </summary>
    public static string ArtistAccount => Strings.Search_OnlineArtistAccount;

    /// <summary>
    /// The reason of a copy that only a subscription of SoundCloud plays.
    /// </summary>
    public static string SubscriptionOnly => Strings.Search_OnlineSubscriptionOnly;

    /// <summary>
    /// The reason of a copy that the region does not get.
    /// </summary>
    public static string RegionRestricted => Strings.Search_OnlineRegionRestricted;

    /// <summary>
    /// The hint of a SoundCloud track whose uploader allowed the download of the original.
    /// </summary>
    public static string OriginalOnSite => Strings.Search_OnlineOriginalOnSite;

    /// <summary>
    /// The action that opens the page of a SoundCloud copy in the browser.
    /// </summary>
    public static string OpenInSoundCloud => Strings.Search_OnlineOpenInSoundCloud;

    /// <summary>
    /// The action that opens the account of a SoundCloud copy.
    /// </summary>
    public static string ToAccount => Strings.Search_OnlineToAccount;

    /// <summary>
    /// The action that downloads a SoundCloud playlist.
    /// </summary>
    public static string DownloadPlaylist => Strings.Search_OnlineDownloadPlaylist;

    /// <summary>
    /// Gets the reason why a copy cannot be had, or <see langword="null"/>.
    /// </summary>
    /// <param name="restriction">
    /// The restriction of the copy.
    /// </param>
    /// <returns>
    /// «Только по подписке SoundCloud», «Недоступен в вашем регионе» or <see langword="null"/>.
    /// </returns>
    public static string? RestrictionText(SourceRestriction restriction) => restriction switch
    {
        SourceRestriction.SubscriptionOnly => SubscriptionOnly,
        SourceRestriction.Region => RegionRestricted,
        _ => null,
    };

    /// <summary>
    /// Gets the name of a source for the rows: «YouTube Music», «SoundCloud».
    /// </summary>
    /// <param name="source">
    /// The ID of the source in references.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string SourceNameOf(string source) => SourceLabel(source);

    /// <summary>
    /// Gets the kind of a release in Russian.
    /// </summary>
    /// <param name="releaseType">
    /// The kind as the source gives it: «Album», «Single», «EP».
    /// </param>
    /// <returns>
    /// «Альбом», «Сингл», «EP»; an unknown kind as it is.
    /// </returns>
    public static string ReleaseKind(string? releaseType) => releaseType?.Trim().ToUpperInvariant() switch
    {
        "ALBUM" => Strings.Search_OnlineKindAlbum,
        "SINGLE" => Strings.Search_OnlineKindSingle,
        "EP" => "EP",
        "PLAYLIST" => Strings.Search_OnlineKindPlaylist,
        "COMPILATION" => Strings.Search_OnlineKindCompilation,
        null or "" => "",
        _ => releaseType!,
    };

    /// <summary>
    /// Gets the status of a source for the line of the sources: «YouTube Music · 24».
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string StatusLine(SourceState state)
    {
        // A query the Soulseek server does not search by says so as a whole line; Soulseek collects for minutes, so while it searches its
        // line says that more may come.
        if (state.Failure == SourceFailure.ExcludedPhrase)
            return SoulseekExcluded;

        return $"{state.Name} · " + state.Status switch
        {
            SourceStatus.Searching when state.Id == SourceIds.Soulseek => SearchingMore,
            SourceStatus.Searching => StatusSearching,
            SourceStatus.Done when state.Found == 0 => StatusNothing,
            SourceStatus.Failed => state.Failure switch
            {
                SourceFailure.Disabled => StatusDisabled,
                SourceFailure.ConnectionLost => StatusConnectionLost,
                SourceFailure.Unreachable when state.Name == SourceIds.Bandcamp => StatusNoAnswer,
                SourceFailure.Broken when state.Name == SourceIds.Bandcamp => StatusUnreachable,
                SourceFailure.Broken => StatusBroken,
                SourceFailure.Blocked => StatusBlocked,
                SourceFailure.NoAnswer => StatusNoAnswer,
                _ => StatusUnreachable,
            },
            _ => state.Found.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// The line of Soulseek when its server does not search by a phrase of the query.
    /// </summary>
    public static string SoulseekExcluded => Strings.Search_OnlineSoulseekExcluded;

    /// <summary>
    /// The state of a source whose connection broke during the search.
    /// </summary>
    public static string StatusConnectionLost => Strings.Search_OnlineStatusConnectionLost;

    /// <summary>
    /// Gets the title of the screen when a search found nothing because a source failed: the source by its name.
    /// </summary>
    /// <param name="state">
    /// The failed source.
    /// </param>
    /// <returns>
    /// «SoundCloud недоступен из текущей сети», «YouTube Music выключен в настройках»...
    /// </returns>
    public static string FailureTitle(SourceState state) => state.Failure switch
    {
        SourceFailure.ExcludedPhrase => SoulseekExcluded,
        SourceFailure.ConnectionLost => Loc.Format(Strings.Search_OnlineTitleConnectionLost, state.Name),
        SourceFailure.Disabled => Loc.Format(Strings.Search_OnlineSourceDisabled, state.Name),
        SourceFailure.Broken => Loc.Format(Strings.Search_OnlineSourceBroken, state.Name),
        SourceFailure.SiteChanged => Loc.Format(Strings.Search_OnlineSourceSiteChanged, state.Name),
        SourceFailure.NoAnswer => Loc.Format(Strings.Search_OnlineSourceNoAnswer, state.Name),
        _ => Loc.Format(Strings.Search_OnlineSourceUnreachable, state.Name),
    };

    /// <summary>
    /// Gets the caption of the known quality of a copy.
    /// </summary>
    /// <param name="format">
    /// The format, when the source told it.
    /// </param>
    /// <returns>
    /// «Opus 160», or an empty string when the quality is not known.
    /// </returns>
    public static string QualityCaption(AudioFormat? format) => format is null ? ""
        : Core.Acquisition.YtDlpProtocol.QualityLabel(format.Codec, format.BitrateKbps) ?? "";

    /// <summary>
    /// Gets the line of a source under the results.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// The text, or an empty string when the source needs no line: a source that is still answering is told in the line of the sources
    /// on top of the results.
    /// </returns>
    public static string SourceLine(SourceState state) => state.Status switch
    {
        SourceStatus.Failed => state.Failure switch
        {
            { } failure when state.Name == SourceIds.Bandcamp => BandcampFailure(failure),
            SourceFailure.ExcludedPhrase => SoulseekExcluded,
            SourceFailure.ConnectionLost => Strings.Search_OnlineConnectionLost,
            SourceFailure.Disabled => Loc.Format(Strings.Search_OnlineSourceDisabled, state.Name),
            SourceFailure.Broken => Loc.Format(Strings.Search_OnlineSourceBroken, state.Name),
            SourceFailure.SiteChanged => Loc.Format(Strings.Search_OnlineSiteChangedTryLater, state.Name),
            SourceFailure.Blocked => Loc.Format(Strings.Search_OnlineBlockedTryLater, state.Name),
            // A source that did not answer in its time is told in the line of the sources only, not over the results.
            SourceFailure.NoAnswer => "",
            _ => Loc.Format(Strings.Search_OnlineSourceUnreachable, state.Name),
        },
        _ => "",
    };

    internal static string BandcampFailure(SourceFailure failure) => failure switch
    {
        SourceFailure.Blocked => BandcampBlocked,
        SourceFailure.Broken => BandcampBroken,
        SourceFailure.Disabled => Disabled,
        _ => BandcampUnreachable,
    };

    /// <summary>
    /// Gets the badge text of a version.
    /// </summary>
    /// <param name="version">
    /// The version flags of a copy.
    /// </param>
    /// <returns>
    /// Up to three short labels.
    /// </returns>
    public static IReadOnlyList<string> Badges(Core.Search.Matching.RecordingVersion version) => VersionLabels.Of(version).Take(3).ToList();

    /// <summary>
    /// Gets the phrase for TalkBack of the version.
    /// </summary>
    /// <param name="label">
    /// The badge.
    /// </param>
    /// <returns>
    /// The spoken form.
    /// </returns>
    public static string Spoken(string label) => label switch
    {
        "LIVE" => Strings.Search_OnlineSpokenLive,
        "REMIX" => Strings.Search_OnlineSpokenRemix,
        "COVER" => Strings.Search_OnlineSpokenCover,
        "ACOUSTIC" => Strings.Search_OnlineSpokenAcoustic,
        "REMASTER" => Strings.Search_OnlineSpokenRemaster,
        "INSTRUMENTAL" => Strings.Search_OnlineSpokenInstrumental,
        "KARAOKE" => Strings.Search_OnlineSpokenKaraoke,
        "SPED UP" => Strings.Search_OnlineSpokenSpedUp,
        "EXTENDED" => Strings.Search_OnlineSpokenExtended,
        "RADIO EDIT" => Strings.Search_OnlineSpokenRadioEdit,
        "TRIBUTE" => Strings.Search_OnlineSpokenTribute,
        "LULLABY" => Strings.Search_OnlineSpokenLullaby,
        "PIANO" => Strings.Search_OnlineSpokenPiano,
        "ACAPELLA" => Strings.Search_OnlineSpokenAcapella,
        "DEMO" => Strings.Search_OnlineSpokenDemo,
        _ => label.ToLowerInvariant(),
    };

    /// <summary>
    /// Gets the name of a track card for TalkBack.
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakTrack(TrackCard card) => SpeakTrack(card, card.Owned.State != OwnedState.No);

    internal static string SpeakTrack(TrackCard card, bool owned)
    {
        var parts = new List<string> { card.Primary.Title, card.Primary.Artists.FirstOrDefault() ?? "", SourceNameOf(card.Primary.Raw.Source),
            OfficialityCaption(card.Primary.Raw.Officiality, card.Primary.Raw.Source), RestrictionText(card.Primary.Raw.Restriction) ?? "" };
        if (QualityCaption(card.Primary.Raw.Format) is { Length: > 0 } quality)
            parts.Add(quality);
        if (card.Primary.MatchesMusicLink)
            parts.Add(MusicLinkTexts.Match);
        if (CopyOriginLabel(card.Primary.Raw) is { } origin)
            parts.Add(origin);
        parts.AddRange(Badges(card.Version).Select(Spoken));
        if (card.Primary.Raw.StreamAvailable == false)
            parts.Add(BandcampPurchase);
        if (owned)
            parts.Add(CollectionMark.AccessibleName);
        if (!card.DurationChecked)
            parts.Add(DurationUnchecked);
        if (card.Primary.DurationDiffers)
            parts.Add(DurationDiffers);
        if (card.HasBetterCopy)
            parts.Add(BetterCopyLabel(card.BetterReason));
        if (card.Alternatives.Count > 0)
            parts.Add(CopiesCaption(card.Alternatives.Count));
        return string.Join(", ", parts.Where(p => p.Length > 0));
    }

    /// <summary>
    /// Gets the line of the album mark.
    /// </summary>
    /// <param name="mark">
    /// The mark.
    /// </param>
    /// <returns>
    /// «есть», «7 из 10» or an empty string.
    /// </returns>
    public static string OwnedLine(OwnedMark mark) => mark.State switch
    {
        OwnedState.Partial => Loc.Format(Strings.Search_OnlineOwnedPartial, mark.Have, mark.Total),
        OwnedState.No => "",
        _ => Owned,
    };

    /// <summary>
    /// Gets the line of the copy list.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The title and the source.
    /// </returns>
    public static string CopyLine(NormalizedCopy copy)
    {
        if (copy.Raw.Soulseek is { } soulseek)
            return $"{copy.Title} · {SoulseekResultDetails.Info(soulseek)}";
        var duration = copy.Raw.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss") : DurationUnchecked;
        return $"{copy.Title} · {string.Join(", ", copy.Artists)} · {duration} · {OfficialityCaption(copy.Raw.Officiality)}";
    }

    /// <summary>
    /// Gets the facts of a copy in «Другие копии»: the source, the format, the size, the duration and, for a peer, its slot or queue.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// «Soulseek · MP3 320 · 8,1 МБ · 3:45 · свободный слот».
    /// </returns>
    public static string CopyFacts(NormalizedCopy copy)
    {
        var duration = copy.Raw.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss") : DurationUnchecked;
        var peer = copy.Raw.Peer is { } state ? state.FreeSlot ? FreeSlot : Queue(state.QueueLength) : "";
        return string.Join(" · ", new[]
        {
            SourceLabel(copy.Raw.Source), QualityCaption(copy.Raw.Format), copy.Raw.SizeBytes is { } size ? Core.Text.TextFormat.Size(size) : "", duration, peer,
            copy.DurationDiffers ? DurationDiffers : "",
        }.Where(p => p.Length > 0));
    }

    /// <summary>
    /// Gets the place of a download in the queue of a peer: «очередь 40».
    /// </summary>
    /// <param name="length">
    /// The number of downloads that wait at the peer.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Queue(int length) => Loc.Format(Strings.Search_OnlineQueue, length.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Gets the speed of a peer: «скорость 450 КБ/с».
    /// </summary>
    /// <param name="kbps">
    /// The speed in KB/s.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Speed(double kbps) => Loc.Format(Strings.Search_OnlineSpeed, Math.Round(kbps).ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Gets the label «Есть копия лучше» with its reason.
    /// </summary>
    /// <param name="reason">
    /// Why the copy is better.
    /// </param>
    /// <returns>
    /// «Есть копия лучше: официальнее», «Есть копия лучше: качество выше».
    /// </returns>
    public static string BetterCopyLabel(Core.Search.Matching.BetterCopyReason reason) => reason switch
    {
        Core.Search.Matching.BetterCopyReason.Officiality => BetterCopy + ": " + MoreOfficial,
        Core.Search.Matching.BetterCopyReason.Quality => BetterCopy + ": " + HigherQuality,
        _ => BetterCopy,
    };

    /// <summary>
    /// Gets the badge of the mini player in a preview.
    /// </summary>
    /// <param name="otherSource">
    /// The source of the fragment when it is of another copy than the one the card shows, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// «ПРЕВЬЮ» or «ПРЕВЬЮ · YouTube Music».
    /// </returns>
    public static string PreviewLabel(string? otherSource) => otherSource is null ? PreviewBadge : PreviewBadge + " · " + SourceLabel(otherSource);

    /// <summary>
    /// Gets the phrase TalkBack says once when every source answered.
    /// </summary>
    /// <param name="count">
    /// The number of cards.
    /// </param>
    /// <returns>
    /// «Поиск завершён: найдено 12».
    /// </returns>
    public static string SearchDone(int count) => Loc.Format(Strings.Search_OnlineSearchDone, count.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Gets the line of one source of an album: «Soulseek · FLAC · 12/12».
    /// </summary>
    /// <param name="source">
    /// The result of the source.
    /// </param>
    /// <param name="total">
    /// The number of tracks of the edition, when known.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string AlbumSourceLine(RawResult source, int? total) => string.Join(" · ", new[]
    {
        SourceLabel(source.Source), QualityCaption(source.Format),
        source.TrackCount is { } have && total is > 0 ? have.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + total.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "",
        CopyOriginLabel(source) ?? "",
    }.Where(p => p.Length > 0));

    /// <summary>
    /// Gets what a source that failed says when the owner presses it: what happened and what to do.
    /// </summary>
    /// <param name="state">
    /// The state of the source.
    /// </param>
    /// <returns>
    /// «Bandcamp не ответил. Попробуйте позже или выберите другой источник».
    /// </returns>
    public static string SourceReason(SourceState state) => state.Failure switch
    {
        SourceFailure.ExcludedPhrase => Strings.Search_OnlineExcludedReason,
        SourceFailure.ConnectionLost => Loc.Format(Strings.Search_OnlineConnectionLostTryLater, state.Name),
        SourceFailure.Disabled => Loc.Format(Strings.Search_OnlineSourceDisabled, state.Name),
        SourceFailure.Broken => Loc.Format(Strings.Search_OnlineBrokenTryLater, state.Name),
        SourceFailure.SiteChanged => Loc.Format(Strings.Search_OnlineSiteChangedTryLater, state.Name),
        SourceFailure.Blocked => Loc.Format(Strings.Search_OnlineBlockedTryLater, state.Name),
        _ => Loc.Format(Strings.Search_OnlineNoAnswerTryLater, state.Name),
    };

    /// <summary>
    /// «ничего не найдено».
    /// </summary>
    public static string StatusNothing => Strings.Search_OnlineStatusNothing;

    /// <summary>
    /// «официальнее».
    /// </summary>
    public static string MoreOfficial => Strings.Search_OnlineMoreOfficial;

    /// <summary>
    /// «качество выше».
    /// </summary>
    public static string HigherQuality => Strings.Search_OnlineHigherQuality;

    /// <summary>
    /// «свободный слот».
    /// </summary>
    public static string FreeSlot => Strings.Search_OnlineFreeSlot;

    /// <summary>
    /// «длительность отличается».
    /// </summary>
    public static string DurationDiffers => Strings.Search_OnlineDurationDiffers;

    /// <summary>
    /// The chip of the source.
    /// </summary>
    public static string FilterSource => Strings.Search_OnlineFilterSource;

    /// <summary>
    /// The chip of the format.
    /// </summary>
    public static string FilterFormat => Strings.Search_OnlineFilterFormat;

    /// <summary>
    /// The chip of full albums.
    /// </summary>
    public static string FilterFullAlbum => Strings.Search_OnlineFilterFullAlbum;

    /// <summary>
    /// The chip that clears the filters.
    /// </summary>
    public static string FilterReset => Strings.Search_OnlineFilterReset;

    /// <summary>
    /// The option that clears the filter of the source.
    /// </summary>
    public static string AnySource => Strings.Search_OnlineAnySource;

    /// <summary>
    /// The option that clears the filter of the format.
    /// </summary>
    public static string AnyFormat => Strings.Search_OnlineAnyFormat;

    /// <summary>
    /// The state when the filters hide every card.
    /// </summary>
    public static string FilteredOut => Strings.Search_OnlineFilteredOut;

    /// <summary>
    /// The hint of the state when the filters hide every card.
    /// </summary>
    public static string FilteredOutText => Strings.Search_OnlineFilteredOutText;

    /// <summary>
    /// The title of the sheet of the sources of an album.
    /// </summary>
    public static string AlbumSourcesTitle => Strings.Search_OnlineAlbumSourcesTitle;

    /// <summary>
    /// The name of the line of the sources for TalkBack.
    /// </summary>
    public static string SourcesStatusName => Strings.Search_OnlineSourcesStatusName;


    /// <summary>
    /// Gets the title of the mini-player in preview.
    /// </summary>
    /// <param name="info">
    /// The preview.
    /// </param>
    /// <returns>
    /// The title and the artist.
    /// </returns>
    public static string PreviewLine(PreviewInfo info) => string.IsNullOrEmpty(info.Artist) ? info.Title : $"{info.Title} · {info.Artist}";
}
