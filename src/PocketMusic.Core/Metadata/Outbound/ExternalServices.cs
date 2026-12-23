using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// Reads and writes the preferences shared by the privacy screens and outbound boundary.
/// </summary>
public sealed class ExternalServices
{
    private readonly IAppSettings settings;
    private readonly LibraryDbWriter? writer;
    private readonly Task _initialization;
    private volatile bool _coverFromSourcesEnabled;
    private readonly Lock _serviceChanges = new();
    private readonly Dictionary<string, CancellationTokenSource> _serviceLifetimes = new(StringComparer.Ordinal);

    /// <summary>
    /// Reads the cover permission after the library database is ready.
    /// </summary>
    public ExternalServices(IAppSettings settings, LibraryDbWriter? writer = null)
    {
        this.settings = settings;
        this.writer = writer;
        _coverFromSourcesEnabled = writer is not null;
        _initialization = writer is null ? Task.CompletedTask : LoadCoverGrantAsync(writer);
        QualityUpgrades = new OperationGrant(OutboundOperation.QualityUpgrade, writer);
        SoulseekWishlist = new OperationGrant(OutboundOperation.SoulseekWishlist, writer);
        WishlistRecheck = new OperationGrant(OutboundOperation.WishlistRecheck, writer);
        QualityReplacement = new OperationGrant(OutboundOperation.QualityReplacement, writer);
        AlbumQuality = new OperationGrant(OutboundOperation.AlbumQualityCheck, writer) { Dependents = [QualityReplacement] };
        QualityReplacement.Parent = AlbumQuality;
        PodcastSearch = new OperationGrant(OutboundOperation.PodcastSearch, writer);
        PodcastNightRefresh = new OperationGrant(OutboundOperation.PodcastFeed, writer, nameof(PodcastNightRefresh));
        Podcasts = new OperationGrant(OutboundOperation.PodcastFeed, writer, nameof(Podcasts))
            { Dependents = [PodcastNightRefresh, PodcastSearch] };
        PodcastSearch.Parent = PodcastNightRefresh.Parent = Podcasts;
        InternetRadio = new OperationGrant(OutboundOperation.RadioCatalog, writer, InternetRadioGrant);
    }

    /// <summary>
    /// The name of the consent «Интернет-радио» in the database: one consent for the catalog and the streams.
    /// </summary>
    internal const string InternetRadioGrant = "InternetRadio";

    /// <summary>
    /// The consent «Интернет-радио» (off by default): the catalog of Radio Browser and the streams of the stations.
    /// </summary>
    public OperationGrant InternetRadio { get; }

    public OperationGrant Podcasts { get; }
    public OperationGrant PodcastSearch { get; }
    public OperationGrant PodcastNightRefresh { get; }

    /// <summary>
    /// Labels a request for a channel or a playlist of YouTube among the podcasts. It needs the podcasts allowed and YouTube switched on.
    /// </summary>
    /// <param name="operation">
    /// The purpose.
    /// </param>
    /// <param name="address">
    /// The feed that is asked for, or <see langword="null"/>.
    /// </param>
    /// <param name="night">
    /// The conditions of the refresh at night, or <see langword="null"/>.
    /// </param>
    /// <param name="wifi">
    /// Whether the request waits for Wi-Fi.
    /// </param>
    /// <param name="interactive">
    /// Whether the owner waits for the answer.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    internal OutboundIntent VideoRequest(OutboundOperation operation, Uri? address = null, Func<bool>? night = null, bool wifi = false, bool interactive = false)
    {
        if (!AreVideosAllowed || night is not null && operation == OutboundOperation.PodcastChannelSearch)
            throw new OutboundServiceDisabledException();
        var primary = Podcasts.Start(operation) ?? throw new OutboundServiceDisabledException();
        var extra = night is null ? null : PodcastNightRefresh.Start(operation) ?? throw new OutboundServiceDisabledException();
        return new OutboundIntent(operation, wifiOnly: wifi || night is not null, automatic: night is not null)
        {
            GrantEpoch = primary.GrantEpoch, OwnerCancellation = primary.OwnerCancellation, AdditionalGrant = extra,
            PodcastAddress = address, Videos = true, MayDispatch = night, TariffFreeOnly = night is not null, Interactive = interactive && night is null,
        };
    }

