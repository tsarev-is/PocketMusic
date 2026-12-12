namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// A request label contains only its purpose and network constraint. Feature code creates it at the
/// action that owns the request and carries it through retries or continuation of a selected download.
/// </summary>
public sealed class OutboundIntent
{
    private static readonly AsyncLocal<AutomaticWork?> s_automatic = new();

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

    /// <summary>
    /// Whether dispatch requires a network without a tariff, whatever its transport.
    /// </summary>
    internal bool TariffFreeOnly { get; init; }

    internal Func<bool>? MayDispatch { get; init; }

    /// <summary>
    /// Runs right before every request of the operation goes out, repeats and redirects included: it counts them, and throws to keep one back.
    /// </summary>
    internal Func<Uri, CancellationToken, Task>? BeforeRequest { get; init; }

    internal CancellationToken OwnerCancellation { get; set; }

    internal long? GrantEpoch { get; init; }

    internal Guid RunId { get; } = Guid.NewGuid();

    internal OutboundIntent ForCoverAlbum() => new(Operation, WifiOnly)
    {
        GrantEpoch = GrantEpoch,
        TariffFreeOnly = TariffFreeOnly,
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
            SearchTrigger.Find or SearchTrigger.FindInNetwork or SearchTrigger.FindArtist or SearchTrigger.MusicLink => new(OutboundOperation.SourceSearch),
            _ => null,
        };
    }

    /// <summary>
    /// Load pictures for one restored search session from its saved image addresses.
    /// </summary>
    public static OutboundIntent RestoreSearchArtwork => new(OutboundOperation.RestoredSearchArtwork);

    /// <summary>
    /// One public description request for an owner-supplied link.
    /// </summary>
    internal static OutboundIntent ResolveMusicLink => new(OutboundOperation.MusicLinkResolve);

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

    /// <summary>
    /// The daily batch of «Похожесть и новые релизы»: over Wi-Fi only, and not while music plays, so that the time of a request does not
    /// tell what is being listened to.
    /// </summary>
    internal static OutboundIntent Similarity(Func<bool> mayDispatch) =>
        new(OutboundOperation.ArtistSimilarity, wifiOnly: true) { MayDispatch = mayDispatch };

    /// <summary>
    /// The daily check of the new releases of the followed artists: on Wi-Fi only, and never while music plays.
    /// </summary>
    /// <param name="mayDispatch">
    /// Tells whether a request may go out now.
    /// </param>
    /// <returns>
    /// The intent of one check.
    /// </returns>
    internal static OutboundIntent NewReleases(Func<bool>? mayDispatch) =>
        new(OutboundOperation.NewReleases, wifiOnly: true) { MayDispatch = mayDispatch };

    /// <summary>
    /// The night search for the shelf «Можно скачать»: on Wi-Fi only, and never while music plays.
    /// </summary>
    /// <param name="mayDispatch">
    /// Tells whether a request may go out now.
    /// </param>
    /// <param name="beforeRequest">
    /// Counts every request before it goes out.
    /// </param>
    /// <returns>
    /// The intent of one run.
    /// </returns>
    internal static OutboundIntent DiscoveryCandidates(Func<bool>? mayDispatch, Func<Uri, CancellationToken, Task>? beforeRequest = null) =>
        new(OutboundOperation.DiscoveryCandidates, wifiOnly: true) { MayDispatch = mayDispatch, BeforeRequest = beforeRequest };

    /// <summary>
    /// The automatic work the current flow runs for, or <see langword="null"/> for the work of the owner.
    /// </summary>
    internal static AutomaticWork? CurrentAutomatic
    {
        get => s_automatic.Value;
        set => s_automatic.Value = value;
    }

    /// <summary>
    /// Makes every request of the current flow, whatever intent it names, a request of automatic work until the scope is disposed.
    /// </summary>
    /// <param name="work">
    /// The conditions the requests go out on.
    /// </param>
    /// <returns>
    /// The scope; disposing it restores the previous state.
    /// </returns>
    internal static IDisposable BeginAutomatic(AutomaticWork work)
    {
        var previous = s_automatic.Value;
        s_automatic.Value = work;
        return new AutomaticScope(previous);
    }

    internal static OutboundIntent Update(bool automatic) => new(OutboundOperation.ExtractorUpdate, wifiOnly: automatic, automatic);
}

/// <summary>
/// Automatic work without the owner (the downloads of subscriptions): its requests go out on Wi-Fi only, while its switch is on and
/// while nothing holds them.
/// </summary>
/// <param name="Allowed">
/// Tells whether the switch of the work is on.
/// </param>
/// <param name="MayDispatch">
/// Tells whether a request may go out now (no music plays).
/// </param>
internal sealed record AutomaticWork(Func<bool> Allowed, Func<bool>? MayDispatch = null);

internal sealed class AutomaticScope(AutomaticWork? previous) : IDisposable
{
    public void Dispose() => OutboundIntent.CurrentAutomatic = previous;
}
