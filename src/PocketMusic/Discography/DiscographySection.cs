using PocketMusic.Core.Sources;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Discography;

internal sealed class DiscographySection : StackPanel
{
    private readonly DiscographyViewModel _model;
    private readonly DiscographyPages _pages;
    private readonly Control _anchor;
    private ArtistCatalog? _prompted;
    private readonly DispatcherTimer _progress = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _presence = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _visibleCovers = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly DispatcherTimer _newExpiry = new();
    private readonly Dictionary<string, ReleaseTile> _cards = [];
    private Button? _downloadMissing;
    private ScrollViewer? _scroll;

    internal DiscographySection(DiscographyViewModel model, DiscographyPages pages, Control anchor)
    {
        _model = model;
        _pages = pages;
        _anchor = anchor;
        Name = "ArtistDiscography";
        Spacing = 8;
        _progress.Tick += (_, _) => { _progress.Stop(); _ = model.RefreshJobsAsync(); };
        _presence.Tick += (_, _) => { _presence.Stop(); _ = model.RefreshLocalAsync(); };
        _visibleCovers.Tick += (_, _) => { _visibleCovers.Stop(); LoadVisibleCovers(); };
        _newExpiry.Tick += (_, _) => RefreshNew();
        LayoutUpdated += (_, _) => ScheduleCovers();
        AttachedToVisualTree += (_, _) =>
        {
            _scroll = this.FindAncestorOfType<ScrollViewer>();
            if (_scroll is not null)
                _scroll.ScrollChanged += OnScrollChanged;
            ScheduleCovers();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_scroll is not null)
                _scroll.ScrollChanged -= OnScrollChanged;
            _scroll = null;
            _visibleCovers.Stop();
        };
        ViewLifetime.Observe(this, model, property =>
        {
            if (string.IsNullOrEmpty(property) || property == nameof(model.Selecting))
                Render();
        });
        anchor.AttachedToVisualTree += (_, _) => Attach();
        anchor.DetachedFromVisualTree += (_, _) => Detach();
        if (anchor.IsAttachedToVisualTree())
            Attach();
        Render();
    }

    private void Attach()
    {
        _model.Jobs.Changed -= OnJob;
        _model.Store.Changes.Changed -= OnLibrary;
        _model.Jobs.Changed += OnJob;
        _model.Store.Changes.Changed += OnLibrary;
        _model.PropertyChanged -= OnChanged;
        _model.PropertyChanged += OnChanged;
        _model.CardsChanged -= UpdateCards;
        _model.CardsChanged += UpdateCards;
        _model.AlbumCompleted -= OnAlbumCompleted;
        _model.AlbumCompleted += OnAlbumCompleted;
        _model.Store.EditionChanged -= OnEditionChanged;
        _model.Store.EditionChanged += OnEditionChanged;
        if (Ui.Service<Core.Acquisition.Follow.ArtistFollows>() is { } follows)
        {
            follows.Changed -= OnFollows;
            follows.Changed += OnFollows;
            OnFollows();
        }
        _ = _model.AttachAsync();
    }

    private void Detach()
    {
        _model.Jobs.Changed -= OnJob;
        _model.Store.Changes.Changed -= OnLibrary;
        _model.PropertyChanged -= OnChanged;
        _model.CardsChanged -= UpdateCards;
        _progress.Stop();
        _presence.Stop();
        _visibleCovers.Stop();
        _model.AlbumCompleted -= OnAlbumCompleted;
        _model.Store.EditionChanged -= OnEditionChanged;
        if (Ui.Service<Core.Acquisition.Follow.ArtistFollows>() is { } follows)
            follows.Changed -= OnFollows;
        _newExpiry.Stop();
        _model.Detach();
    }

    // The subscriptions were read again (a check found new releases, or the owner subscribed): the marks «новое» follow, and the first one
    // to run out goes at its time.
    private void OnFollows() => Dispatcher.UIThread.Post(RefreshNew);

    private void RefreshNew()
    {
        _newExpiry.Stop();
        if (!_anchor.IsAttachedToVisualTree() || Ui.Service<Core.Acquisition.Follow.ArtistFollows>() is not { } follows)
            return;
        foreach (var card in _cards.Values)
            card.Update(card.Row);
        var now = Ui.Service<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var next = _cards.Keys.Select(follows.NewUntil).Where(until => until > now).Min();
        if (next is { } until)
        {
            _newExpiry.Interval = until - now + TimeSpan.FromSeconds(1);
            _newExpiry.Start();
        }
    }

    private void OnJob() => Dispatcher.UIThread.Post(() =>
    {
        if (_anchor.IsAttachedToVisualTree() && !_progress.IsEnabled)
            _progress.Start();
    });

    private void OnLibrary(object? sender, LibraryChange change) => Dispatcher.UIThread.Post(() =>
    {
        if (_anchor.IsAttachedToVisualTree() && !_presence.IsEnabled)
            _presence.Start();
    });

    private void ScheduleCovers()
    {
        if (this.IsAttachedToVisualTree() && !_visibleCovers.IsEnabled && _cards.Count > 0)
            _visibleCovers.Start();
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs args) => ScheduleCovers();

    private void LoadVisibleCovers()
    {
        if (_scroll is not { } scroll)
            return;
        var viewport = new Rect(scroll.Bounds.Size);
        // Keep recently visible covers decoded within one screen of the viewport.
        var imageWindow = viewport.Inflate(new Thickness(0, viewport.Height));
        foreach (var card in _cards.Values)
        {
            var bounds = card.TranslatePoint(default, scroll) is { } origin ? new Rect(origin, card.Bounds.Size) : default;
            card.KeepCoverDecoded(bounds.Height > 0 && imageWindow.Intersects(bounds));
            if (card.Row is { Cover: null } row && bounds.Height > 0 && viewport.Intersects(bounds))
                _ = _model.LoadVisibleCoverAsync(row.Release.Id);
        }
    }

    private void UpdateCards(IReadOnlyList<DiscographyRow> rows)
    {
        foreach (var row in rows)
            if (_cards.TryGetValue(row.Release.Id, out var card))
                card.Update(row);
        if (_downloadMissing is not null)
            _downloadMissing.IsVisible = _model.HasMissingAlbums;
    }

    private void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_model.Catalog is { Choices.Count: > 0 } catalog && _prompted != catalog && !_model.Loading)
        {
            _prompted = catalog;
            Dispatcher.UIThread.Post(() => ShowArtists(catalog.Choices));
        }
    }

    private void OnAlbumCompleted(DownloadJob job) =>
        _pages.Message(Loc.Format(Strings.Discography_AlbumDownloaded, job.Title), Strings.Discography_Play, () => _ = _pages.PlayAsync(job.Id, job.Title));

    private void OnEditionChanged(string group) => Dispatcher.UIThread.Post(async () =>
    {
        if (_anchor.IsAttachedToVisualTree())
        {
            await _model.RefreshLocalAsync(changedGroup: group);
            await _model.RefreshJobsAsync();
        }
    });

    private void Render()
    {
        Children.Clear();
        _cards.Clear();
        _downloadMissing = null;
        var heading = Ui.Text(DiscographyText.Title, "Title2");
        AutomationProperties.SetHeadingLevel(heading, 2);
        Children.Add(heading);
        if (_model.Loading)
        {
            Children.Add(new Skeleton { Name = "DiscographyLoading" });
            Children.Add(new Skeleton());
        }
        if (_model.MissingPage)
        {
            Children.Add(NetworkPageParts.Notice("BandcampPageMissing", Icons.CloudOff, OnlineSearchTexts.BandcampPageMissing,
                OnlineSearchTexts.BandcampPageMoved, OnlineSearchTexts.BackToSearch, () => _pages.Shell?.HandleBack()));
            return;
        }
        if (_model.Failed)
        {
            var message = _model.Disabled ? Strings.Discography_SourceDisabled : _model.CatalogFailure is { } failure
                ? OnlineSearchTexts.BandcampFailure(failure) : Strings.Discography_NoNetwork;
            Children.Add(Ui.Paragraph(message, "Subhead"));
            Children.Add(Ui.Button(DiscographyText.Retry, () => _ = _model.LoadAsync(), "text"));
        }
        if (_model.Catalog is not { } catalog)
            return;
        if (catalog.Choices.Count > 0)
        {
            Children.Add(Ui.Button(Strings.Discography_ChooseArtist, () => ShowArtists(catalog.Choices), "secondary"));
            return;
        }
        if (catalog.Releases.Count == 0)
        {
            // Nothing in any catalog: MusicBrainz switched off and the services that did not answer are the reason, each with its action.
            var empty = Ui.Text(Strings.Discography_NoReleases, "Subhead");
            empty.Name = "DiscographyEmpty";
            Children.Add(empty);
            if (catalog.MusicBrainzDisabled)
                AddMusicBrainzOff(DiscographyText.MusicBrainzOff);
            var unanswered = (catalog.MusicBrainzUnavailable ? [DiscographyText.MusicBrainz] : Array.Empty<string>())
                .Concat(catalog.FailedSources).ToList();
            if (unanswered.Count > 0)
            {
                var reason = Ui.Paragraph(_model.Offline ? Strings.Discography_NoNetwork : DiscographyText.Unanswered(unanswered), "Subhead");
                reason.Name = "DiscographyEmptyReason";
                Children.Add(reason);
                Children.Add(Ui.Button(DiscographyText.Retry, () => _ = _model.LoadAsync(), "text"));
            }
            return;
        }
        if (catalog.MusicBrainzDisabled)
            AddMusicBrainzOff(DiscographyText.MusicBrainzFallback(catalog, disabled: true));
        else if (catalog.MusicBrainzUnavailable)
        {
            // MusicBrainz that did not answer is said with a retry; the catalogs of the sources are shown below.
            var unavailable = Ui.Paragraph(DiscographyText.MusicBrainzFallback(catalog, disabled: false), "Subhead");
            unavailable.Name = "DiscographyMusicBrainzUnavailable";
            Children.Add(unavailable);
            var retry = Ui.Button(DiscographyText.Retry, () => _ = _model.LoadAsync(), "text");
            retry.Name = "DiscographyMusicBrainzRetry";
            Children.Add(retry);
        }
        else if (catalog.YouTube)
            Children.Add(Ui.Text(DiscographyText.CatalogLine(catalog), "Subhead"));
        // A catalog that did not answer is named: the page shows the part the others gave.
        foreach (var failed in catalog.FailedSources)
        {
            var partial = Ui.Paragraph(DiscographyText.PartialCatalog(failed), "Subhead");
            partial.Name = "DiscographyPartial";
            Children.Add(partial);
        }
        if (catalog.Total > catalog.Releases.Count)
        {
            var count = Loc.Format(Strings.Discography_Loaded, catalog.Releases.Count, catalog.Total);
            Children.Add(catalog.Capped ? Ui.Text(count, "Subhead")
                : Ui.Button(count + " · " + DiscographyText.Retry, () => _ = _model.LoadAsync(), "text"));
        }

        if (!catalog.YouTube && catalog.Source != SourceIds.Bandcamp)
            AddFilters();
        if (_model.LoadingPresence)
            Children.Add(new Skeleton { Name = "DiscographyPresenceLoading", MinHeight = 32 });
        var actions = new WrapPanel();
        if (!catalog.YouTube && catalog.Source != SourceIds.Bandcamp && !_model.Selecting)
        {
            _downloadMissing = Ui.Button(Strings.Discography_DownloadAllMissing, () => _ = _model.SelectAllAsync(true, true), "primary");
            _downloadMissing.IsVisible = _model.HasMissingAlbums;
            actions.Children.Add(_downloadMissing);
        }
        if (_model.Selecting)
        {
            if (catalog.YouTube || catalog.Source == SourceIds.Bandcamp)
                actions.Children.Add(Ui.Button(Strings.Discography_SelectAll, () => _ = _model.SelectAllAsync(false, false, _model.Shown), "secondary"));
            else
                actions.Children.Add(Ui.Button(Strings.Discography_SelectMissing, () => _ = _model.SelectAllAsync(false, true), "secondary"));
            actions.Children.Add(Ui.Button(Strings.Discography_Done, _model.ExitSelection, "secondary"));
        }
        else
            actions.Children.Add(Ui.Button(Strings.Discography_Select, _model.EnterSelection, "secondary"));
        Children.Add(actions);

        if (catalog.YouTube || catalog.Source == SourceIds.Bandcamp)
        {
            var mixed = catalog.Releases.SelectMany(DiscographyText.SourcesOf).Distinct().Count() > 1;
            AddCards(_model.Shown, showSource: mixed);
            return;
        }
        var shown = _model.Shown;
        foreach (var (type, label) in DiscographyText.Types)
        {
            var rows = shown.Where(row => DiscographyText.Types.First(t => (t.Type & _model.Options.Types & row.Release.Types) != 0).Type == type).ToList();
            if (rows.Count == 0)
                continue;
            var section = Ui.Text(label, "Headline");
            AutomationProperties.SetHeadingLevel(section, 3);
            Children.Add(section);
            if (_model.Selecting)
                Children.Add(Ui.Button(Strings.Discography_SelectAllInSection, () => _ = _model.SelectAllAsync(false, false, rows), "secondary"));
            AddCards(rows);
        }
    }

    // MusicBrainz switched off in «Внешние сервисы»: the line and «Включить», which switches it on and opens the discography again.
    private void AddMusicBrainzOff(string text)
    {
        var line = Ui.Paragraph(text, "Subhead");
        line.Name = "DiscographyMusicBrainzOff";
        Children.Add(line);
        var enable = Ui.Button(DiscographyText.EnableMusicBrainz, () => _ = _model.EnableMusicBrainzAsync(), "text");
        enable.Name = "DiscographyMusicBrainzEnable";
        Children.Add(enable);
    }

    private void AddCards(IReadOnlyList<DiscographyRow> rows, bool showSource = false)
    {
        var cards = new AdaptiveGridPanel { Name = "DiscographyReleases" };
        foreach (var row in rows)
        {
            var card = new ReleaseTile(this, row, showSource);
            _cards[row.Release.Id] = card;
            cards.Children.Add(card);
        }
        Children.Add(cards);
        ScheduleCovers();
    }

    private void AddFilters()
    {
        var chips = new List<Control>();
        foreach (var (type, label) in DiscographyText.Types)
        {
            var count = _model.Rows.Count(r => (r.Release.Types & type) != 0);
            if (count == 0)
                continue;
            var chip = new Chip($"{label} {count}", (_model.Options.Types & type) != 0) { Name = "DiscographyType." + type };
            chip.SelectionChanged += selected => _ = _model.SetOptionsAsync(_model.Options with { Types = _model.Options.Types ^ type });
            chips.Add(chip);
        }
        Children.Add(new ChipStrip(chips) { Name = "DiscographyTypes" });
        var filters = new WrapPanel();
        filters.Children.Add(new ChoiceChip(_model.Options.ByName ? Strings.Discography_ByName : Strings.Discography_ByYear, ShowSort) { Name = "DiscographySort" });
        filters.Children.Add(Ui.Button(Strings.Discography_OtherArtist, () => _ = _model.LoadAsync(chooseAgain: true), "secondary"));
        Children.Add(filters);
        Children.Add(new SettingsRow(Strings.Discography_ShowUnofficial, Strings.SettingsSwitch,
            () => _ = _model.SetOptionsAsync(_model.Options with { IncludeUnofficial = !_model.Options.IncludeUnofficial }, reload: true),
            Strings.SettingsOn, Strings.SettingsOff) { IsOn = _model.Options.IncludeUnofficial });
    }

    private void ShowSort()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var choices = new StackPanel();
        foreach (var (label, byName) in new[] { (Strings.Discography_ByYear, false), (Strings.Discography_ByName, true) })
            choices.Children.Add(Ui.SheetRow(label, () =>
            {
                host.TryCloseTop();
                _ = _model.SetOptionsAsync(_model.Options with { ByName = byName });
            }));
        host.Show(new BottomSheet(Ui.Text(Strings.Discography_Sort, "Title2"), choices, Ui.Button(Strings.Discography_Back, () => host.TryCloseTop(), "secondary")));
    }

    private sealed class ReleaseTile : StackPanel
    {
        private readonly DiscographySection _section;
        private readonly Button _open;
        private readonly Button _retry;
        private readonly Button _wish;
        private readonly Button _missing;
        private readonly TextBlock _mark = Ui.Text("", "Subhead", 3);
        private readonly CollectionMark _collectionMark = new();
        private readonly Grid _status = new() { ColumnDefinitions = new("Auto,*") };
        private readonly TextBlock _new = Ui.Text(Texts.FollowTexts.NewMark, "Caption", 1);
        private readonly TextBlock _selection = Ui.Text("", "Subhead", 2);
        private readonly AlbumProgressRing _progress = new();
        private readonly CoverPicture _cover = new(144, decode: false);

        internal DiscographyRow Row { get; private set; }
        internal void KeepCoverDecoded(bool decode) => _cover.SetDecode(decode);

        internal ReleaseTile(DiscographySection section, DiscographyRow row, bool showSource)
        {
            _section = section;
            Row = row;
            _cover.Art.FillWidth();
            _cover.Art.MaxWidth = double.PositiveInfinity;
            _cover.Art.Fallback = ArtworkPlaceholders.ForAlbum(row.Release.Artist ?? section._model.Artist.Name, row.Release.Title);
            var content = new StackPanel
            {
                Spacing = 4, Margin = new Thickness(0, 0, 0, 8),
                Children = { new Grid { Children = { _cover.Art, _progress } }, Ui.Text(row.Release.Title, "Headline", 2) },
            };
            // A release of several catalogs names every source; one that matches another catalog only without the note of its edition says
            // so and is not taken for one release.
            if (showSource)
            {
                var sources = Ui.Text(DiscographyText.Sources(row.Release), "Caption", 2);
                sources.Name = "DiscographySources";
                content.Children.Add(sources);
            }
            if (row.Release.CheckEdition)
            {
                var check = Ui.Text(DiscographyText.Review, "Caption");
                check.Name = "DiscographyCheckEdition";
                content.Children.Add(check);
            }
            if (row.Release.Artist is { } artist)
                content.Children.Add(Ui.Text(artist, "Subhead", 2));
            if (row.Release.Date is { Length: >= 4 } date)
                content.Children.Add(Ui.Text(date[..4], "Caption"));
            _new.Name = "DiscographyNew";
            _new.Role(TextBlock.ForegroundProperty, "Accent");
            content.Children.Add(_new);
            _mark.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            _status.Place(_collectionMark, 0);
            _status.Place(_mark, 1);
            content.Children.Add(_status);
            content.Children.Add(_selection);
            _open = new MediaCard(row.Release.Title)
            {
                Content = content, Name = "DiscographyRelease." + row.Release.Id, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = default, Margin = new Thickness(4),
            };
            _open.Click += (_, _) => _section.Open(Row);
            _retry = Ui.Button(Strings.Discography_TryAgain, () => { if (Row.Job is { } job) _ = _section._pages.RetryAsync(job); }, "text");
            _wish = Ui.Button(OnlineSearchTexts.AddToWishlist, () => { if (Row.Job is { } job) _ = _section._pages.WishAsync(job); }, "text");
            _missing = Ui.Button(Strings.Discography_DownloadMissing,
                () => { if (Row.Job is { } job) _ = _section._pages.RetryAsync(job, missingTracks: true); }, "text");
            Children.Add(_open);
            Children.Add(_retry);
            Children.Add(_wish);
            Children.Add(_missing);
            Update(row);
        }

        internal void Update(DiscographyRow row)
        {
            Row = row;
            _cover.Set(row.Cover);
            var (mark, owned) = DiscographyText.Mark(row);
            // A release a check of the subscription found as new is marked for 14 days, whatever its download does.
            var fresh = Ui.Service<Core.Acquisition.Follow.ArtistFollows>()?.IsNew(row.Release.Id) == true;
            _new.IsVisible = fresh;
            _collectionMark.IsVisible = owned;
            _mark.Text = mark;
            _mark.IsVisible = mark.Length > 0;
            _mark.Margin = owned ? new Thickness(4, 0, 0, 0) : default;
            _status.IsVisible = owned || _mark.IsVisible;
            var selected = _section._model.IsSelected(row);
            _selection.IsVisible = selected;
            _selection.Text = row.Presence is { Tracks.Count: > 0 } ? Strings.Discography_OnlyMissing : Strings.Discography_Selected;
            _progress.IsVisible = row.Job?.State == DownloadState.Downloading;
            _progress.Set(row.Job is { Discography.EstimatedBytes: > 0 } running
                ? (double)running.BytesDone / running.Discography.EstimatedBytes : 0);
            AutomationProperties.SetName(_open, string.Join(" · ", new[]
            {
                row.Release.Title, row.Release.KnownSources.Count > 1 ? DiscographyText.Sources(row.Release) : "",
                row.Release.CheckEdition && mark != DiscographyText.Review ? DiscographyText.Review : "", fresh ? Texts.FollowTexts.NewMark : "",
                owned ? CollectionMark.AccessibleName : "", mark,
                selected ? Strings.Discography_Selected : "",
            }.Where(s => s.Length > 0)));
            var canRetry = !_section._model.Selecting && row.Job is { State: DownloadState.Failed, Discography.Handled: false };
            _wish.IsVisible = canRetry && row.Job?.Reason == DownloadReason.NoMatchingCopy;
            _missing.IsVisible = canRetry && !_wish.IsVisible && row.Presence?.Tracks.Count is > 0;
            _retry.IsVisible = canRetry && !_wish.IsVisible && !_missing.IsVisible;
        }
    }

    private void Open(DiscographyRow row)
    {
        if (!_model.Selecting)
        {
            _pages.Navigator?.Open(new DiscographyAlbumRef(_model.Artist, row.Release, _model.Catalog?.ArtistMbid));
            return;
        }
        if (row.Complete)
        {
            _pages.Message(Strings.Discography_AlreadyOwned);
            return;
        }
        _ = _model.ToggleAsync(row);
    }

    internal static Artwork Picture(string? cover, double size, PlaceholderArt? fallback = null)
    {
        var picture = new CoverPicture(size);
        picture.Art.Fallback = fallback;
        picture.Set(cover);
        return picture.Art;
    }

    private sealed class CoverPicture
    {
        private readonly int _width;
        private string? _path;
        private int _version;
        private bool _decode;

        internal Artwork Art { get; }

        internal CoverPicture(double size, bool decode = true)
        {
            _width = (int)Math.Ceiling(size * 2);
            _decode = decode;
            Art = new Artwork(size, 10) { MaxWidth = size, HorizontalAlignment = HorizontalAlignment.Center };
            Art.AttachedToVisualTree += (_, _) => _ = LoadAsync();
            Art.DetachedFromVisualTree += (_, _) => Clear();
        }

        internal void Set(string? path)
        {
            if (_path == path)
                return;
            _path = path;
            Clear();
            if (Art.IsAttachedToVisualTree())
                _ = LoadAsync();
        }

        internal void SetDecode(bool decode)
        {
            if (_decode == decode)
                return;
            _decode = decode;
            if (decode && Art.IsAttachedToVisualTree())
                _ = LoadAsync();
            else
                Clear();
        }

        private void Clear()
        {
            _version++;
            var image = Art.Source as IDisposable;
            Art.Source = null;
            image?.Dispose();
        }

        private async Task LoadAsync()
        {
            if (!_decode || _path is not { } path)
                return;
            var version = ++_version;
            Bitmap? bitmap;
            try
            {
                bitmap = await Task.Run(() =>
                {
                    using var stream = File.OpenRead(path);
                    return Bitmap.DecodeToWidth(stream, _width);
                });
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                return;
            }
            if (_version == version && Art.IsAttachedToVisualTree())
                Art.Source = bitmap;
            else
                bitmap.Dispose();
        }
    }

    /// <summary>
    /// Shows the artists of MusicBrainz of the name to choose from, when the discography has them and none was chosen: before a
    /// subscription, which is made to the chosen one.
    /// </summary>
    /// <param name="chosen">
    /// Runs after the choice, with the chosen artist (<see langword="null"/> for «Нет в списке»).
    /// </param>
    /// <returns>
    /// <see langword="false"/> when there is nothing to choose.
    /// </returns>
    internal bool ChooseArtist(Func<ArtistChoice?, Task> chosen)
    {
        if (_model.Catalog is not { Choices.Count: > 0 } catalog || _anchor.FindAncestorOfType<SheetHost>() is null)
            return false;
        ShowArtists(catalog.Choices, chosen);
        return true;
    }

    private void ShowArtists(IReadOnlyList<ArtistChoice> artists, Func<ArtistChoice?, Task>? chosen = null)
    {
        async Task ChooseAsync(SheetHost host)
        {
            var (selected, choice) = await ShowArtistChoiceAsync(host, artists);
            if (!selected)
                return;
            await _model.ChooseArtistAsync(choice);
            // A subscription made before the choice takes the chosen artist too.
            if (choice is not null)
                await ArtistFollowUi.AdoptArtistAsync(_model.Artist, choice.Artist.Id);
            if (chosen is not null)
                await chosen(choice);
        }

        if (_anchor.FindAncestorOfType<SheetHost>() is { } host)
            _ = ChooseAsync(host);
    }

    /// <summary>
    /// Shows the sheet «Выберите исполнителя» with the artists of MusicBrainz of a name and «Нет в списке».
    /// </summary>
    /// <param name="host">
    /// The sheets of the screen.
    /// </param>
    /// <param name="artists">
    /// The artists to choose from.
    /// </param>
    /// <returns>
    /// Whether a choice was made and the artist selected. «Нет в списке» is a choice with no artist.
    /// </returns>
    internal static Task<(bool Selected, ArtistChoice? Choice)> ShowArtistChoiceAsync(SheetHost host, IReadOnlyList<ArtistChoice> artists)
    {
        var result = new TaskCompletionSource<(bool, ArtistChoice?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Select(ArtistChoice? choice)
        {
            result.TrySetResult((true, choice));
            host.TryCloseTop();
        }

        var list = new StackPanel { Name = "DiscographyArtistOptions", Spacing = 8 };
        foreach (var choice in artists)
        {
            var artist = choice.Artist;
            var covers = new WrapPanel();
            foreach (var path in choice.Covers)
                covers.Children.Add(Picture(path, 64));
            var description = Describe(artist);
            var contents = new StackPanel
            {
                Spacing = 4,
                Children = { Ui.Text(artist.Name, "Headline", 2), Ui.Text(description, "Subhead", 2), covers },
            };
            var option = new ItemSurface { Content = contents, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 56,
                Margin = new Thickness(-BottomSheet.Inset, 0), Padding = new Thickness(BottomSheet.Inset, 8) };
            AutomationProperties.SetName(option, artist.Name + " · " + description);
            option.Click += (_, _) => Select(choice);
            list.Children.Add(option);
        }
        list.Children.Add(Ui.SheetRow(Strings.Discography_NotListed, () => Select(null)));
        var sheet = new BottomSheet(Ui.Text(Strings.Discography_ChooseArtistTitle, "Title2"), list, Ui.Button(Strings.Discography_Back, () => host.TryCloseTop(), "text"))
        {
            Name = "DiscographyArtistChoice",
        };
        void Closed(BottomSheet closed)
        {
            if (closed != sheet)
                return;
            host.Closed -= Closed;
            result.TrySetResult((false, null));
        }
        host.Closed += Closed;
        host.Show(sheet);
        return result.Task;
    }

    private static string Describe(PocketMusic.Core.Metadata.MusicBrainz.MbArtist artist)
    {
        var type = artist.Type switch
        {
            "Group" => Strings.Discography_ArtistType_Group, "Person" => Strings.Discography_ArtistType_Person,
            "Orchestra" => Strings.Discography_ArtistType_Orchestra, "Choir" => Strings.Discography_ArtistType_Choir, _ => null,
        };
        var country = artist.Country switch
        {
            "US" => Strings.Discography_Country_US, "GB" => Strings.Discography_Country_GB, "RU" => Strings.Discography_Country_RU,
            "DE" => Strings.Discography_Country_DE, "FR" => Strings.Discography_Country_FR, "JP" => Strings.Discography_Country_JP,
            "CA" => Strings.Discography_Country_CA, "AU" => Strings.Discography_Country_AU, _ => artist.Country,
        };
        var begin = artist.Begin is { Length: >= 4 } start ? start[..4] : artist.Begin;
        var end = artist.End is { Length: >= 4 } stop ? stop[..4] : artist.End;
        return string.Join(" · ", new[] { artist.Disambiguation, type, country, end is null ? begin : $"{begin}–{end}" }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private sealed class AlbumProgressRing : Control
    {
        private double _progress;

        internal AlbumProgressRing()
        {
            Width = Height = 48;
            HorizontalAlignment = HorizontalAlignment.Center;
            VerticalAlignment = VerticalAlignment.Center;
            IsHitTestVisible = false;
        }

        internal void Set(double progress)
        {
            var value = Math.Clamp(progress, 0.02, 0.999);
            if (_progress == value)
                return;
            _progress = value;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)), null, new Point(24, 24), 24, 24);
            var end = 2 * Math.PI * _progress - Math.PI / 2;
            var arc = new StreamGeometry();
            using (var path = arc.Open())
            {
                path.BeginFigure(new Point(24, 5), false);
                path.ArcTo(new Point(24 + 19 * Math.Cos(end), 24 + 19 * Math.Sin(end)), new Size(19, 19), 0,
                    _progress > 0.5, SweepDirection.Clockwise);
                path.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(Brushes.White, 3), arc);
        }
    }
}