    /// <summary>
    /// Whether channels of YouTube may be asked for as podcasts: the podcasts are allowed and YouTube is switched on.
    /// </summary>
    public bool AreVideosAllowed => Podcasts.Enabled && IsEnabled(OutboundProvider.YouTube);

    internal OutboundIntent PodcastRequest(OutboundOperation operation, Uri address, Func<bool>? night = null, bool wifi = false)
    {
        if (operation == OutboundOperation.PodcastSearch && (night is not null || OutboundIntent.CurrentAutomatic is not null))
            throw new OutboundServiceDisabledException();
        var primary = Podcasts.Start(operation) ?? throw new OutboundServiceDisabledException();
        var secondary = operation == OutboundOperation.PodcastSearch ? PodcastSearch : night is null ? null : PodcastNightRefresh;
        var extra = secondary is null ? null : secondary.Start(operation) ?? throw new OutboundServiceDisabledException();
        return new OutboundIntent(operation, wifiOnly: wifi || night is not null, automatic: night is not null)
        {
            GrantEpoch = primary.GrantEpoch, OwnerCancellation = primary.OwnerCancellation, AdditionalGrant = extra,
            PodcastAddress = address, StreamHost = address.IdnHost, MayDispatch = night, TariffFreeOnly = night is not null,
        };
    }

    /// <summary>
    /// The addresses the operations of «Интернет-радио» may reach now.
    /// </summary>
    public RadioAllowlist RadioAddresses { get; } = new();

    /// <summary>
    /// The consent to «Улучшение копий».
    /// </summary>
    public OperationGrant QualityUpgrades { get; }

    /// <summary>
    /// The consent to «Список желаний Soulseek».
    /// </summary>
    public OperationGrant SoulseekWishlist { get; }

    /// <summary>
    /// The consent to «Перепроверка желаемого».
    /// </summary>
    public OperationGrant WishlistRecheck { get; }

    /// <summary>
    /// The consent to «Искать альбомы в лучшем качестве» under «Проверка качества альбомов».
    /// </summary>
    public OperationGrant AlbumQuality { get; }

    /// <summary>
    /// The consent to «Заменять автоматически» under «Когда найдена копия лучше»: only while the check of the quality is on.
    /// </summary>
    public OperationGrant QualityReplacement { get; }

    /// <summary>
    /// Tells whether an operation under a numbered consent still has the one its request was started with; any other operation has none.
    /// </summary>
    internal bool HasCurrentGrant(OutboundIntent intent) => intent.Operation switch
    {
        OutboundOperation.PodcastSearch => !intent.Automatic && OutboundIntent.CurrentAutomatic is null && Podcasts.IsCurrent(intent)
            && intent.AdditionalGrant is { } search && PodcastSearch.IsCurrent(search),
        OutboundOperation.PodcastChannelSearch => !intent.Automatic && OutboundIntent.CurrentAutomatic is null && Podcasts.IsCurrent(intent),
        OutboundOperation.PodcastFeed or OutboundOperation.PodcastEpisode => Podcasts.IsCurrent(intent)
            && (!intent.Automatic && OutboundIntent.CurrentAutomatic is null ||
                intent is { Automatic: true, WifiOnly: true, TariffFreeOnly: true, MayDispatch: not null, AdditionalGrant: { } night }
                && PodcastNightRefresh.IsCurrent(night)),
        OutboundOperation.CoverFromSources => IsCurrentCoverGrant(intent),
        OutboundOperation.QualityUpgrade => QualityUpgrades.IsCurrent(intent),
        OutboundOperation.SoulseekWishlist => SoulseekWishlist.IsCurrent(intent),
        OutboundOperation.WishlistRecheck => WishlistRecheck.IsCurrent(intent),
        OutboundOperation.AlbumQualityCheck => AlbumQuality.IsCurrent(intent),
        OutboundOperation.QualityReplacement => QualityReplacement.IsCurrent(intent),
        OutboundOperation.RadioCatalog or OutboundOperation.RadioStream => InternetRadio.IsCurrent(intent),
        _ => true,
    };

