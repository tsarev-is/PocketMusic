namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// A request label contains only its purpose and network constraint. Feature code creates it at the
/// action that owns the request and carries it through retries or continuation of a selected download.
/// </summary>
public sealed class OutboundIntent
{
    internal OutboundIntent(OutboundOperation operation, bool wifiOnly = false, bool automatic = false)
    {
        Operation = operation;
        WifiOnly = wifiOnly;
        Automatic = automatic;
    }

    /// <summary>
    /// The purpose recorded in the journal.
    /// </summary>
    public OutboundOperation Operation { get; }

    /// <summary>
    /// Whether dispatch requires a Wi-Fi connection.
    /// </summary>
    public bool WifiOnly { get; }

    internal bool Automatic { get; }

    internal Func<bool>? MayDispatch { get; init; }

    internal CancellationToken OwnerCancellation { get; set; }

    internal long? GrantEpoch { get; init; }

    internal Guid RunId { get; } = Guid.NewGuid();

    internal OutboundIntent ForCoverAlbum() => new(Operation, WifiOnly)
    {
        GrantEpoch = GrantEpoch,
        OwnerCancellation = OwnerCancellation,
        MayDispatch = MayDispatch,
    };

    /// <summary>
    /// Returns an intent for an explicit network search trigger, or null when the event should stay local.
    /// </summary>
    public static OutboundIntent? Search(bool findAndDownload, SearchTrigger trigger, string text, TimeSpan idle = default)
    {
        if (!findAndDownload || string.IsNullOrWhiteSpace(text))
            return null;
        return trigger switch
        {
            SearchTrigger.Typed when text.Trim().Length >= 3 && idle >= TimeSpan.FromMilliseconds(500) => new(OutboundOperation.SourceSearch),
            SearchTrigger.Find or SearchTrigger.FindInNetwork or SearchTrigger.FindArtist => new(OutboundOperation.SourceSearch),
            _ => null,
        };
    }

    /// <summary>
    /// Load pictures for one restored search session from its saved image addresses.
    /// </summary>
    public static OutboundIntent RestoreSearchArtwork => new(OutboundOperation.RestoredSearchArtwork);

    /// <summary>
    /// Opening or retrying the selected artist’s discography.
    /// </summary>
    public static OutboundIntent ArtistDiscography => new(OutboundOperation.ArtistCatalog);

    /// <summary>
    /// An explicit request to find copies for the selection.
    /// </summary>
    public static OutboundIntent FindSelectedCopies => new(OutboundOperation.CopyLookup);

    /// <summary>
    /// A user-selected download with its original network constraint.
    /// </summary>
    public static OutboundIntent SelectedDownload(bool wifiOnly) => new(OutboundOperation.Download, wifiOnly);

    /// <summary>
    /// A preview the owner explicitly started.
    /// </summary>
    public static OutboundIntent SelectedPreview => new(OutboundOperation.Preview);

    /// <summary>
    /// Metadata enrichment for an imported file.
    /// </summary>
    public static OutboundIntent AfterImport => new(OutboundOperation.FileEnrichment);

    internal static OutboundIntent AutomaticEnrichment(Func<bool> mayDispatch, bool wifiOnly = false) =>
        new(OutboundOperation.FileEnrichment, wifiOnly) { MayDispatch = mayDispatch };

    /// <summary>
    /// Lyrics or credits of one track the owner asked for («Найти текст», «Загрузить кредиты»): the same operation as the enrichment
    /// after import, started by a tap.
    /// </summary>
    public static OutboundIntent TrackDetails => new(OutboundOperation.FileEnrichment);

    internal static OutboundIntent Update(bool automatic) => new(OutboundOperation.ExtractorUpdate, wifiOnly: automatic, automatic);
}
