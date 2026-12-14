using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Text;
using PocketMusic.Library;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Discography;

internal sealed class DiscographyAlbumModel(DiscographyAlbumRef target, DiscographyPages pages) : ObservableObject
{
    private CancellationTokenSource? _loading;
    private long _jobRefresh;
    internal DiscographyAlbumRef Target => target;
    internal DiscographyEdition? Edition { get; private set; }
    internal IReadOnlyList<DiscographyEdition> Editions { get; private set; } = [];
    internal EditionPresence? Presence { get; private set; }
    internal string? Cover { get; private set; }
    internal DownloadJob? Job { get; private set; }
    internal IReadOnlyDictionary<int, DownloadJob> TrackJobs { get; private set; } = new Dictionary<int, DownloadJob>();

    /// <summary>
    /// Gets every track job of each position, newest first: an older single download keeps the copy a later album job does not name.
    /// </summary>
    internal IReadOnlyDictionary<int, IReadOnlyList<DownloadJob>> PositionJobs { get; private set; } = new Dictionary<int, IReadOnlyList<DownloadJob>>();

    /// <summary>
    /// Gets the copies looked up for positions the edition does not list, by edition and position.
    /// </summary>
    internal Dictionary<(string Edition, int Position), Core.Search.Matching.TargetDecision> Found { get; } = [];
    internal bool Loading { get; private set; } = true;

    /// <summary>
    /// Gets whether «Дополнить альбом» asks for the edition first: the album's edition is not known.
    /// </summary>
    internal bool NeedsEdition { get; private set; }
    internal bool Failed { get; private set; }
    internal bool MissingPage { get; private set; }

    /// <summary>
    /// Gets whether the editions could not be read because the service did not answer (not because the release has none).
    /// </summary>
    internal bool ServiceFailed { get; private set; }

    private Task<IReadOnlyList<AlbumCandidate>>? _completionCopies;

    /// <summary>
    /// The copies of the album «Дополнить альбом» takes one missing track from, looked up once per edition.
    /// </summary>
    /// <param name="edition">
    /// The edition.
    /// </param>
    /// <returns>
    /// The copies, or none when the sources could not be asked.
    /// </returns>
    internal Task<IReadOnlyList<AlbumCandidate>> CompletionCopiesAsync(DiscographyEdition edition) =>
        _completionCopies ??= LookUpCopiesAsync(edition);

    private async Task<IReadOnlyList<AlbumCandidate>> LookUpCopiesAsync(DiscographyEdition edition)
    {
        try
        {
            var prepared = await pages.Downloads.PrepareBatchAsync(edition.Artist, [(edition, target.Release.Title)], CancellationToken.None);
            return prepared.GetValueOrDefault(edition.Id)?.Candidates ?? [];
        }
        catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
        {
            pages.Logger<DiscographyAlbumModel>().LogInformation("The copies of the album could not be looked up ({Error}).", ex.GetType().Name);
            _completionCopies = null;
            return [];
        }
    }

