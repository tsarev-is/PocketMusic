namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// Purposes declared in the privacy allowlist, including operations declared in their own requirements.
/// </summary>
public enum OutboundOperation
{
    /// <summary>
    /// Search for text entered by the owner.
    /// </summary>
    SourceSearch = 1,

    /// <summary>
    /// Load the selected artist's discography.
    /// </summary>
    ArtistCatalog,

    /// <summary>
    /// Find copies of selected releases or tracks.
    /// </summary>
    CopyLookup,

    /// <summary>
    /// Download or preview a selected item.
    /// </summary>
    Download,

    /// <summary>
    /// Enrich an imported file.
    /// </summary>
    FileEnrichment,

    /// <summary>
    /// Check or validate the extractor release.
    /// </summary>
    ExtractorUpdate,

    /// <summary>
    /// Resolve or stream a preview the owner selected.
    /// </summary>
    Preview,

    /// <summary>
    /// Look up a file fingerprint and duration.
    /// </summary>
    AcoustIdLookup,

    /// <summary>
    /// Find a cover for an album from its source.
    /// </summary>
    CoverFromSources,

    /// <summary>
    /// Sign in to the Soulseek server.
    /// </summary>
    SoulseekLogin,
    /// <summary>
    /// Search Soulseek or inspect a peer folder.
    /// </summary>
    SoulseekSearch,
    /// <summary>
    /// Transfer a selected file from a Soulseek peer.
    /// </summary>
    SoulseekDownload,
    /// <summary>
    /// Start a sharing session on Soulseek.
    /// </summary>
    SoulseekShare,

    /// <summary>
    /// Load pictures from the saved addresses of restored search results.
    /// </summary>
    RestoredSearchArtwork,

    /// <summary>
    /// «Улучшение копий»: look up and download better copies of tracks below the quality target, under the owner's numbered consent.
    /// </summary>
    QualityUpgrade,

    /// <summary>
    /// «Список желаний Soulseek»: search phrases of the tracks in «Отмеченные для улучшения», under a numbered consent of its own.
    /// </summary>
    SoulseekWishlist,

    /// <summary>
    /// Read the public description of a music link supplied by the owner.
    /// </summary>
    MusicLinkResolve,

    /// <summary>
    /// «Похожесть и новые релизы»: the MBIDs of followed artists (or their IDs on the source), once a day on Wi-Fi; the owner can switch
    /// it off.
    /// </summary>
    NewReleases,

    /// <summary>
    /// «Похожесть и новые релизы»: the MusicBrainz IDs of the artists of the library, in a batch once a day over Wi-Fi, and for an artist without
    /// one the name and the title of one track, for ListenBrainz or else MusicBrainz to tell the ID. It has the switch of <see cref="NewReleases"/>: for the owner both are one operation.
    /// </summary>
    ArtistSimilarity,

    /// <summary>
    /// «Кандидаты "Открытий"»: the names of artists and releases outside the collection, the name of a style and the IDs of the copies whose
    /// fragments are compared on the phone, at night on Wi-Fi; the owner can switch it off.
    /// </summary>
    DiscoveryCandidates,

    /// <summary>
    /// «Перепроверка желаемого»: the artist and the title of the wishes whose turn came, at night, then the ID of the sure copy that is
    /// downloaded; under a numbered consent of its own.
    /// </summary>
    WishlistRecheck,

    /// <summary>
    /// «Скачать модель»: the pinned files of the sound models, by a press of the owner. Nothing about the owner or the music goes out.
    /// </summary>
    SoundModelDownload,

    /// <summary>
    /// «Каталог радиостанций»: the text of a station search, the chosen genre and country, to Radio Browser, and the logos of the shown
    /// stations from their own addresses; under the consent «Интернет-радио».
    /// </summary>
    RadioCatalog,

    /// <summary>
    /// «Поток радиостанции»: the stream of the chosen station, from its own server and only while it plays; under the consent
    /// «Интернет-радио».
    /// </summary>
    RadioStream,
    PodcastFeed,
    PodcastEpisode,
    PodcastSearch,

    /// <summary>
    /// «Поток трека из сети»: the address and the stream of a track outside the collection that the radio or a mix has chosen. Only the ID of
    /// the track goes out.
    /// </summary>
    NetworkTrackStream,

    /// <summary>
    /// The update of Pocket Music itself: the newest release on GitHub and its package. Nothing about the owner or the music goes out.
    /// </summary>
    AppUpdate,

    /// <summary>
    /// «Проверка качества альбомов»: the artist and the title of the downloaded albums that could sound better, about once a month each, and the
    /// MusicBrainz ID of the album for its tracklist; under a numbered consent of its own. It downloads nothing.
    /// </summary>
    AlbumQualityCheck,

    /// <summary>
    /// «Автоматическая замена копий»: the download of a copy the check of the quality found for sure, from the source and the address the check
    /// found it at, in place of the files of an album or a track; under a numbered consent of its own that only the check can have. It searches
    /// nothing.
    /// </summary>
    QualityReplacement,

    /// <summary>
    /// The search of channels of YouTube for the podcasts: the text the owner entered, when they press «Найти»; under «Подкасты» and with YouTube
    /// switched on.
    /// </summary>
    PodcastChannelSearch,
}
