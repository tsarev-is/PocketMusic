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
    private long _revision;
    private long _jobRefresh;
    private long _presenceRefresh;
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
        _completionCopies ??= LookUpCopiesAsync(edition, _revision);

    private async Task<IReadOnlyList<AlbumCandidate>> LookUpCopiesAsync(DiscographyEdition edition, long revision)
    {
        try
        {
            var prepared = await pages.Downloads.PrepareBatchAsync(edition.Artist, [(edition, target.Release.Title)], CancellationToken.None);
            return prepared.GetValueOrDefault(edition.Id)?.Candidates ?? [];
        }
        catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
        {
            pages.Logger<DiscographyAlbumModel>().LogInformation("The copies of the album could not be looked up ({Error}).", ex.GetType().Name);
            if (revision == _revision)
                _completionCopies = null;
            return [];
        }
    }

    internal Task LoadAsync() => LoadAsync(null);

    internal Task ChooseAsync(DiscographyEdition edition) => LoadAsync(edition);

    private async Task LoadAsync(DiscographyEdition? choice)
    {
        Stop();
        var revision = _revision;
        using var operation = _loading = new CancellationTokenSource();
        var token = operation.Token;
        Loading = true;
        Failed = ServiceFailed = MissingPage = NeedsEdition = false;
        Edition = null;
        Presence = null;
        Cover = null;
        _completionCopies = null;
        SetJobs([]);
        OnPropertyChanged(string.Empty);
        // Only the automatic opening belongs to the link search. Choosing an edition is an explicit action.
        using var reads = choice is null && target.LinkSearch is { } search ? Core.Metadata.Outbound.OutboundIntent.BeginSearchReads(search) : null;
        try
        {
            if (choice is not null)
            {
                await pages.Store.ChooseEditionAsync(choice);
                token.ThrowIfCancellationRequested();
                await LoadEditionAsync(choice, revision, token);
                return;
            }

            IReadOnlyList<DiscographyEdition> editions = target.Prepared is { } prepared ? [prepared]
                : await pages.Catalog.EditionsAsync(target.Artist, target.Release, target.ArtistMbid, true, token);
            var edition = await pages.Catalog.SelectedEditionAsync(target.Release, editions);
            token.ThrowIfCancellationRequested();
            if (target.Completion is { } completion)
            {
                // A library album may belong to another edition even if the catalog only lists one.
                var known = editions.FirstOrDefault(e => e.Id == completion.ReleaseMbid);
                var chosen = target.Release.IsMusicBrainz ? await pages.Store.SelectedEditionAsync(target.Release.Id) : null;
                token.ThrowIfCancellationRequested();
                var picked = chosen is null ? null : editions.FirstOrDefault(e => e.Id == chosen);
                NeedsEdition = known is null && picked is null && editions.Count > 0;
                edition = NeedsEdition ? null : known ?? picked ?? edition;
            }
            Editions = editions;
            if (edition is null)
                Failed = !NeedsEdition;
            else
                await LoadEditionAsync(edition, revision, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
        {
            if (revision != _revision)
                return;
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
                if (Loading)
                {
                    Loading = false;
                    OnPropertyChanged(string.Empty);
                }
            }
        }
    }

    private async Task LoadEditionAsync(DiscographyEdition edition, long revision, CancellationToken token)
    {
        var presence = await pages.Downloads.PresenceAsync(edition);
        token.ThrowIfCancellationRequested();
        var jobs = await ReadJobsAsync(edition, token);
        if (revision != _revision)
            return;

        // A position is meaningful only with the edition, ownership and download jobs that go together.
        Edition = edition;
        Presence = presence;
        SetJobs(jobs ?? []);
        Loading = false;
        pages.RememberNetworkTracks(edition);
        OnPropertyChanged(string.Empty);

        try
        {
            var cover = await pages.Catalog.EditionCoverAsync(edition, token);
            if (revision == _revision && cover is not null)
            {
                Cover = cover;
                OnPropertyChanged(nameof(Cover));
            }
        }
        catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
        {
            // A missing picture must not hide a playable track list.
            pages.Logger<DiscographyAlbumModel>().LogInformation("The album cover was unavailable ({Error}).", ex.GetType().Name);
        }
    }

    internal void Stop()
    {
        _revision++;
        _jobRefresh++;
        _presenceRefresh++;
        var active = _loading;
        _loading = null;
        active?.Cancel();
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

    private async Task<IReadOnlyList<DownloadJob>?> ReadJobsAsync(DiscographyEdition edition, CancellationToken token)
    {
        try
        {
            return await pages.Jobs.GetEditionOverviewAsync(edition, token);
        }
        catch (Exception ex) when (DiscographyViewModel.IsReadFailure(ex))
        {
            pages.Logger<DiscographyAlbumModel>().LogInformation("The album's download state could not be read ({Error}).", ex.GetType().Name);
            return null;
        }
    }

    private void SetJobs(IReadOnlyList<DownloadJob> jobs)
    {
        Job = jobs.LastOrDefault(j => j.Kind == DownloadKind.Album);
        var positions = jobs.Where(j => j.Kind == DownloadKind.Track && j.Discography?.Position is not null)
            .GroupBy(j => j.Discography!.Position!.Value).ToList();
        TrackJobs = positions.ToDictionary(g => g.Key, g => g.OrderByDescending(j => DownloadStateMachine.IsUnfinished(j.State))
            .ThenByDescending(j => DownloadStateMachine.IsActive(j.State)).ThenByDescending(j => j.Id).First());
        PositionJobs = positions.ToDictionary(g => g.Key, g => (IReadOnlyList<DownloadJob>)g.OrderByDescending(j => j.Id).ToList());
    }

    internal async Task RefreshJobAsync()
    {
        if (Edition is not { } edition)
            return;
        var refresh = ++_jobRefresh;
        if (await ReadJobsAsync(edition, default) is { } jobs && refresh == _jobRefresh)
        {
            SetJobs(jobs);
            OnPropertyChanged(nameof(Job));
        }
    }

    internal async Task RefreshAsync()
    {
        if (Edition is not { } edition)
            return;
        var refresh = ++_presenceRefresh;
        var presence = await pages.Downloads.PresenceAsync(edition);
        if (refresh == _presenceRefresh)
        {
            Presence = presence;
            OnPropertyChanged(nameof(Presence));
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
    private readonly DiscographySection.CoverPicture _picture = new(220);
    private readonly StackPanel _actions = new() { Spacing = 6 };
    private (int Missing, bool HasTracks, string? ReviewTitle, int? ReviewCount)? _shownActions;
    private readonly WindowedRows _reviewRows = new();
    private readonly WindowedRows _rows = new() { Margin = new Thickness(-16, 0) };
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
        this.Place(NetworkPageParts.Header(model.Target.Release.Title, pages.Shell, () => Run(ShowAlbumMenuAsync)), 0);
        var scroll = new ScrollViewer { Content = _body };
        this.Place(scroll, 0, 1);
        _rows.ShiftedAbove += ShiftAbove;
        _reviewRows.ShiftedAbove += ShiftAbove;
        void ShiftAbove(double shift)
        {
            if (scroll.Offset.Y >= 1)
                scroll.Offset = scroll.Offset.WithY(Math.Max(0, scroll.Offset.Y + shift));
        }
        ViewLifetime.Observe(this, model, property =>
        {
            if (property == nameof(model.Job))
                UpdateJob();
            else if (property == nameof(model.Cover))
                _picture.Set(model.Cover);
            else if (property == nameof(model.Presence) && model.Edition is { } edition && model.Presence is { } presence)
                UpdatePresence(edition, presence);
            else
                Render();
        });
        var changes = pages.Store.Changes;
        var jobs = pages.Jobs;
        ViewLifetime.While(this, () => changes.Changed += OnLibrary, () => changes.Changed -= OnLibrary);
        ViewLifetime.While(this, () => jobs.Changed += OnJob, () => jobs.Changed -= OnJob);
        _progress.Tick += (_, _) => { _progress.Stop(); _ = model.RefreshJobAsync(); };
        AttachedToVisualTree += (_, _) => _ = model.LoadAsync();
        DetachedFromVisualTree += (_, _) => { _progress.Stop(); model.Stop(); _preview?.Cancel(); _awaitingChoice = null; };
        Render();
    }

    private async Task ShowAlbumMenuAsync()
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
        var cover = await MenuCoverAsync();
        if (!this.IsAttachedToVisualTree())
        {
            cover?.Dispose();
            return;
        }

        var sheet = ActionMenu.Create(title, artist, cover, [actions], host, _pages.Messages,
            edition is null ? ArtworkPlaceholders.ForAlbum(artist, title) : Placeholder(edition));
        sheet.DetachedFromVisualTree += (_, _) => cover?.Dispose();
        host.Show(sheet);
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
        _rows.SetRows([]);
        _reviewRows.SetRows([]);
        _shownActions = null;
        _actions.Children.Clear();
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
        _picture.Art.Fallback = Placeholder(edition);
        _picture.Set(_model.Cover);
        // On a computer everything about the album and what can be done with it stands beside its picture.
        var details = _body;
        if (HostFeatures.Current.IsPhone)
        {
            AlbumHeading.Add(_body, _picture.Art, edition.Title, edition.Artist, metadata, null);
        }
        else
        {
            (_picture.Art.Parent as Panel)?.Children.Remove(_picture.Art);
            (_actions.Parent as Panel)?.Children.Remove(_actions);
            var heading = new PictureHeading(_picture.Art) { Margin = new Thickness(0, 0, 0, 16) };
            details = heading.Details;
            details.Spacing = 8;
            AlbumHeading.Add(details, null, edition.Title, edition.Artist, metadata, null);
            _body.Children.Add(heading);
        }

        if (edition.Source == SourceIds.Bandcamp)
        {
            var available = edition.Tracks.Count(track => track.StreamAvailable == true);
            details.Children.Add(Ui.Text($"Bandcamp · MP3 128 · {available}/{edition.Tracks.Count}", "Subhead"));
            if (edition.FreeArchive)
                details.Children.Add(Ui.Paragraph(OnlineSearchTexts.BandcampFree));
            if ((edition.FreeArchive || available < edition.Tracks.Count) && edition.SourceUrl is { } address)
            {
                var open = Ui.Button(OnlineSearchTexts.OpenBandcamp, () => _pages.OpenSource(address), "secondary");
                open.Name = "OpenBandcamp";
                details.Children.Add(open);
            }
        }
        if (edition.Source == Core.Sources.SoundCloud.SoundCloudParser.SourceName && edition.SourceUrl is { } page)
        {
            // The rows play and download in the app; only this button leads to the site.
            var open = Ui.Button(OnlineSearchTexts.OpenInSoundCloud, () => _pages.OpenSource(page), "secondary");
            open.Name = "OpenSoundCloud";
            details.Children.Add(open);
        }
        if (_model.Editions.Count > 1)
            details.Children.Add(Ui.Button(Strings.Discography_ChangeEdition, ShowEditions, "secondary"));
        details.Children.Add(_actions);
        UpdatePresence(edition, presence);
        _rows.SetRows(TrackRows(edition).ToList());
        _body.Children.Add(_rows);
    }

    private void UpdatePresence(DiscographyEdition edition, EditionPresence presence)
    {
        var missing = edition.Tracks.Count(t => t.StreamAvailable != false && presence.IsMissing(t.Position));
        var actions = (missing, presence.Tracks.Count > 0, presence.Review?.Title, presence.Review?.Tracks.Count);
        if (presence.Review is { } review)
            _reviewRows.SetRows(review.Tracks.Select(track => new WindowedRow($"owned:{track.Id}", track.Title,
                () => Ui.Text(track.Title, "Caption", 2))).ToList());
        else if (_reviewRows.Rows.Count > 0)
            _reviewRows.SetRows([]);
        if (_shownActions != actions)
        {
            _shownActions = actions;
            BuildActions(edition, presence, missing);
        }
        UpdateJob();
    }

    private void BuildActions(DiscographyEdition edition, EditionPresence presence, int missing)
    {
        _actions.Children.Clear();
        _download = null;
        if (presence.Review is { } review)
        {
            _actions.Children.Add(Ui.Text(DiscographyText.Review, "Title2"));
            _actions.Children.Add(Ui.Text(Loc.Format(Strings.Discography_YourAlbum, review.Title, PocketMusic.Core.Text.Nouns.Track.Count(review.Tracks.Count)), "Subhead", 2));
            _actions.Children.Add(_reviewRows);
            _actions.Children.Add(Ui.Button(Strings.Discography_ThisIsIt, () => _ = _model.BindAsync(), "secondary"));
            _actions.Children.Add(Ui.Text(Strings.Discography_ThisEdition, "Headline"));
        }

        _actions.Children.Add(_jobStatus);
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
            var wish = Ui.Button(OnlineSearchTexts.AddToWishlist, () => _ = _pages.WishAsync(edition), "secondary");
            if (HostFeatures.Current.IsPhone)
                _actions.Children.AddRange([_download, wish]);
            else
                _actions.Children.Add(new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _download, wish } });
        }
    }

    private IEnumerable<WindowedRow> TrackRows(DiscographyEdition edition)
    {
        foreach (var disc in edition.Tracks.GroupBy(t => t.Disc))
        {
            if (edition.DiscCount > 1)
            {
                var number = disc.Key;
                yield return new($"disc:{number}", edition.Id, () =>
                {
                    var heading = Ui.Text(Loc.Format(Strings.Discography_Disc, number), "Headline");
                    heading.Margin = new Thickness(16, 0, 16, 6);
                    return heading;
                });
            }

            foreach (var track in disc)
                yield return new($"track:{track.Position}", edition.Id, () => MakeRow(edition, track));
        }
    }

    private TrackRow MakeRow(DiscographyEdition edition, DiscographyTrack track)
    {
        var row = new TrackRow(showCollectionMark: true)
        {
            Name = $"EditionTrack.{track.Position}",
            DataContext = track,
            Margin = new Thickness(0, 0, 0, 6),
        };
        row.PlayRequested += () => Activate(edition, track);
        row.MenuRequested += () => ShowMenu(edition, track);
        row.QueueAtEndRequested += () =>
        {
            if (Owned(track) is { } owned) Run(() => _pages.Playback.AddToEnd([owned.Id]));
        };
        UpdateTrack(row, edition, track);
        return row;
    }

    private void UpdateJob()
    {
        if (_model.Edition is { } edition)
            foreach (var control in _rows.Children.OfType<TrackRow>())
                if (control.DataContext is DiscographyTrack track) UpdateTrack(control, edition, track);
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
        if (_model.Edition != edition || _model.Presence is not { } presence)
            return;
        var present = edition.Tracks.Count(track => presence.Tracks.ContainsKey(track.Position));
        var text = PocketMusic.Texts.HealthTexts.Completed(present, presence.Wanted);
        if (present < presence.Wanted)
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
                _completing = false;
                _ = _model.ChooseAsync(edition);
            }));
        }
        host.Show(new BottomSheet(Ui.Text(Strings.Discography_ChooseEditionTitle, "Title2"), list, Ui.Button(Strings.Discography_Back, () => host.TryCloseTop(), "text")));
    }
}