    private readonly SemaphoreSlim _coverChanges = new(1, 1);
    private CancellationTokenSource _coverLifetime = new();

    /// <summary>
    /// Raised when the in-memory cover permission changes.
    /// </summary>
    public event EventHandler? CoverFromSourcesChanged;

    /// <summary>
    /// Whether source cover lookup is enabled.
    /// </summary>
    public bool CoverFromSourcesEnabled => _coverFromSourcesEnabled;

    /// <summary>
    /// Completes when the persisted cover permission is available.
    /// </summary>
    public Task CoverPermissionsReady => _initialization;

    private async Task LoadCoverGrantAsync(LibraryDbWriter library)
    {
        await library.Ready.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var enabled = (await library.Database.ReadAsync(ReadCoverGrant).ConfigureAwait(false)).Enabled;
        var changed = _coverFromSourcesEnabled != enabled;
        _coverFromSourcesEnabled = enabled;
        if (changed)
            CoverFromSourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Saves the cover permission and cancels outstanding requests when it is turned off.
    /// </summary>
    public async Task SetCoverFromSourcesAsync(bool enabled)
    {
        if (writer is null)
            throw new InvalidOperationException("Cover source grants require the library database.");
        await _initialization.ConfigureAwait(false);
        await _coverChanges.WaitAsync().ConfigureAwait(false);
        try
        {
            var changed = await writer.ExecuteAsync(c => c.Execute(
                """
                UPDATE operation_grant SET enabled = @enabled, grant_epoch = grant_epoch + 1
                WHERE operation = 'CoverFromSources' AND enabled <> @enabled
                """, ("@enabled", enabled))).ConfigureAwait(false);
            if (changed == 0 && _coverFromSourcesEnabled == enabled)
                return;
            _coverFromSourcesEnabled = enabled;
            if (!enabled)
            {
                var old = _coverLifetime;
                _coverLifetime = new CancellationTokenSource();
                old.Cancel();
                old.Dispose();
            }
        }
        finally
        {
            _coverChanges.Release();
        }
        CoverFromSourcesChanged?.Invoke(this, EventArgs.Empty);
    }

    internal async Task<OutboundIntent?> StartCoverRequestAsync(bool wifiOnly, CancellationToken token, Func<bool>? mayDispatch = null, OutboundProvider? provider = OutboundProvider.YouTubeMusic)
    {
        if (writer is null)
            return null;
        await _initialization.WaitAsync(token).ConfigureAwait(false);
        await _coverChanges.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var grant = await writer.Database.ReadAsync(ReadCoverGrant, token).ConfigureAwait(false);
            return !grant.Enabled || provider is { } source && !IsEnabled(source) ? null :
                new(OutboundOperation.CoverFromSources, wifiOnly) { GrantEpoch = grant.Epoch, OwnerCancellation = _coverLifetime.Token, MayDispatch = mayDispatch };
        }
        finally
        {
            _coverChanges.Release();
        }
    }

    internal bool IsCurrentCoverGrant(OutboundIntent intent)
    {
        var grant = ReadCoverGrant();
        return grant.Enabled && grant.Epoch == intent.GrantEpoch;
    }

    internal static bool IsCurrentCoverGrant(SqliteConnection connection, OutboundIntent intent)
    {
        var grant = ReadCoverGrant(connection);
        return grant.Enabled && grant.Epoch == intent.GrantEpoch;
    }