    internal async Task LoadAsync()
    {
        Stop();
        var operation = _loading = new CancellationTokenSource();
        var token = operation.Token;
        Loading = true;
        Failed = false;
        ServiceFailed = false;
        MissingPage = false;
        OnPropertyChanged(string.Empty);
        // A page a shared link opened by itself reads its album and cover as part of the link's search.
        using var reads = target.LinkSearch is { } search ? Core.Metadata.Outbound.OutboundIntent.BeginSearchReads(search) : null;
        try
        {
            IReadOnlyList<DiscographyEdition> editions = target.Prepared is { } prepared ? [prepared]
                : await pages.Catalog.EditionsAsync(target.Artist, target.Release, target.ArtistMbid, true, token);
            var edition = await pages.Catalog.SelectedEditionAsync(target.Release, editions);
            token.ThrowIfCancellationRequested();
            Editions = editions;
            if (target.Completion is { } completion)
            {
                // The edition of the library's album, when MusicBrainz names it; otherwise the owner chooses it (also the only one listed,
                // the album may be another) before the tracklist counts and anything can be downloaded.
                var known = editions.FirstOrDefault(e => e.Id == completion.ReleaseMbid);
                var chosen = target.Release.IsMusicBrainz ? await pages.Store.SelectedEditionAsync(target.Release.Id) : null;
                var picked = chosen is null ? null : editions.FirstOrDefault(e => e.Id == chosen);
                NeedsEdition = known is null && picked is null && editions.Count > 0;
                edition = NeedsEdition ? null : known ?? picked ?? edition;
            }
            Edition = edition;
            if (edition is not null)
                Presence = await pages.Downloads.PresenceAsync(edition);
            await RefreshJobAsync(token);
            token.ThrowIfCancellationRequested();
            Failed = edition is null && !NeedsEdition;
            Loading = false;
            OnPropertyChanged(string.Empty);
            if (edition is not null)
            {
                pages.RememberNetworkTracks(edition);
                Cover = await pages.Catalog.EditionCoverAsync(edition, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
        {
            pages.Logger<DiscographyAlbumModel>().LogInformation("The album could not be opened ({Error}).", ex.GetType().Name);
            Failed = true;
            ServiceFailed = true;
            MissingPage = ex is Core.Sources.Bandcamp.BandcampPageNotFoundException;
        }
        finally
        {
            if (_loading == operation)
            {
                _loading = null;
                Loading = false;
                OnPropertyChanged(string.Empty);
            }
            operation.Dispose();
        }
    }

    internal void Stop()
    {
        var active = _loading;
        _loading = null;
        active?.Cancel();
    }

    internal async Task ChooseAsync(DiscographyEdition edition)
    {
        NeedsEdition = false;
        await pages.Store.ChooseEditionAsync(edition);
        Edition = edition;
        Cover = null;
        _completionCopies = null;
        await RefreshJobAsync();
        await RefreshAsync();
        var cover = await pages.Catalog.EditionCoverAsync(edition, CancellationToken.None);
        if (Edition == edition)
        {
            Cover = cover;
            OnPropertyChanged(string.Empty);
        }
    }

    internal async Task BindAsync()
    {
        if (Edition is { } edition && Presence?.Review is { } album)
        {
            try
            {
                if (await pages.Store.BindAsync(album, edition))
                {
                    await RefreshAsync();
                    return;
                }
            }
            catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex) || ex is UnauthorizedAccessException)
            {
                pages.Logger<DiscographyAlbumModel>().LogWarning(ex, "The local album could not be linked to the edition.");
            }
            pages.Message(Strings.Discography_BindFailed);
            await RefreshAsync();
        }
    }

    internal async Task RefreshJobAsync(CancellationToken token = default)
    {
        if (Edition is not { } edition)
            return;
        try
        {
            var refresh = ++_jobRefresh;
            var jobs = await pages.Jobs.GetEditionOverviewAsync(edition, token);
            if (Edition == edition && refresh == _jobRefresh)
            {
                Job = jobs.LastOrDefault(j => j.Kind == DownloadKind.Album);
                var positions = jobs.Where(j => j.Kind == DownloadKind.Track && j.Discography?.Position is not null)
                    .GroupBy(j => j.Discography!.Position!.Value).ToList();
                TrackJobs = positions.ToDictionary(g => g.Key, g => g.OrderByDescending(j => DownloadStateMachine.IsUnfinished(j.State))
                        .ThenByDescending(j => DownloadStateMachine.IsActive(j.State)).ThenByDescending(j => j.Id).First());
                PositionJobs = positions.ToDictionary(g => g.Key, g => (IReadOnlyList<DownloadJob>)g.OrderByDescending(j => j.Id).ToList());
                OnPropertyChanged(nameof(Job));
            }
        }
        catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
        {
            pages.Logger<DiscographyAlbumModel>().LogInformation("The album's download state could not be read ({Error}).", ex.GetType().Name);
        }
    }

    internal async Task RefreshAsync()
    {
        if (Edition is not { } edition)
            return;
        var presence = await pages.Downloads.PresenceAsync(edition);
        if (Edition == edition)
        {
            Presence = presence;
            OnPropertyChanged(string.Empty);
        }
    }
}

internal sealed partial class DiscographyAlbumView : Grid
{
    private readonly DiscographyAlbumModel _model;
    private readonly DiscographyPages _pages;
    private readonly StackPanel _body = new() { Name = "EditionTracks", Spacing = 6, Margin = new Thickness(16, 8, 16, 24) };
    private readonly DispatcherTimer _progress = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly TextBlock _jobStatus = Ui.Text("", "Subhead");
    private Button? _download;
    private readonly Dictionary<int, TrackRow> _rows = [];
    private CancellationTokenSource? _preview;
    private long? _awaitingChoice;
    private bool _askedEdition;
    private bool _completing;
    private long? _summarized;

