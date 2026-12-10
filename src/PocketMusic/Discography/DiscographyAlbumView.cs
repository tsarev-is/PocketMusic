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
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;
using PocketMusic.Library;
using PocketMusic.Search;
using PocketMusic.Shell;

namespace PocketMusic.Discography;

internal sealed class DiscographyAlbumModel(DiscographyAlbumRef target, DiscographyPages pages) : ObservableObject
{
    private CancellationTokenSource? _loading;
    internal DiscographyAlbumRef Target => target;
    internal DiscographyEdition? Edition { get; private set; }
    internal IReadOnlyList<DiscographyEdition> Editions { get; private set; } = [];
    internal EditionPresence? Presence { get; private set; }
    internal string? Cover { get; private set; }
    internal DownloadJob? Job { get; private set; }
    internal bool Loading { get; private set; } = true;
    internal bool Failed { get; private set; }
    internal bool MissingPage { get; private set; }

    internal async Task LoadAsync()
    {
        Stop();
        var operation = _loading = new CancellationTokenSource();
        var token = operation.Token;
        Loading = true;
        Failed = false;
        MissingPage = false;
        OnPropertyChanged(string.Empty);
        try
        {
            var editions = await pages.Catalog.EditionsAsync(target.Artist, target.Release, target.ArtistMbid, true, token);
            var edition = await pages.Catalog.SelectedEditionAsync(target.Release, editions);
            token.ThrowIfCancellationRequested();
            Editions = editions;
            Edition = edition;
            if (edition is not null)
                Presence = await pages.Downloads.PresenceAsync(edition);
            await RefreshJobAsync(token);
            token.ThrowIfCancellationRequested();
            Failed = edition is null;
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
        await pages.Store.ChooseEditionAsync(edition);
        Edition = edition;
        Cover = null;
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
            pages.Message("Не удалось связать альбом с изданием");
            await RefreshAsync();
        }
    }

