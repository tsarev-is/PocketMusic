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
    /// Load the selected artist’s discography.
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
    /// «Telegram: вход»: the phone number and the code; the cloud password only as the check value of the protocol.
    /// </summary>
    TelegramLogin,

    /// <summary>
    /// «Telegram: сессия»: opens or keeps the connection of the saved session.
    /// </summary>
    TelegramSession,

    /// <summary>
    /// «Telegram: каналы»: the list of the channels the account is subscribed to.
    /// </summary>
    TelegramDialogs,

    /// <summary>
    /// «Telegram: лента»: new audio messages of the selected channels; the owner can switch it off.
    /// </summary>
    TelegramFeed,

    /// <summary>
    /// «Telegram: поиск»: a search in the selected channels or, when switched on, in all chats of the account.
    /// </summary>
    TelegramSearch,

    /// <summary>
    /// «Telegram: загрузка»: the parts of a file the owner chose.
    /// </summary>
    TelegramDownload,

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
    /// «Похожесть и новые релизы»: the MusicBrainz IDs of the artists of the library, in a batch once a day over Wi-Fi. It has the
    /// switch of <see cref="NewReleases"/>: for the owner both are one operation.
    /// </summary>
    ArtistSimilarity,
}
