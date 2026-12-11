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
}