    private (long Epoch, bool Enabled) ReadCoverGrant() => writer?.Ready.IsCompletedSuccessfully == true
        ? writer.Database.Read(ReadCoverGrant) : (0, false);

    private static (long Epoch, bool Enabled) ReadCoverGrant(SqliteConnection c) =>
        c.Query("SELECT grant_epoch, enabled FROM operation_grant WHERE operation = 'CoverFromSources'",
            r => (r.GetInt64(0), r.GetBoolean(1))).Single();

    internal const string AutomaticUpdateKey = "extractor.automatic";

    /// <summary>
    /// Whether scheduled extractor checks are enabled.
    /// </summary>
    public bool AutomaticUpdates => settings.Get(AutomaticUpdateKey) != "off";

    internal const string AutomaticAppUpdateKey = "updates.automatic";

    /// <summary>
    /// Whether the app looks for its own new version once a day over Wi-Fi.
    /// </summary>
    public bool AutomaticAppUpdates => settings.Get(AutomaticAppUpdateKey) != "off";

    internal void SetAutomaticAppUpdates(bool enabled) => SetPreference(AutomaticAppUpdateKey, enabled);

    internal void SetAutomaticUpdates(bool enabled) => SetPreference(AutomaticUpdateKey, enabled);

    internal CancellationToken ServiceLifetime(OutboundProvider provider) => Lifetime(Preference(provider));

    internal CancellationToken AutomaticUpdatesLifetime => Lifetime(AutomaticUpdateKey);

    private CancellationToken Lifetime(string? key)
    {
        if (key is null)
            return default;
        lock (_serviceChanges)
        {
            if (settings.Get(key) == "off")
                return new CancellationToken(canceled: true);
            if (!_serviceLifetimes.TryGetValue(key, out var lifetime))
                _serviceLifetimes.Add(key, lifetime = new CancellationTokenSource());
            return lifetime.Token;
        }
    }

    /// <summary>
    /// Returns the preference used by every operation that targets the provider.
    /// </summary>
    public bool IsEnabled(OutboundProvider provider) =>
        Preference(provider) is not { } key || settings.Get(key) != "off";

    /// <summary>
    /// Raised after a service is switched on or off (the work that waited for it is queued again).
    /// </summary>
    public event EventHandler<ServiceToggledEventArgs>? Toggled;

    /// <summary>
    /// Whether one operation of an enabled service may run: «Похожесть и новые релизы» and «Кандидаты "Открытий"» can be switched off on their
    /// own in «Внешние сервисы» under «О приложении»; every other operation follows its service.
    /// </summary>
    /// <param name="operation">
    /// The operation.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the owner switched the operation off.
    /// </returns>
    public bool IsOperationEnabled(OutboundOperation operation) => operation switch
    {
        OutboundOperation.NewReleases or OutboundOperation.ArtistSimilarity => settings.Get(NewReleasesKey) != "off",
        OutboundOperation.DiscoveryCandidates => settings.Get(DiscoveryCandidatesKey) != "off",
        OutboundOperation.NetworkTrackStream => NetworkTracksAllowed(),
        _ => true,
    };

    /// <summary>
    /// Whether «Новое из сети» is not «Выключено». The setting stands with the recommendations, in another store than the switches here.
    /// </summary>
    internal Func<bool> NetworkTracksAllowed { get; set; } = static () => true;

    internal const string NewReleasesKey = "privacy.new-releases";

    internal const string DiscoveryCandidatesKey = "privacy.discovery-candidates";