    internal DiscographyAlbumView(DiscographyAlbumModel model, DiscographyPages pages)
    {
        _model = model;
        _pages = pages;
        Name = "NetworkAlbum";
        RowDefinitions = new("Auto,*");
        this.Place(NetworkPageParts.Header(model.Target.Release.Title, pages.Shell, ShowAlbumMenu), 0);
        this.Place(new ScrollViewer { Content = _body }, 0, 1);
        ViewLifetime.Observe(this, model, property => { if (property == nameof(model.Job)) UpdateJob(); else Render(); });
        var changes = pages.Store.Changes;
        var jobs = pages.Jobs;
        ViewLifetime.While(this, () => changes.Changed += OnLibrary, () => changes.Changed -= OnLibrary);
        ViewLifetime.While(this, () => jobs.Changed += OnJob, () => jobs.Changed -= OnJob);
        _progress.Tick += (_, _) => { _progress.Stop(); _ = model.RefreshJobAsync(); };
        AttachedToVisualTree += (_, _) => _ = model.LoadAsync();
        DetachedFromVisualTree += (_, _) => { _progress.Stop(); model.Stop(); _preview?.Cancel(); _awaitingChoice = null; };
        Render();
    }

    private void ShowAlbumMenu()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;

        var target = _model.Target;
        var release = target.Release;
        var edition = _model.Edition;
        var artist = edition?.Artist ?? release.Artist ?? target.Artist.Name;
        var title = edition?.Title ?? release.Title;
        var source = edition?.Source ?? target.SourceCopy?.Source ?? release.Source ?? "YouTubeMusic";
        var sourceId = edition?.BrowseId ?? edition?.SourceId ?? edition?.Id ?? release.SourceId ?? release.Id;
        if (sourceId.StartsWith(DiscographyCatalog.SoundCloudPrefix, StringComparison.Ordinal))
            sourceId = sourceId[DiscographyCatalog.SoundCloudPrefix.Length..];
        var origin = edition?.IsMusicBrainz == true || edition is null && release.IsMusicBrainz
            ? null
            : target.SourceCopy is { } copy && copy.Source == source ? copy : new SearchCopyOrigin(source, sourceId);

        var actions = new List<MenuAction>();
        var address = edition?.SourceUrl;
        var name = OnlineSearchTexts.SourceLabel(source);
        if (target.SharedLink is { } link)
        {
            address = link.Url;
            name = MusicLinkTexts.ServiceName(link.Service);
        }
        else if (address is null && origin is { Source: "YouTubeMusic" or "YouTube" })
        {
            address = sourceId.StartsWith("OLAK", StringComparison.Ordinal)
                ? "https://music.youtube.com/playlist?list=" + Uri.EscapeDataString(sourceId)
                : "https://music.youtube.com/browse/" + Uri.EscapeDataString(sourceId);
        }
        if (address is not null)
            actions.Add(new(OnlineSearchTexts.OpenIn(name), Icons.ChevronRight, () => { _pages.OpenSource(address); return null; }));
        actions.Add(FindElsewhere.Action(SearchIntent.Album(artist, title, origin), _pages.Shell));
        host.Show(ActionMenu.Create(title, artist, null, [actions], host, _pages.Messages,
            edition is null ? ArtworkPlaceholders.ForAlbum(artist, title) : Placeholder(edition)));
    }

    private void OnLibrary(object? sender, PocketMusic.Core.Library.LibraryChange change) => Dispatcher.UIThread.Post(() =>
    {
        if (this.IsAttachedToVisualTree())
            _ = _model.RefreshAsync();
    });

    private void OnJob() => Dispatcher.UIThread.Post(() =>
    {
        if (this.IsAttachedToVisualTree() && !_progress.IsEnabled)
            _progress.Start();
    });

    /// <summary>
    /// The picture of an edition without a cover: the playlist picture for a set of its source, else the picture of the album.
    /// </summary>
    /// <param name="edition">
    /// The edition.
    /// </param>
    /// <returns>
    /// The placeholder picture.
    /// </returns>
    internal static PlaceholderArt Placeholder(DiscographyEdition edition) =>
        edition.IsPlaylist ? PlaceholderArt.Playlist : ArtworkPlaceholders.ForAlbum(edition.Artist, edition.Title);

