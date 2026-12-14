using PocketMusic.Core.Sources;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Sources.YouTube;

namespace PocketMusic.Discography;

internal sealed record DiscographyRow(CatalogRelease Release, DiscographyEdition? Edition = null,
    EditionPresence? Presence = null, DownloadJob? Job = null, string? Cover = null)
{
    internal bool Complete => Presence?.Complete ?? Job?.State == DownloadState.Imported;
    internal bool Review => Presence?.Review is not null;
    internal bool Active => Job is { } job && DownloadStateMachine.IsUnfinished(job.State);
    internal long Estimate => Edition?.Tracks.Where(t => Presence?.IsMissing(t.Position) != false)
        .Sum(t => DiscographyMatching.TrackEstimate(t.DurationMs)) ?? 0;
}

internal sealed class DiscographyViewModel(DiscographyArtist artist, DiscographyStore store, DiscographyCatalog catalog,
    DiscographyDownloads downloads, DownloadJobStore jobs, ILogger<DiscographyViewModel> logger, INetworkStatus? network = null,
    string? presetMbid = null, PlaceholderArt? presetPlaceholder = null)
    : ObservableObject
{
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _page;
    private CancellationTokenSource? _estimate;
    private readonly SemaphoreSlim _refresh = new(1);
    private Dictionary<long, DownloadState>? _jobStates;
    private readonly HashSet<string> _excludeReviews = [];
    private readonly HashSet<string> _editionChecks = [];
    private readonly HashSet<string> _coverChecks = [];
    private readonly SemaphoreSlim _coverSlots = new(2);

    internal event Action<IReadOnlyList<DiscographyRow>>? CardsChanged;
    internal event Action<DownloadJob>? AlbumCompleted;
    private readonly HashSet<string> _selected = [];
    private bool _ready;

    internal DiscographyArtist Artist => artist;

    // Keep the search row's identity while the catalog is loading and after its metadata arrives.
    internal PlaceholderArt ArtistPlaceholder { get; } = presetPlaceholder
        ?? ArtworkPlaceholders.ForArtist(artist.Name, presetMbid, artist.Source, artist.NetworkId);

    internal DiscographyOptions Options { get; private set; } = new(presetMbid);
    internal ArtistCatalog? Catalog { get; private set; }
    internal ArtistPage? NetworkPage { get; private set; }
    internal string? ArtistPicture { get; private set; }
    internal IReadOnlyList<DiscographyRow> Rows { get; private set; } = [];
    internal bool Loading { get; private set; } = true;
    internal bool Failed { get; private set; }
    internal bool LoadingPresence { get; private set; }
    internal bool Disabled { get; private set; }
    internal SourceFailure? CatalogFailure { get; private set; }
    internal bool MissingPage { get; private set; }
    internal bool Selecting { get; private set; }
    internal bool Estimating { get; private set; }
    internal IReadOnlyList<DiscographyRow> Selected => Rows.Where(r => _selected.Contains(r.Release.Id)).ToList();
    internal IReadOnlyList<DiscographyRow> Shown => InOrder()
        .Where(r => Catalog?.YouTube == true || Catalog?.Source == SourceIds.Bandcamp || (Options.Types & r.Release.Category) != 0).ToList();

    // The releases without a date stand last in both orders of the dates.
    private IOrderedEnumerable<DiscographyRow> InOrder()
    {
        if (Options.ByName)
            return Rows.OrderBy(r => r.Release.Title, StringComparer.CurrentCultureIgnoreCase);
        var dated = Rows.OrderBy(r => string.IsNullOrWhiteSpace(r.Release.Date));
        return (Options.OldestFirst ? dated.ThenBy(r => r.Release.Date, StringComparer.Ordinal) : dated.ThenByDescending(r => r.Release.Date, StringComparer.Ordinal))
            .ThenBy(r => r.Release.Title, StringComparer.CurrentCultureIgnoreCase);
    }

    internal bool Offline => network?.IsConnected == false;
    internal bool HasMissingAlbums => !LoadingPresence && Catalog?.YouTube == false && Rows.Any(CanAutoSelect);
    internal long Free => downloads.FreeSpace;
    internal bool IsSelected(DiscographyRow row) => _selected.Contains(row.Release.Id);
    internal DiscographyStore Store => store;
    internal DownloadJobStore Jobs => jobs;

    internal async Task AttachAsync()
    {
        _page ??= new CancellationTokenSource();
        // A load the owner left (a card opened during «Повторить») starts again on return instead of leaving the page loading.
        if (!_ready || Loading)
            await LoadAsync();
        else
        {
            _editionChecks.Clear();
            await RefreshLocalAsync(hydrate: true, refreshSelection: true);
            await RefreshJobsAsync();
        }
    }

    internal void Detach()
    {
        CancelLoad();
        _page?.Cancel();
        _page?.Dispose();
        _page = null;
        _jobStates = null;
    }

    internal async Task LoadAsync(bool chooseAgain = false)
    {
        CancelLoad();
        var operation = _load = CancellationTokenSource.CreateLinkedTokenSource(_page?.Token ?? CancellationToken.None);
        var token = operation.Token;
        Loading = true;
        Failed = false;
        Disabled = false;
        CatalogFailure = null;
        MissingPage = false;
        Changed();
        try
        {
            if (ArtistPicture is null && artist.NetworkImage is not null)
                _ = LoadArtistPictureAsync(null, _page?.Token ?? token);
            if (NetworkPage is null or { Failed: true } && await catalog.ArtistPageAsync(artist, token) is { } network)
            {
                token.ThrowIfCancellationRequested();
                NetworkPage = network;
                if ((artist.Name.Length == 0 || artist.Name == artist.NetworkId) && network.Name is { Length: > 0 } name)
                    artist = artist with { Name = name };
                Changed(nameof(NetworkPage));
                if (artist.NetworkImage is null)
                    _ = LoadArtistPictureAsync(network, _page?.Token ?? token);
            }
            // Channel links have only an ID. Wait for a name before looking up preferences or asking other catalogs.
            if (artist.NetworkId is not null && artist.Name.Length == 0)
            {
                NetworkPage = null;
                Failed = true;
                return;
            }
            Options = await store.OptionsAsync(artist);
            // A row of one of several artists with this name in MusicBrainz opens the catalog of that artist.
            if (presetMbid is not null && Options.ArtistMbid != presetMbid)
            {
                Options = Options with { ArtistMbid = presetMbid, UseYouTube = false };
                if (!string.IsNullOrEmpty(artist.NetworkId))
                    await store.SaveOptionsAsync(artist, Options);
            }
            await foreach (var step in catalog.OpenStepsAsync(artist, Options, chooseAgain, NetworkPage, token))
            {
                token.ThrowIfCancellationRequested();
                if (!step.Completing)
                {
                    Show(step);
                    break;
                }

                // The releases that are on the page already say more than the beginning of the same catalog.
                if (Rows.Count > 0 && Catalog is not { Completing: true })
                    continue;
                Show(step);
                Changed();
                await RefreshLocalAsync(token);
                await RefreshJobsAsync(token);
            }

            _ready = true;
            Loading = false;
            LoadingPresence = Rows.Count > 0;
            Changed();
            if (Rows.Count == 0)
                return;
            if (Selecting)
                _ = EstimateAsync();
            await RefreshLocalAsync(token, hydrate: true);
            await RefreshJobsAsync(token);
            token.ThrowIfCancellationRequested();
            LoadingPresence = false;
            Changed();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogInformation("The discography could not be loaded ({Error}).", ex.GetType().Name);
            Failed = true;
            Disabled = ex is OutboundServiceDisabledException or SourceSearchException { Failure: SourceFailure.Disabled };
            if (artist.Source == SourceIds.Bandcamp && network?.IsConnected != false && ex is SourceSearchException source)
                CatalogFailure = source.Failure;
            MissingPage = ex is PocketMusic.Core.Sources.Bandcamp.BandcampPageNotFoundException;
        }
        finally
        {
            if (_load == operation)
            {
                Loading = false;
                LoadingPresence = false;
                _load = null;
                Changed();
            }
            operation.Dispose();
        }
    }

    // A release of the next catalog that is on the page under another ID (MusicBrainz took the place of its source) keeps its cover, its
    // download and its choice. Its tracks are those of the new catalog and are read again.
    private void Show(ArtistCatalog next)
    {
        var known = new Dictionary<string, DiscographyRow>(StringComparer.Ordinal);
        foreach (var row in Rows)
            foreach (var id in row.Release.AllIds)
                known.TryAdd(id, row);
        var selected = _selected.Count;
        Catalog = next;
        _jobStates = null;
        _editionChecks.Clear();
        Rows = next.Releases.Select(release =>
        {
            if (release.AllIds.Select(id => known.GetValueOrDefault(id)).FirstOrDefault(row => row is not null) is not { } row)
                return new DiscographyRow(release);
            if (row.Release.Id == release.Id)
                return row with { Release = release };
            foreach (var choice in new[] { _selected, _excludeReviews })
                if (choice.Remove(row.Release.Id))
                    choice.Add(release.Id);
            return new DiscographyRow(release, Job: row.Job, Cover: row.Cover);
        }).ToList();
        if (selected > 0)
            Changed(nameof(Selected));
    }

    internal Task RefreshLocalAsync(CancellationToken token = default, bool hydrate = false,
        bool refreshSelection = false, string? changedGroup = null) =>
        RefreshAsync(async ct =>
        {
            var owned = await store.CollectionAsync(artist.Name, Catalog?.ArtistMbid ?? Options.ArtistMbid,
                additionalArtists: Catalog?.Source == SourceIds.Bandcamp ? Rows.Select(r => r.Release.Artist).OfType<string>().Distinct().ToList() : null);
            var groups = owned.Select(a => a.GroupMbid).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var titles = owned.Select(a => DiscographyMatching.AlbumKey(a.Title)).ToHashSet(StringComparer.Ordinal);
            var recordings = owned.SelectMany(a => a.Tracks).Select(t => DiscographyMatching.AlbumKey(t.Title)).ToHashSet(StringComparer.Ordinal);
            var resolved = new Dictionary<string, (DiscographyEdition? Edition, EditionPresence? Presence)>();
            var intent = OutboundIntent.OpenScreen;
            foreach (var row in Rows)
            {
                ct.ThrowIfCancellationRequested();
                var release = row.Release;
                var edition = row.Edition;
                var title = DiscographyMatching.AlbumKey(release.Title);
                var associated = release.AllIds.Any(groups.Contains) || titles.Contains(title) ||
                    (release.Types == ReleaseTypes.Single || release.SourceType == "t") && recordings.Contains(title);
                var changed = release.Id == changedGroup || refreshSelection && edition?.IsMusicBrainz == true &&
                    await store.SelectedEditionAsync(release.Id) is { } selected && selected != edition.Id;
                if (changed || edition is null && (hydrate && associated || _editionChecks.Add(release.Id)))
                {
                    try { edition = await ResolveEditionAsync(release, hydrate && associated, intent, ct) ?? edition; }
                    catch (Exception ex) when (IsReadFailure(ex))
                    {
                        logger.LogInformation("The edition could not be read ({Error}).", ex.GetType().Name);
                    }
                }
                resolved[release.Id] = (edition, edition is null ? null : DiscographyMatching.Presence(edition, owned));
            }

            ct.ThrowIfCancellationRequested();
            UpdateRows(row => resolved.TryGetValue(row.Release.Id, out var item) &&
                (row.Edition is null || item.Edition?.Id == row.Edition.Id || row.Release.Id == changedGroup || refreshSelection) ?
                row with { Edition = item.Edition, Presence = item.Presence } : row);
        }, token);

    internal Task RefreshJobsAsync(CancellationToken token = default) =>
        RefreshAsync(async ct =>
        {
            // A release is found under its other IDs too: a download made from the channel playlist of a release of the page.
            var overview = await jobs.GetAlbumOverviewAsync(Rows.SelectMany(r => r.Release.AllIds).Distinct().ToArray(), ct);
            ct.ThrowIfCancellationRequested();
            UpdateRows(row =>
            {
                var ids = row.Release.AllIds.ToHashSet(StringComparer.Ordinal);
                var job = overview.LastOrDefault(j => j.Discography?.Edition is { } edition && ids.Contains(edition.GroupId) &&
                    (row.Edition is null || edition.Id == row.Edition.Id || edition.GroupId != row.Release.Id));
                return SameProgress(job, row.Job) ? row : row with { Job = job };
            });
            var prior = _jobStates;
            _jobStates = overview.ToDictionary(j => j.Id, j => j.State);
            if (prior is null)
                return;
            foreach (var row in Rows)
                if (row.Job is { State: DownloadState.Imported, Reason: not DownloadReason.AlreadyInCollection } complete
                    && (!prior.TryGetValue(complete.Id, out var state) || state != DownloadState.Imported))
                    AlbumCompleted?.Invoke(complete);
        }, token);

    private async Task RefreshAsync(Func<CancellationToken, Task> refresh, CancellationToken token)
    {
        if (Rows.Count == 0)
            return;
        token = token == default ? _page?.Token ?? new CancellationToken(canceled: true) : token;
        try
        {
            await _refresh.WaitAsync(token);
            try { await refresh(token); }
            finally { _refresh.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogInformation("The discography could not be refreshed ({Error}).", ex.GetType().Name);
        }
    }

    private static bool SameProgress(DownloadJob? left, DownloadJob? right) => left?.Id == right?.Id
        && left?.State == right?.State && left?.Reason == right?.Reason && left?.BytesDone == right?.BytesDone
        && left?.Discography?.EstimatedBytes == right?.Discography?.EstimatedBytes
        && left?.Discography?.Handled == right?.Discography?.Handled;

    private async Task LoadArtistPictureAsync(ArtistPage? page, CancellationToken token)
    {
        try
        {
            var picture = await catalog.ArtistPictureAsync(artist, page, token);
            token.ThrowIfCancellationRequested();
            ArtistPicture = picture;
            Changed(nameof(ArtistPicture));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task LoadVisibleCoverAsync(string group)
    {
        if (_page is null || !_coverChecks.Add(group))
            return;
        var token = _page.Token;
        try
        {
            await _coverSlots.WaitAsync(token);
            try
            {
                // The release may stand under another ID by now, when MusicBrainz answered meanwhile.
                var release = Rows.FirstOrDefault(r => r.Release.AllIds.Contains(group))?.Release;
                var cover = release is null ? null : await catalog.ReleaseCoverAsync(release, token);
                token.ThrowIfCancellationRequested();
                if (cover is not null)
                    UpdateRows(row => row.Cover is null && row.Release.AllIds.Contains(group) ? row with { Cover = cover } : row);
            }
            finally
            {
                _coverSlots.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { _coverChecks.Remove(group); }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            logger.LogInformation("The visible release cover could not be read ({Error}).", ex.GetType().Name);
        }
    }

    internal Task EnableMusicBrainzAsync()
    {
        catalog.EnableMusicBrainz();
        return LoadAsync();
    }

    internal async Task ChooseArtistAsync(ArtistChoice? chosen)
    {
        await catalog.ChooseArtistAsync(artist, Options, chosen?.Artist.Id);
        presetMbid = null;
        Rows = [];
        Catalog = null;
        _coverChecks.Clear();
        ExitSelection();
        await LoadAsync();
    }

    internal async Task SetOptionsAsync(DiscographyOptions options, bool reload = false)
    {
        Options = options;
        await store.SaveOptionsAsync(artist, options);
        if (reload)
            await LoadAsync();
        else
        {
            Changed();
            await RefreshLocalAsync(hydrate: true);
        }
    }

    internal void EnterSelection()
    {
        Selecting = true;
        Changed(nameof(Selecting));
    }

    internal void ExitSelection()
    {
        _estimate?.Cancel();
        _estimate = null;
        Estimating = false;
        Selecting = false;
        _selected.Clear();
        _excludeReviews.Clear();
        Changed(nameof(Selecting));
    }

    internal Task ToggleAsync(DiscographyRow row)
    {
        _excludeReviews.Remove(row.Release.Id);
        if (!_selected.Remove(row.Release.Id) && !row.Complete && !row.Active)
            _selected.Add(row.Release.Id);
        Changed(nameof(Selected));
        CardsChanged?.Invoke([row]);
        return EstimateAsync();
    }

    internal Task SelectAllAsync(bool onlyAlbums, bool ignoreReviews, IReadOnlyList<DiscographyRow>? section = null)
    {
        var entering = !Selecting;
        Selecting = true;
        // A section can outlive a download or a collection refresh.
        var ids = section?.Select(row => row.Release.Id).ToHashSet();
        var current = ids is null ? Rows : Rows.Where(row => ids.Contains(row.Release.Id)).ToList();
        foreach (var row in current)
        {
            if ((onlyAlbums ? CanAutoSelect(row) : !row.Complete && !row.Active && (!ignoreReviews || !row.Review)) &&
                _selected.Add(row.Release.Id) && (onlyAlbums || ignoreReviews))
                _excludeReviews.Add(row.Release.Id);
        }
        Changed(entering ? nameof(Selecting) : nameof(Selected));
        CardsChanged?.Invoke(current);
        return EstimateAsync();
    }

    private async Task EstimateAsync()
    {
        if (Estimating || _page is null)
            return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_page.Token);
        _estimate = operation;
        var token = operation.Token;
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        var intent = OutboundIntent.OpenScreen;
        Estimating = true;
        Changed(nameof(Estimating));
        try
        {
            while (Selecting && Selected.FirstOrDefault(r => r.Edition is null && attempted.Add(r.Release.Id)) is { } row)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (await ResolveEditionAsync(row.Release, true, intent, token) is not { } edition)
                        continue;
                    var presence = await downloads.PresenceAsync(edition);
                    token.ThrowIfCancellationRequested();
                    UpdateRows(r => r.Release.Id == row.Release.Id ? r with { Edition = edition, Presence = presence } : r);
                    Changed(nameof(Selected));
                }
                catch (Exception ex) when (IsReadFailure(ex))
                {
                    logger.LogInformation("The selected edition's duration could not be read ({Error}).", ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (_estimate == operation)
            {
                _estimate = null;
                Estimating = false;
                Changed(nameof(Estimating));
            }
        }
    }

    private async Task<DiscographyEdition?> ResolveEditionAsync(CatalogRelease release, bool fetch, OutboundIntent intent, CancellationToken token)
    {
        var editions = await catalog.EditionsAsync(artist, release, Catalog?.ArtistMbid ?? Options.ArtistMbid, fetch, token, intent);
        return await catalog.SelectedEditionAsync(release, editions);
    }

    private void CancelLoad()
    {
        var operation = _load;
        _load = null;
        LoadingPresence = false;
        operation?.Cancel();
    }

    private void UpdateRows(Func<DiscographyRow, DiscographyRow> update)
    {
        var changes = new List<DiscographyRow>();
        var selectionChanged = false;
        Rows = Rows.Select(row =>
        {
            var next = update(row);
            if (Equals(next, row))
                return row;
            if (next.Complete || next.Active || next.Review && _excludeReviews.Contains(next.Release.Id))
            {
                selectionChanged |= _selected.Remove(next.Release.Id);
                _excludeReviews.Remove(next.Release.Id);
            }
            changes.Add(next);
            return next;
        }).ToList();
        if (changes.Count > 0)
            CardsChanged?.Invoke(changes);
        if (selectionChanged)
            Changed(nameof(Selected));
    }

    private static bool CanAutoSelect(DiscographyRow row) => row.Release is { Types: ReleaseTypes.Album, Official: true } &&
        !row.Complete && !row.Active && !row.Review;

    private void Changed(string property = "") => OnPropertyChanged(property);

    internal static bool IsReadFailure(Exception ex) =>
        ex is MetadataUnavailableException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException ||
        DiscographyDownloads.IsSourceFailure(ex);
}