    /// <summary>
    /// Switches «Кандидаты "Открытий"»: without it nothing is searched for at night, and «Открытия недели» keep only the collection.
    /// </summary>
    /// <param name="enabled">
    /// Whether the night search may run.
    /// </param>
    public void SetDiscoveryCandidatesEnabled(bool enabled)
    {
        var was = IsOperationEnabled(OutboundOperation.DiscoveryCandidates);
        settings.Set(DiscoveryCandidatesKey, enabled ? "on" : "off");
        if (was != enabled)
            OperationToggled?.Invoke(this, EventArgs.Empty);
    }

    internal const string SubscriptionDownloadsKey = "privacy.subscription-downloads";

    /// <summary>
    /// Switches «Похожесть и новые релизы», one operation: without it the daily check of the
    /// followed artists stops, and the recommendations use only what the phone knows itself.
    /// </summary>
    /// <param name="enabled">
    /// Whether both daily requests may run.
    /// </param>
    public void SetNewReleasesEnabled(bool enabled)
    {
        var was = IsOperationEnabled(OutboundOperation.NewReleases);
        settings.Set(NewReleasesKey, enabled ? "on" : "off");
        if (was != enabled)
            OperationToggled?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Gets whether new releases of the followed artists may be downloaded without the owner («Загрузки по подпискам»,
    /// on by default; each subscription still chooses its own mode).
    /// </summary>
    public bool SubscriptionDownloadsEnabled => settings.Get(SubscriptionDownloadsKey) != "off";

    /// <summary>
    /// Switches the automatic downloads of the subscriptions; the downloads already started go on.
    /// </summary>
    /// <param name="enabled">
    /// Whether new releases may be queued automatically.
    /// </param>
    public void SetSubscriptionDownloadsEnabled(bool enabled)
    {
        var was = SubscriptionDownloadsEnabled;
        settings.Set(SubscriptionDownloadsKey, enabled ? "on" : "off");
        if (was != enabled)
            OperationToggled?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Raised when the owner switches «Похожесть и новые релизы» or the automatic downloads of the subscriptions.
    /// </summary>
    public event EventHandler? OperationToggled;

    /// <summary>
    /// Changes the preference for a switchable service.
    /// </summary>
    public void SetEnabled(OutboundProvider provider, bool enabled)
    {
        var key = Preference(provider) ?? throw new ArgumentOutOfRangeException(nameof(provider));
        if (SetPreference(key, enabled))
        {
            Toggled?.Invoke(this, new ServiceToggledEventArgs(provider, enabled));
        }
    }

    private bool SetPreference(string key, bool enabled)
    {
        CancellationTokenSource? revoked = null;
        bool changed;
        lock (_serviceChanges)
        {
            changed = (settings.Get(key) != "off") != enabled;
            settings.Set(key, enabled ? "on" : "off");
            if (changed && !enabled)
                _serviceLifetimes.Remove(key, out revoked);
        }
        using (revoked)
            revoked?.Cancel();
        return changed;
    }

    private static string? Preference(OutboundProvider provider) => provider switch
    {
        OutboundProvider.AcoustID => "privacy.acoustid",
        OutboundProvider.MusicBrainz => "privacy.musicbrainz",
        OutboundProvider.CoverArtArchive => "privacy.cover-art",
        OutboundProvider.Lrclib => "privacy.lrclib",
        OutboundProvider.YouTubeMusic or OutboundProvider.YouTube => "source.youtube-music",
        OutboundProvider.SoundCloud => "source.soundcloud",
        OutboundProvider.Bandcamp => "source.bandcamp",
        _ => null,
    };
}

/// <summary>
/// A service was switched on or off.
/// </summary>
/// <param name="provider">
/// The service.
/// </param>
/// <param name="enabled">
/// Whether it is on now.
/// </param>
public sealed class ServiceToggledEventArgs(OutboundProvider provider, bool enabled) : EventArgs
{
    /// <summary>
    /// Gets the service.
    /// </summary>
    public OutboundProvider Provider { get; } = provider;

    /// <summary>
    /// Gets whether the service is on now.
    /// </summary>
    public bool Enabled { get; } = enabled;
}
