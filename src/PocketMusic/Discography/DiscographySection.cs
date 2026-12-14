using System.Globalization;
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
    // The lines and the controls above the releases are made anew when something changes; the tiles of the releases and their grids stay,
    // so a cover is not decoded again and the releases do not move.
    private readonly TextBlock _completing = Ui.Text(DiscographyText.Completing, "Subhead");
    private readonly ChipStrip _filters = new([]) { Name = "DiscographyTypes" };
    private readonly StackPanel _head = new() { Spacing = 8 };
    private readonly StackPanel _releases = new() { Spacing = 8 };
    private readonly Dictionary<ReleaseTypes, ReleaseGroup> _groups = [];
    private Dictionary<string, ReleaseTile> _cards = [];
    private Button? _downloadMissing;
    private bool _wide;
    private string? _language;
    private ScrollViewer? _scroll;

    internal DiscographySection(DiscographyViewModel model, DiscographyPages pages, Control anchor)
    {
        _model = model;
        _pages = pages;
        _anchor = anchor;
        Name = "ArtistDiscography";
        Spacing = 8;
        var heading = Ui.Text(DiscographyText.Title, "Title2");
        AutomationProperties.SetHeadingLevel(heading, 2);
        AutomationProperties.SetLiveSetting(_completing, AutomationLiveSetting.Polite);
        _completing.Name = "DiscographyCompleting";
        _completing.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var title = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12 };
        title.Place(heading, 0);
        title.Place(_completing, 1);
        Children.AddRange([title, _head, _releases]);
        this.Role(FontScaleProperty, "Font.Scale");
        _progress.Tick += (_, _) =>
        {
            _progress.Stop();
            Ui.AtRest(_progress, () => _ = model.RefreshJobsAsync());
        };
        _presence.Tick += (_, _) =>
        {
            _presence.Stop();
            Ui.AtRest(_presence, () => _ = model.RefreshLocalAsync());
        };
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
            // The page that comes back has no layout yet and returns to its place by itself.
            if (property is null)
                Build();
            else if (property.Length == 0 || property == nameof(model.Selecting))
                Render();
        });
        anchor.AttachedToVisualTree += (_, _) => Attach();
        anchor.DetachedFromVisualTree += (_, _) => Detach();
        if (anchor.IsAttachedToVisualTree())
            Attach();
        Build();
    }

    private static readonly StyledProperty<double> FontScaleProperty = AvaloniaProperty.Register<DiscographySection, double>("FontScale", 1);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != FontScaleProperty || _wide == change.GetNewValue<double>() >= 1.5)
            return;
        // At a large font a card is a row with the cover at its side, as in the library.
        _wide = !_wide;
        _cards.Clear();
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
        if (_downloadMissing is { } missing && missing.IsEnabled != _model.HasMissingAlbums)
            KeepPlace(() => UpdateMissing(missing));
    }

    // The button holds its place while it is not known yet which albums there are and what the collection has.
    private void UpdateMissing(Button button)
    {
        button.IsEnabled = _model.HasMissingAlbums;
        button.IsVisible = button.IsEnabled || _model.LoadingPresence || _model.Loading;
    }

    // Something above the releases changes its height, or a release moves: the first release on the screen stays where the owner sees it.
    // A page that is not scrolled stays at its beginning.
    private void KeepPlace(Action change)
    {
        var seen = _scroll is null or { Offset.Y: <= 0 } ? [] : _cards.Values.Select(card => (Card: card, Top: TopOf(card)))
            .Where(place => place.Top is { } top && top + place.Card.Bounds.Height > 0 && top < _scroll.Bounds.Height)
            .OrderBy(place => place.Top < 0).ThenBy(place => place.Top).ToList();
        change();
        if (_scroll is not { } scroll || seen.Count == 0)
            return;
        scroll.UpdateLayout();
        foreach (var (card, before) in seen)
        {
            if (TopOf(card) is not { } now)
                continue;
            if (Math.Abs(now - before!.Value) > .5)
                scroll.Offset = scroll.Offset.WithY(Math.Max(0, scroll.Offset.Y + now - before.Value));
            return;
        }
    }

    private double? TopOf(ReleaseTile card) => _scroll is null || !card.IsAttachedToVisualTree() ? null : card.TranslatePoint(default, _scroll)?.Y;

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

    private void Render() => KeepPlace(Build);

    private void Build()
    {
        _head.Children.Clear();
        _downloadMissing = null;
        // The kept tiles and groups hold labels of the language they were made in.
        if (_language != CultureInfo.CurrentUICulture.Name)
        {
            _language = CultureInfo.CurrentUICulture.Name;
            _cards.Clear();
            _groups.Clear();
        }
        var shown = RenderHead();
        _head.IsVisible = _head.Children.Count > 0;
        RenderReleases(shown ? _model.Shown : []);
    }

    // Builds what stands above the releases. Returns whether the releases are shown under it.
    private bool RenderHead()
    {
        var waiting = _model.Loading;
        if (waiting && _model.Rows.Count == 0)
        {
            _head.Children.Add(new Skeleton { Name = "DiscographyLoading" });
            _head.Children.Add(new Skeleton());
        }

        // The mark stands beside the heading, so the releases do not move when it comes and goes.
        _completing.Text = DiscographyText.Completing;
        _completing.IsVisible = waiting && _model.Rows.Count > 0;

        if (_model.MissingPage)
        {
            _head.Children.Add(NetworkPageParts.Notice("BandcampPageMissing", Icons.CloudOff, OnlineSearchTexts.BandcampPageMissing,
                OnlineSearchTexts.BandcampPageMoved, OnlineSearchTexts.BackToSearch, () => _pages.Shell?.HandleBack()));
            return false;
        }
        if (_model.Failed)
        {
            var message = _model.Disabled ? Strings.Discography_SourceDisabled : _model.CatalogFailure is { } failure
                ? OnlineSearchTexts.BandcampFailure(failure) : Strings.Discography_NoNetwork;
            AddStatus(message, "DiscographyFailed", Retry());
        }
        if (_model.Catalog is not { } catalog)
            return false;
        // The releases of the sources stay under the button until the owner chooses the artist.
        if (catalog.Choices.Count > 0)
            _head.Children.Add(Ui.Button(Strings.Discography_ChooseArtist, () => ShowArtists(catalog.Choices), "secondary"));
        if (catalog.Releases.Count == 0)
        {
            if (catalog.Choices.Count > 0)
                return false;
            // Nothing in any catalog: MusicBrainz switched off and the services that did not answer are the reason, each with its action.
            var empty = Ui.Text(Strings.Discography_NoReleases, "Subhead");
            empty.Name = "DiscographyEmpty";
            _head.Children.Add(empty);
            if (catalog.MusicBrainzDisabled)
                AddMusicBrainzOff(DiscographyText.MusicBrainzOff);
            var unanswered = (catalog.MusicBrainzUnavailable ? [DiscographyText.MusicBrainz] : Array.Empty<string>())
                .Concat(catalog.FailedSources).ToList();
            if (unanswered.Count > 0)
                AddStatus(_model.Offline ? Strings.Discography_NoNetwork : DiscographyText.Unanswered(unanswered), "DiscographyEmptyReason", Retry());
            return false;
        }

        // One line above the buttons in every state of the page: the filters of MusicBrainz, or what the catalog without it is made of.
        if (!OneList(catalog))
            AddFilters();
        else if (catalog.Choices.Count == 0)
        {
            if (catalog.MusicBrainzDisabled)
                AddMusicBrainzOff(DiscographyText.MusicBrainzFallback(catalog, disabled: true));
            else if (catalog.MusicBrainzUnavailable)
                AddStatus(DiscographyText.MusicBrainzFallback(catalog, disabled: false), "DiscographyMusicBrainzUnavailable", Retry("DiscographyMusicBrainzRetry"));
            else if (catalog.YouTube)
                AddStatus(DiscographyText.CatalogLine(catalog), "DiscographyCatalog");
            // A catalog that did not answer is named: the page shows the part the others gave.
            foreach (var failed in catalog.Completing ? [] : catalog.FailedSources)
            {
                var partial = Ui.Paragraph(DiscographyText.PartialCatalog(failed), "Subhead");
                partial.Name = "DiscographyPartial";
                _head.Children.Add(partial);
            }
        }
        if (catalog.Total > catalog.Releases.Count)
        {
            var count = Loc.Format(Strings.Discography_Loaded, catalog.Releases.Count, catalog.Total);
            _head.Children.Add(catalog.Capped ? Ui.Text(count, "Subhead")
                : Ui.Button(count + " · " + DiscographyText.Retry, () => _ = _model.LoadAsync(), "text"));
        }

        var actions = new WrapPanel();
        if ((!OneList(catalog) || catalog.Completing && waiting) && !_model.Selecting)
        {
            _downloadMissing = Ui.Button(Strings.Discography_DownloadAllMissing, () => _ = _model.SelectAllAsync(true, true), "primary");
            UpdateMissing(_downloadMissing);
            actions.Children.Add(_downloadMissing);
        }
        if (_model.Selecting)
        {
            if (OneList(catalog))
                actions.Children.Add(Ui.Button(Strings.Discography_SelectAll, () => _ = _model.SelectAllAsync(false, false, _model.Shown), "secondary"));
            else
                actions.Children.Add(Ui.Button(Strings.Discography_SelectMissing, () => _ = _model.SelectAllAsync(false, true), "secondary"));
            actions.Children.Add(Ui.Button(Strings.Discography_Done, _model.ExitSelection, "secondary"));
        }
        else
            actions.Children.Add(Ui.Button(Strings.Discography_Select, _model.EnterSelection, "secondary"));
        _head.Children.Add(actions);
        return true;
    }

    // The catalogs of the sources do not tell the categories well enough for the filters: their releases are one list.
    private static bool OneList(ArtistCatalog catalog) => catalog.YouTube || catalog.Source == SourceIds.Bandcamp;

    private void RenderReleases(IReadOnlyList<DiscographyRow> shown)
    {
        var tiles = new Dictionary<string, ReleaseTile>();
        var groups = new List<Control>();
        if (shown.Count > 0 && _model.Catalog is { } catalog)
        {
            if (OneList(catalog))
            {
                var mixed = catalog.Releases.SelectMany(DiscographyText.SourcesOf).Distinct().Count() > 1;
                groups.Add(Group(ReleaseTypes.None, Strings.Discography_Releases, shown, _ => mixed));
            }
            else
            {
                foreach (var (type, label) in DiscographyText.Types)
                {
                    var rows = shown.Where(row => DiscographyText.Types.First(t => (t.Type & _model.Options.Types & row.Release.Category) != 0).Type == type).ToList();
                    // A release MusicBrainz does not know names the source it is from.
                    if (rows.Count > 0)
                        groups.Add(Group(type, label, rows, row => !row.Release.IsMusicBrainz));
                }
            }
        }

        _cards = tiles;
        _releases.SetChildren(groups);
        _releases.IsVisible = groups.Count > 0;
        ScheduleCovers();

        ReleaseGroup Group(ReleaseTypes type, string label, IReadOnlyList<DiscographyRow> rows, Func<DiscographyRow, bool> showSource)
        {
            if (!_groups.TryGetValue(type, out var group))
                _groups[type] = group = new ReleaseGroup(label, () => _ = _model.SelectAllAsync(false, false, _groups[type].Rows));
            group.Show(rows, _model.Selecting && type != ReleaseTypes.None, rows.Select(row => Tile(row, showSource(row))).ToList());
            return group;
        }

        // A release that came under another ID keeps its tile.
        ReleaseTile Tile(DiscographyRow row, bool showSource)
        {
            ReleaseTile? tile = null;
            foreach (var id in row.Release.AllIds)
                if (_cards.Remove(id, out tile))
                    break;
            tile ??= new ReleaseTile(this, row.Release.Id, _wide);
            tile.Show(row, showSource);
            tiles[row.Release.Id] = tile;
            return tile;
        }
    }

    // The releases of one category with their heading, or all of them.
    private sealed class ReleaseGroup : StackPanel
    {
        private readonly AdaptiveGridPanel _grid = new() { Name = "DiscographyReleases", ColumnSpacing = 16, RowSpacing = 16 };
        private readonly Button _selectAll;

        internal IReadOnlyList<DiscographyRow> Rows { get; private set; } = [];

        internal ReleaseGroup(string label, Action selectAll)
        {
            Spacing = 8;
            var heading = Ui.Text(label, "Headline");
            AutomationProperties.SetHeadingLevel(heading, 3);
            _selectAll = Ui.Button(Strings.Discography_SelectAllInSection, selectAll, "secondary");
            Children.AddRange([heading, _selectAll, _grid]);
        }

        internal void Show(IReadOnlyList<DiscographyRow> rows, bool selectable, IReadOnlyList<ReleaseTile> tiles)
        {
            Rows = rows;
            _selectAll.IsVisible = selectable;
            foreach (var tile in tiles)
                if (tile.Parent is Panel other && other != _grid)
                    other.Children.Remove(tile);
            _grid.SetChildren(tiles);
        }
    }

    // A line about the catalog, with what the owner can do about it at its end. It takes the same height with and without the button, so
    // the releases under it stay in their place when one line follows another.
    private void AddStatus(string text, string name, Button? action = null)
    {
        var line = Ui.Paragraph(text, "Subhead");
        line.Name = name;
        var row = new Grid { ColumnDefinitions = new("*,Auto"), MinHeight = 48 };
        row.Place(line, 0);
        if (action is not null)
            row.Place(action, 1);
        _head.Children.Add(row);
    }

    private Button Retry(string? name = null)
    {
        var retry = Ui.Button(DiscographyText.Retry, () => _ = _model.LoadAsync(), "text");
        if (name is not null)
            retry.Name = name;
        retry.IsEnabled = !_model.Loading;
        return retry;
    }

    // MusicBrainz switched off in «Внешние сервисы»: the line and «Включить», which switches it on and opens the discography again.
    private void AddMusicBrainzOff(string text)
    {
        var enable = Ui.Button(DiscographyText.EnableMusicBrainz, () => _ = _model.EnableMusicBrainzAsync(), "text");
        enable.Name = "DiscographyMusicBrainzEnable";
        AddStatus(text, "DiscographyMusicBrainzOff", enable);
    }

    // The order, the categories and the rest of the choices in one line that scrolls sideways.
    private void AddFilters()
    {
        var chips = new List<Control>
        {
            new ChoiceChip(Sorts.First(sort => sort.Set(_model.Options) == _model.Options).Label, ShowSort) { Name = "DiscographySort" },
        };
        foreach (var (type, label) in DiscographyText.Types)
        {
            var count = _model.Rows.Count(r => (r.Release.Category & type) != 0);
            if (count == 0)
                continue;
            var chip = new Chip($"{label} {count}", (_model.Options.Types & type) != 0) { Name = "DiscographyType." + type };
            chip.SelectionChanged += selected => _ = _model.SetOptionsAsync(_model.Options with { Types = _model.Options.Types ^ type });
            chips.Add(chip);
        }
        var unofficial = new Chip(Strings.Discography_Unofficial, _model.Options.IncludeUnofficial) { Name = "DiscographyUnofficial" };
        unofficial.SelectionChanged += selected => _ = _model.SetOptionsAsync(_model.Options with { IncludeUnofficial = selected }, reload: true);
        chips.Add(unofficial);
        chips.Add(Ui.Button(Strings.Discography_OtherArtist, () => _ = _model.LoadAsync(chooseAgain: true), "chip"));
        _filters.SetChips(chips);
        _head.Children.Add(_filters);
    }

    private static (string Label, Func<DiscographyOptions, DiscographyOptions> Set)[] Sorts =>
    [
        (Strings.Discography_NewestFirst, options => options with { ByName = false, OldestFirst = false }),
        (Strings.Discography_OldestFirst, options => options with { ByName = false, OldestFirst = true }),
        (Strings.Discography_ByName, options => options with { ByName = true, OldestFirst = false }),
    ];

    private void ShowSort()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var choices = new StackPanel();
        foreach (var (label, set) in Sorts)
            choices.Children.Add(Ui.SheetRow(label, () =>
            {
                host.TryCloseTop();
                _ = _model.SetOptionsAsync(set(_model.Options));
            }));
        host.Show(new BottomSheet(Ui.Text(Strings.Discography_Sort, "Title2"), choices, Ui.Button(Strings.Discography_Back, () => host.TryCloseTop(), "secondary")));
    }

    // A release on the shared card of an album, with its state on it and the actions of a failed download under it.
    private sealed class ReleaseTile : Grid
    {
        private readonly DiscographySection _section;
        private readonly AlbumCard _card = new("", "", DateTimeOffset.MinValue, TimeProvider.System);
        private readonly Button _retry;
        private readonly Button _wish;
        private readonly Button _missing;
        private readonly TextBlock _sources = Ui.Text("", "Caption", 2);
        private readonly TextBlock _check = Ui.Text(DiscographyText.Review, "Caption");
        private readonly TextBlock _mark = Ui.Text("", "Subhead", 3);
        private readonly CollectionMark _collectionMark = new();
        private readonly Grid _status = new() { ColumnDefinitions = new("Auto,*") };
        private readonly TextBlock _new = Ui.Text(Texts.FollowTexts.NewMark, "Caption", 1);
        private readonly TextBlock _selection = Ui.Text("", "Subhead", 2);
        private readonly AlbumProgressRing _progress = new();
        private readonly CoverPicture _cover;

        internal DiscographyRow Row { get; private set; } = null!;
        internal void KeepCoverDecoded(bool decode) => _cover.SetDecode(decode);

        internal ReleaseTile(DiscographySection section, string release, bool wide)
        {
            _section = section;
            _card.Name = "DiscographyRelease." + release;
            _cover = new CoverPicture(_card.Cover, 144, decode: false);
            _card.AddOverlay(_progress);
            _sources.Name = "DiscographySources";
            _check.Name = "DiscographyCheckEdition";
            _new.Name = "DiscographyNew";
            _new.Role(TextBlock.ForegroundProperty, "Accent");
            _mark.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            _status.Place(_collectionMark, 0);
            _status.Place(_mark, 1);
            foreach (var line in new Control[] { _sources, _check, _new, _status, _selection })
                _card.AddLine(line);
            if (wide)
                _card.UseLargeTypeRow();
            else
                _card.FillGridCell();
            _card.Click += (_, _) => _section.Open(Row);
            _retry = Ui.Button(Strings.Discography_TryAgain, () => { if (Row.Job is { } job) _ = _section._pages.RetryAsync(job); }, "text");
            _wish = Ui.Button(OnlineSearchTexts.AddToWishlist, () => { if (Row.Job is { } job) _ = _section._pages.WishAsync(job); }, "text");
            _missing = Ui.Button(Strings.Discography_DownloadMissing,
                () => { if (Row.Job is { } job) _ = _section._pages.RetryAsync(job, missingTracks: true); }, "text");
            // The cards of one line of the grid are equally high.
            RowDefinitions = new("*,Auto");
            this.Place(_card, 0);
            this.Place(new StackPanel { Children = { _retry, _wish, _missing } }, 0, 1);
        }

        internal void Show(DiscographyRow row, bool showSource)
        {
            var release = row.Release;
            _card.SetText(release.Title, string.Join(" · ", new[] { release.Artist, release.Date is { Length: >= 4 } date ? date[..4] : null }
                .Where(part => !string.IsNullOrEmpty(part))));
            _card.Cover.Fallback = ArtworkPlaceholders.ForAlbum(release.Artist ?? _section._model.Artist.Name, release.Title);
            // A release of several catalogs names every source; one that matches another catalog only without the note of its edition says
            // so and is not taken for one release.
            _sources.Text = DiscographyText.Sources(release);
            _sources.IsVisible = showSource;
            _check.IsVisible = release.CheckEdition;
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
            AutomationProperties.SetName(_card, string.Join(" · ", new[]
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

    internal sealed class CoverPicture
    {
        private readonly int _width;
        private string? _path;
        private int _version;
        private bool _decode;

        internal Artwork Art { get; }

        internal CoverPicture(double size) : this(new Artwork(size, 10) { MaxWidth = size, HorizontalAlignment = HorizontalAlignment.Center }, size)
        {
        }

        internal CoverPicture(Artwork art, double size, bool decode = true)
        {
            _width = (int)Math.Ceiling(size * 2);
            _decode = decode;
            Art = art;
            Art.AttachedToVisualTree += (_, _) => _ = LoadAsync();
            // A tile that only moves to another place on the page is back at once: its picture stays, so it does not blink.
            Art.DetachedFromVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (!Art.IsAttachedToVisualTree())
                    Clear();
            });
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
            if (!_decode || _path is not { } path || Art.Source is not null)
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