    private void Render()
    {
        _rows.Clear();
        _body.Children.Clear();
        _download = null;
        if (_model.Loading)
        {
            _body.Children.Add(new Skeleton());
            return;
        }
        if (_model.MissingPage)
        {
            _body.Children.Add(NetworkPageParts.Notice("BandcampPageMissing", Icons.CloudOff, OnlineSearchTexts.BandcampPageMissing,
                OnlineSearchTexts.BandcampPageMoved, OnlineSearchTexts.BackToSearch, () => _pages.Shell?.HandleBack()));
            return;
        }
        if (_model.NeedsEdition)
        {
            // «Дополнить альбом» counts nothing and downloads nothing before the owner says which edition the album is.
            _body.Children.Add(NetworkPageParts.Notice("EditionQuestion", Icons.Album, DiscographyText.WhichEdition, DiscographyText.WhichEditionHint,
                DiscographyText.ChooseEdition, ShowEditions));
            if (!_askedEdition)
            {
                _askedEdition = true;
                Dispatcher.UIThread.Post(ShowEditions);
            }
            return;
        }
        if (_model.Failed && _model.ServiceFailed && _model.Target.Completion is not null && _model.Target.Release.IsMusicBrainz)
        {
            _body.Children.Add(NetworkPageParts.Notice("EditionUnavailable", Icons.CloudOff, DiscographyText.Unanswered([DiscographyText.MusicBrainz]),
                DiscographyText.EditionsUnavailableHint, DiscographyText.Retry, () => _ = _model.LoadAsync()));
            return;
        }
        if (_model.Failed || _model.Edition is not { } edition || _model.Presence is not { } presence)
        {
            _body.Children.Add(NetworkPageParts.Notice("EditionUnavailable", Icons.CloudOff, Strings.Discography_EditionLoadFailed, "",
                DiscographyText.Retry, () => _ = _model.LoadAsync()));
            return;
        }

        var metadata = Loc.Format(Strings.Discography_EditionMetadata, string.Join(" · ", new[] { edition.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Nouns.Track.Count(edition.Tracks.Count), TextFormat.TotalTime(TimeSpan.FromMilliseconds(edition.Tracks.Sum(t => t.DurationMs ?? 0))) }
            .Where(s => s is not null)));
        AlbumHeading.Add(_body, DiscographySection.Picture(_model.Cover, 220, Placeholder(edition)), edition.Title, edition.Artist, metadata, null);
        if (edition.Source == SourceIds.Bandcamp)
        {
            var available = edition.Tracks.Count(track => track.StreamAvailable == true);
            _body.Children.Add(Ui.Text($"Bandcamp · MP3 128 · {available}/{edition.Tracks.Count}", "Subhead"));
            if (edition.FreeArchive)
                _body.Children.Add(Ui.Paragraph(OnlineSearchTexts.BandcampFree));
            if ((edition.FreeArchive || available < edition.Tracks.Count) && edition.SourceUrl is { } address)
            {
                var open = Ui.Button(OnlineSearchTexts.OpenBandcamp, () => _pages.OpenSource(address), "secondary");
                open.Name = "OpenBandcamp";
                _body.Children.Add(open);
            }
        }
        if (edition.Source == Core.Sources.SoundCloud.SoundCloudParser.SourceName && edition.SourceUrl is { } page)
        {
            // The rows play and download in the app; only this button leads to the site.
            var open = Ui.Button(OnlineSearchTexts.OpenInSoundCloud, () => _pages.OpenSource(page), "secondary");
            open.Name = "OpenSoundCloud";
            _body.Children.Add(open);
        }
        if (_model.Editions.Count > 1)
            _body.Children.Add(Ui.Button(Strings.Discography_ChangeEdition, ShowEditions, "secondary"));
        if (presence.Review is { } review)
        {
            _body.Children.Add(Ui.Text(DiscographyText.Review, "Title2"));
            _body.Children.Add(Ui.Text(Loc.Format(Strings.Discography_YourAlbum, review.Title, PocketMusic.Core.Text.Nouns.Track.Count(review.Tracks.Count)), "Subhead", 2));
            foreach (var track in review.Tracks)
                _body.Children.Add(Ui.Text(track.Title, "Caption", 2));
            _body.Children.Add(Ui.Button(Strings.Discography_ThisIsIt, () => _ = _model.BindAsync(), "secondary"));
            _body.Children.Add(Ui.Text(Strings.Discography_ThisEdition, "Headline"));
        }

        _body.Children.Add(_jobStatus);
        var missing = edition.Tracks.Count(t => t.StreamAvailable != false && !presence.Tracks.ContainsKey(t.Position));
        if (missing > 0)
        {
            var text = presence.Review is not null ? Strings.Discography_DownloadEdition : presence.Tracks.Count == 0 ? Strings.Discography_DownloadAlbum
                : Loc.Format(Strings.Discography_DownloadMissingCount, missing);
            _download = Ui.Button(text, () =>
            {
                if (_model.Job is { State: DownloadState.Failed, Discography.Handled: false } failed)
                    _ = _pages.RetryAsync(failed, missingTracks: presence.Tracks.Count > 0);
                else
                    _pages.ShowConfirmation(this, _model.Target.Artist, _model.Target.ArtistMbid,
                        [_model.Target.Completion is { } completion
                            ? new(_model.Target.Release, edition, false) { Prefer = completion }
                            : new(_model.Target.Release, edition, presence.Tracks.Count > 0)], true, () => { _completing = true; _summarized = _model.Job?.Id; });
            }, "primary");
            _download.Name = "DownloadAlbum";
            _body.Children.Add(_download);
            _body.Children.Add(Ui.Button(OnlineSearchTexts.AddToWishlist, () => _ = _pages.WishAsync(edition), "secondary"));
        }
        UpdateJob();
        foreach (var disc in edition.Tracks.GroupBy(t => t.Disc))
        {
            if (edition.DiscCount > 1)
                _body.Children.Add(Ui.Text(Loc.Format(Strings.Discography_Disc, disc.Key), "Headline"));
            foreach (var track in disc)
            {
                // The row's press highlight runs edge to edge, past the page's side margins.
                var row = new TrackRow(showCollectionMark: true) { Name = $"EditionTrack.{track.Position}", Margin = new Thickness(-16, 0) };
                row.PlayRequested += () => Activate(edition, track);
                row.MenuRequested += () => ShowMenu(edition, track);
                row.QueueAtEndRequested += () =>
                {
                    if (Owned(track) is { } owned) Run(() => _pages.Playback.AddToEnd([owned.Id]));
                };
                _rows.Add(track.Position, row);
                _body.Children.Add(row);
                UpdateTrack(row, edition, track);
            }
        }
    }