    internal async Task RefreshJobAsync(CancellationToken token = default)
    {
        if (Edition is not { } edition)
            return;
        try
        {
            var jobs = await pages.Jobs.GetAlbumOverviewAsync([edition.GroupId], token);
            if (Edition == edition)
            {
                Job = jobs.LastOrDefault(j => j.Discography?.Edition?.Id == edition.Id);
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

internal sealed class DiscographyAlbumView : Grid
{
    private readonly DiscographyAlbumModel _model;
    private readonly DiscographyPages _pages;
    private readonly StackPanel _body = new() { Name = "EditionTracks", Spacing = 6, Margin = new Thickness(16, 8, 16, 24) };
    private readonly DispatcherTimer _progress = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly TextBlock _jobStatus = Ui.Text("", "Subhead");
    private Button? _download;

    internal DiscographyAlbumView(DiscographyAlbumModel model, DiscographyPages pages)
    {
        _model = model;
        _pages = pages;
        Name = "NetworkAlbum";
        RowDefinitions = new("Auto,*");
        this.Place(NetworkPageParts.Header(model.Target.Release.Title, pages.Shell), 0);
        this.Place(new ScrollViewer { Content = _body }, 0, 1);
        ViewLifetime.Observe(this, model, property => { if (property == nameof(model.Job)) UpdateJob(); else Render(); });
        ViewLifetime.While(this, () => pages.Store.Changes.Changed += OnLibrary, () => pages.Store.Changes.Changed -= OnLibrary);
        ViewLifetime.While(this, () => pages.Jobs.Changed += OnJob, () => pages.Jobs.Changed -= OnJob);
        _progress.Tick += (_, _) => { _progress.Stop(); _ = model.RefreshJobAsync(); };
        AttachedToVisualTree += (_, _) => _ = model.LoadAsync();
        DetachedFromVisualTree += (_, _) => { _progress.Stop(); model.Stop(); };
        Render();
    }

    private void OnLibrary(object? sender, PocketMusic.Core.Library.LibraryChange change) =>
        Dispatcher.UIThread.Post(() => _ = _model.RefreshAsync());

    private void OnJob() => Dispatcher.UIThread.Post(() =>
    {
        if (this.IsAttachedToVisualTree() && !_progress.IsEnabled)
            _progress.Start();
    });

    private void Render()
    {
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
        if (_model.Failed || _model.Edition is not { } edition || _model.Presence is not { } presence)
        {
            _body.Children.Add(NetworkPageParts.Notice("EditionUnavailable", Icons.CloudOff, "Не удалось загрузить издание", "",
                DiscographyText.Retry, () => _ = _model.LoadAsync()));
            return;
        }

        var metadata = $"Издание: {string.Join(" · ", new[] { edition.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            RuPlural.Track.Count(edition.Tracks.Count), RuDuration.Total(TimeSpan.FromMilliseconds(edition.Tracks.Sum(t => t.DurationMs ?? 0))) }
            .Where(s => s is not null))}";
        AlbumHeading.Add(_body, DiscographySection.Picture(_model.Cover, 220), edition.Title, edition.Artist, metadata, null);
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
        if (_model.Editions.Count > 1)
            _body.Children.Add(Ui.Button("Изменить", ShowEditions, "secondary"));
        if (presence.Review is { } review)
        {
            _body.Children.Add(Ui.Text(DiscographyText.Review, "Title2"));
            _body.Children.Add(Ui.Text($"Ваш альбом · {review.Title} · {PocketMusic.Core.Text.RuPlural.Track.Count(review.Tracks.Count)}", "Subhead", 2));
            foreach (var track in review.Tracks)
                _body.Children.Add(Ui.Text(track.Title, "Caption", 2));
            _body.Children.Add(Ui.Button("Это он", () => _ = _model.BindAsync(), "secondary"));
            _body.Children.Add(Ui.Text("Это издание", "Headline"));
        }

        _body.Children.Add(_jobStatus);
        var missing = edition.Tracks.Count(t => t.StreamAvailable != false && !presence.Tracks.ContainsKey(t.Position));
        if (missing > 0)
        {
            var text = presence.Review is not null ? "Скачать это издание" : presence.Tracks.Count == 0 ? "Скачать альбом" : $"Скачать недостающие треки ({missing})";
            _download = Ui.Button(text, () =>
            {
                if (_model.Job is { State: DownloadState.Failed, Discography.Handled: false } failed)
                    _ = _pages.RetryAsync(failed, missingTracks: presence.Tracks.Count > 0);
                else
                    _pages.ShowConfirmation(this, _model.Target.Artist, _model.Target.ArtistMbid,
                        [new(_model.Target.Release, edition, presence.Tracks.Count > 0)], true);
            }, "primary");
            _download.Name = "DownloadAlbum";
            _body.Children.Add(_download);
            _body.Children.Add(Ui.Button(OnlineSearchTexts.AddToWishlist, () => _ = _pages.WishAsync(edition), "secondary"));
        }
        UpdateJob();
        foreach (var disc in edition.Tracks.GroupBy(t => t.Disc))
        {
            if (edition.DiscCount > 1)
                _body.Children.Add(Ui.Text($"Диск {disc.Key}", "Headline"));
            foreach (var track in disc)
            {
                var owned = presence.Tracks.ContainsKey(track.Position);
                var closed = track.StreamAvailable == false;
                var mark = closed ? OnlineSearchTexts.BandcampPurchase : owned ? "есть" : "нет";
                var row = new TrackRow
                {
                    Name = $"EditionTrack.{track.Position}",
                    Model = new(track.Title, track.Artist ?? edition.Artist, edition.Title, TimeSpan.FromMilliseconds(track.DurationMs ?? 0),
                        RowVariant.Album, AlbumArtist: edition.Artist, Number: track.Number, Badges: closed ? [] : [mark]),
                    IsHitTestVisible = false,
                    ShowActions = false,
                };
                AutomationProperties.SetName(row, $"{track.Title} · {mark}");
                if (closed)
                {
                    row.WrapTitle();
                    row.Opacity = 0.6;
                    _body.Children.Add(row);
                    var reason = Ui.Paragraph(mark, "Subhead");
                    reason.Margin = new Thickness(32, 0, 0, 0);
                    AutomationProperties.SetAccessibilityView(reason, AccessibilityView.Raw);
                    _body.Children.Add(reason);
                    if ((edition.SourceUrl ?? track.SourceUrl) is { } closedAddress)
                        _body.Children.Add(Ui.Button(OnlineSearchTexts.OpenBandcamp, () => _pages.OpenSource(closedAddress), "text"));
                }
                else if (edition.Source == SourceIds.Bandcamp && track.VideoId is { } trackId)
                {
                    var copy = ResultNormalizer.Normalize(new RawResult(RawKind.Track, edition.Source, trackId, track.Title,
                        [track.Artist ?? edition.Artist], edition.Title, track.DurationMs, 1)
                    {
                        ArtistId = edition.SourcePageId, AlbumId = edition.SourceType == "a" ? edition.SourceId : null,
                        Url = track.SourceUrl, ReleaseUrl = edition.SourceUrl, StreamAvailable = true, Format = new("mp3", 128),
                    });
                    var actions = new WrapPanel();
                    if (_pages.Network is { } network)
                    {
                        if (network.CanPreview(copy))
                            actions.Children.Add(Ui.Button(OnlineSearchTexts.Preview, () => _ = network.PreviewAsync(copy), "text"));
                        if (!owned)
                            actions.Children.Add(Ui.Button(OnlineSearchTexts.Download, () => _ = network.DownloadAsync(copy), "text"));
                    }
                    _body.Children.Add(row);
                    _body.Children.Add(actions);
                }
                else
                    _body.Children.Add(row);
            }
        }
    }

    private void UpdateJob()
    {
        var row = new DiscographyRow(_model.Target.Release, _model.Edition, _model.Presence, _model.Job);
        if (_download is not null)
            _download.IsVisible = !row.Active;
        _jobStatus.Text = row.Job is null ? "" : DiscographyText.Mark(row);
        _jobStatus.IsVisible = !string.IsNullOrEmpty(_jobStatus.Text);
    }

    private void ShowEditions()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var list = new StackPanel();
        foreach (var edition in _model.Editions.OrderBy(e => DiscographyMatching.DateSortKey(e.Date), StringComparer.Ordinal))
        {
            var line = string.Join(" · ", new[] { edition.Title, edition.Date, edition.Country,
                PocketMusic.Core.Text.RuPlural.Track.Count(edition.Tracks.Count), edition == _model.Edition ? "Выбрано" : null }.Where(s => s is not null));
            list.Children.Add(Ui.Button(line, () => { host.TryCloseTop(); _ = _model.ChooseAsync(edition); }, "text"));
        }
        host.Show(new BottomSheet(Ui.Text("Выберите издание", "Title2"), list, Ui.Button("Назад", () => host.TryCloseTop(), "text")));
    }
}