    private void UpdateJob()
    {
        if (_model.Edition is { } edition)
            foreach (var track in edition.Tracks)
                if (_rows.TryGetValue(track.Position, out var control)) UpdateTrack(control, edition, track);
        if (_awaitingChoice is { } id && _model.TrackJobs.Values.FirstOrDefault(j => j.Id == id) is { } job)
        {
            if (job.Reason == DownloadReason.ChoiceRequired && job.CandidatesJson is not null && this.FindAncestorOfType<SheetHost>() is { } host)
            {
                _awaitingChoice = null;
                ShowChoice(host, job);
            }
            else if (job.IsFinished) _awaitingChoice = null;
        }
        if (_completing && _model.Job is { IsFinished: true } finished && finished.Id != _summarized && _model.Edition is { } done)
        {
            _summarized = finished.Id;
            _completing = false;
            _ = SummarizeAsync(done);
        }
        var row = new DiscographyRow(_model.Target.Release, _model.Edition, _model.Presence, _model.Job);
        if (_download is not null)
            _download.IsVisible = !row.Active;
        // A finished or cancelled album job says nothing more than its rows do: the line shows only a job that runs or needs the owner.
        var (status, owned) = DiscographyText.Mark(row);
        _jobStatus.Text = owned || row.Job is null or { State: DownloadState.Imported or DownloadState.Cancelled } ? "" : status;
        _jobStatus.IsVisible = !string.IsNullOrEmpty(_jobStatus.Text);
    }

    // «Альбом дополнен: 10 из 10», or «Не найдено 1 трек» with «В желаемое».
    private async Task SummarizeAsync(DiscographyEdition edition)
    {
        await _model.RefreshAsync();
        if (_model.Presence is not { } presence)
            return;
        var present = edition.Tracks.Count(track => presence.Tracks.ContainsKey(track.Position));
        var text = PocketMusic.Texts.HealthTexts.Completed(present, edition.Tracks.Count);
        if (present < edition.Tracks.Count)
            _pages.Message(text, OnlineSearchTexts.AddToWishlist, () => _ = _pages.WishAsync(edition));
        else
            _pages.Message(text);
    }

    private void ShowEditions()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var list = new StackPanel();
        foreach (var edition in _model.Editions.OrderBy(e => DiscographyMatching.DateSortKey(e.Date), StringComparer.Ordinal))
        {
            var line = string.Join(" · ", new[] { edition.Title, edition.Date, edition.Country,
                PocketMusic.Core.Text.Nouns.Track.Count(edition.Tracks.Count), edition == _model.Edition ? Strings.Discography_Selected : null }.Where(s => s is not null));
            list.Children.Add(Ui.SheetRow(line, () =>
            {
                host.TryCloseTop();
                _preview?.Cancel();
                _awaitingChoice = null;
                _ = _model.ChooseAsync(edition);
            }));
        }
        host.Show(new BottomSheet(Ui.Text(Strings.Discography_ChooseEditionTitle, "Title2"), list, Ui.Button(Strings.Discography_Back, () => host.TryCloseTop(), "text")));
    }
}
