using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Search;

/// <summary>
/// The root of «Поиск»: the field, the type chips and the results, or the recent lists and the genre tiles. Results do not appear
/// one by one; the keyboard rises only on a touch of the field or a repeated touch of the tab.
/// </summary>
public sealed partial class SearchView : Grid
{
    // Rows of a type-chip list that are kept around the visible ones.
    private const int WindowMargin = 12;

    private readonly SearchViewModel _model;
    private readonly RootHeader _header = new(ShellTexts.Search, "RootHeader");
    private readonly SearchField _field;
    private readonly ScrollViewer _scroll = new() { Name = "SearchScroll" };
    private readonly StackPanel _content = new() { Name = "SearchContent", Spacing = 20, Margin = new Thickness(0, 12, 0, 24) };
    private readonly Control _chipStrip;
    private readonly Chip[] _chips;
    private readonly List<Func<Control>> _items = [];
    private readonly Dictionary<int, Control> _realized = [];
    private readonly Border _topSpacer = new() { Name = "ListTop" };
    private readonly Border _bottomSpacer = new() { Name = "ListBottom" };
    private double _rowHeight;
    private UniformGrid? _genreGrid;
    private bool _dirty;
    private bool _quiet;
    private double _fontScale = 1;

    /// <summary>
    /// Creates the view.
    /// </summary>
    /// <param name="model">
    /// The root of «Поиск».
    /// </param>
    public SearchView(SearchViewModel model)
    {
        _model = model;
        Name = "Search";
        DataContext = model;
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*");

        // The header of the shell: a 48 dp row under the status bar (the insets are the shell's), with the slot for its status strip.
        this.Place(_header, 0, 0);

        _field = new SearchField(() => Run(model.ClearQueryAsync), () => Run(model.ListenAsync)) { CanListen = model.CanListen };
        Avalonia.Input.TextInput.TextInputOptions.SetReturnKeyType(_field.Box, Avalonia.Input.TextInput.TextInputReturnKeyType.Search);
        _field.TextEdited += text => Run(() => model.SetQueryAsync(text));
        _field.TextPasted += text => Run(() => model.SetQueryAsync(text, SearchInput.Pasted));
        _field.Submitted += () => Run(model.SubmitAsync);
        this.Place(_field, 0, 1);
        this.Place(CreateModeBar(), 0, 2);

        _chips =
        [
            new Chip(SearchTexts.ChipAll, true) { Name = "ChipAll" },
            new Chip(SearchTexts.ChipArtists) { Name = "ChipArtists" },
            new Chip(SearchTexts.ChipAlbums) { Name = "ChipAlbums" },
            new Chip(SearchTexts.ChipTracks) { Name = "ChipTracks" },
            new Chip(SearchTexts.ChipPlaylists) { Name = "ChipPlaylists" },
            new Chip(SearchTexts.ChipLyrics) { Name = "ChipLyrics" },
        ];
        for (var i = 0; i < _chips.Length; i++)
        {
            var chip = ChipKinds[i];
            _chips[i].SelectionChanged += _ =>
            {
                ShowChip(chip);
                Run(() => model.SelectChipAsync(chip));
            };
        }

        _chipStrip = new ChipStrip(_chips) { Name = "SearchChips", Margin = new Thickness(16, 8, 16, 0) };
        this.Place(_chipStrip, 0, 3);

        _scroll.Content = _content;
        ScrollIndicator.ShowWhileScrolling(_scroll);
        _scroll.ScrollChanged += OnScrolled;
        this.Place(_scroll, 0, 4);

        this.GetResourceObservable("Font.Scale").Subscribe(new ScaleObserver(this));
        ViewLifetime.Observe(this, model, OnModelChanged);
        ViewLifetime.While(this,
            () =>
            {
                model.FocusRequested += OnFocusRequested;
                model.ScrollToTopRequested += OnScrollToTop;
                model.QueryReplaced += _field.SetText;
            },
            () =>
            {
                model.FocusRequested -= OnFocusRequested;
                model.ScrollToTopRequested -= OnScrollToTop;
                model.QueryReplaced -= _field.SetText;
            });
        AttachedToVisualTree += (_, _) => Run(model.RefreshAsync);

        // The shell keeps the root of a tab attached while another tab is shown, only hidden: listening stops when any ancestor hides.
        var watchers = new List<IDisposable>();
        AttachedToVisualTree += (_, _) =>
        {
            foreach (var ancestor in this.GetVisualAncestors().OfType<Control>())
            {
                watchers.Add(ancestor.GetObservable(IsVisibleProperty).Subscribe(new VisibilityObserver(model)));
            }
        };
        DetachedFromVisualTree += (_, _) =>
        {
            foreach (var watcher in watchers)
            {
                watcher.Dispose();
            }

            watchers.Clear();
            model.CancelVoice();
        };
    }

    /// <summary>
    /// Gets the scroller of the screen.
    /// </summary>
    public ScrollViewer Scroller => _scroll;

    /// <summary>
    /// Gets the query field.
    /// </summary>
    public SearchField Field => _field;

    private void Run(Func<Task> work) => _ = Guard(work);

    private async Task Guard(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _model.Host.ShowMessage(Strings.LibActionFailed);
            Ui.Service<ILogger<SearchView>>()?.LogWarning(exception, "A search action failed.");
        }
    }

    private void OnFocusRequested(bool selectAll) => _field.Focus(selectAll);

    private void OnScrollToTop()
    {
        _quiet = true;
        _scroll.Offset = default;
        Dispatcher.UIThread.Post(() => _quiet = false, DispatcherPriority.Background);
    }

    private void OnScrolled(object? sender, ScrollChangedEventArgs e)
    {
        if (_quiet)
        {
            return;
        }

        _model.ScrollOffset = _scroll.Offset.Y;
        if (Math.Abs(e.OffsetDelta.Y) > 1 && _field.Box.IsFocused)
        {
            _model.Host.HideKeyboard();
        }

        UpdateWindow();
    }

    // The chips in their order; «Папки» has no chip (its full list opens by «Показать все»).
    private static readonly SearchChip[] ChipKinds =
        [SearchChip.All, SearchChip.Artists, SearchChip.Albums, SearchChip.Tracks, SearchChip.Playlists, SearchChip.Lyrics];

    private void ShowChip(SearchChip chip)
    {
        for (var i = 0; i < _chips.Length; i++)
        {
            _chips[i].SetSelected(ChipKinds[i] == chip);
        }
    }

    private void OnModelChanged(string? property)
    {
        // The field is written once, when the view appears; afterwards only by QueryReplaced. A write on every change of the model
        // would overwrite text the owner typed after the model last looked (the IME delivers key events while results update).
        if (property is null)
        {
            _field.SetText(_model.Query);
        }

        _field.SetListening(_model.IsListening);
        _field.CanListen = _model.CanListen;
        ShowChip(_model.Chip);
        ShowMode();
        _chipStrip.IsVisible = _model.InOnline
            ? _model.OnlineState is OnlineScreenState.Results or OnlineScreenState.FilteredOut
            : _model.State is not (SearchScreenState.Recent or SearchScreenState.Link);
        if (property is nameof(SearchViewModel.ScrollOffset))
        {
            return;
        }

        Invalidate();
    }

    // Several properties change together; the content is built once per batch of changes.
    private void Invalidate()
    {
        if (_dirty)
        {
            return;
        }

        _dirty = true;
        Dispatcher.UIThread.Post(() =>
        {
            _dirty = false;
            Rebuild();
        }, DispatcherPriority.Render);
    }

    private void Rebuild()
    {
        if (!_model.ShowSkeleton && _model.InOnline && _model.Link is null && _model.OnlineState == OnlineScreenState.Results && _onlineResultsShown)
        {
            UpdateOnlineInPlace();
            return;
        }

        _onlineResultsShown = false;
        _quiet = true;
        _items.Clear();
        _realized.Clear();
        _genreGrid = null;
        _content.Children.Clear();
        if (_model.ShowSkeleton)
        {
            for (var i = 0; i < 6; i++)
            {
                _content.Children.Add(new Skeleton { Margin = new Thickness(16, 0), MinHeight = 56 });
            }
        }
        else if (_model.InOnline)
        {
            BuildOnline();
        }
        else
        {
            switch (_model.State)
            {
                case SearchScreenState.Link when _model.Link is { } link:
                    var download = Ui.Button(DownloadTexts.DownloadByLink(link.Source), () => Run(() => _model.DownloadLinkAsync(link)), "primary");
                    download.Name = "DownloadLink";
                    _content.Children.Add(download);
                    break;
                case SearchScreenState.Recent:
                    BuildRecent();
                    break;
                case SearchScreenState.Results:
                    BuildResults(_model.Results!);
                    break;
                case SearchScreenState.IndexingEmpty when _model.Chip == SearchChip.Lyrics:
                    // The lyrics are still being indexed after the update: that is not «Ничего не найдено».
                    _content.Children.Add(new EmptyState(Icons.Lyrics, SearchTexts.LyricsIndexing, string.Empty) { Name = "SearchLyricsIndexing", Margin = new Thickness(24, 40) });
                    break;
                case SearchScreenState.IndexingEmpty:
                    BuildIndexing();
                    break;
                case SearchScreenState.NothingFound when _model.Chip == SearchChip.Lyrics:
                    _content.Children.Add(State(Icons.Lyrics, SearchTexts.NoLyricsFound, string.Empty,
                        SearchTexts.FindInNetwork(_model.Results?.Query.Trim() ?? _model.Query.Trim()), new RelayCommand(() => _model.FindInNetwork()), "SearchNoLyrics"));
                    break;
                case SearchScreenState.NothingFound:
                    _content.Children.Add(WithNetworkButton(State(Icons.Search, SearchTexts.NothingFound(_model.Results?.Query.Trim() ?? _model.Query.Trim()),
                        SearchTexts.NothingFoundHint, SearchTexts.ClearQuery, new RelayCommand(() => Run(_model.ClearQueryAsync)), "SearchNothingFound")));
                    break;
                case SearchScreenState.CollectionEmpty:
                    _content.Children.Add(WithNetworkButton(State(Icons.LibraryMusic, SearchTexts.CollectionEmptyTitle, SearchTexts.CollectionEmptyText,
                        SearchTexts.AddFiles, new RelayCommand(() => _model.AddFiles()), "SearchCollectionEmpty")));
                    break;
                case SearchScreenState.Error:
                    _content.Children.Add(State(Icons.Error, SearchTexts.ErrorTitle, SearchTexts.ErrorText,
                        SearchTexts.Retry, new RelayCommand(() => Run(_model.RetryAsync)), "SearchError"));
                    break;
            }
        }

        BuildWindow();
        var offset = _model.InOnline ? _model.OnlineState == OnlineScreenState.Results ? _model.ScrollOffset : 0
            : _model.State == SearchScreenState.Results || _model.State == SearchScreenState.Recent ? _model.ScrollOffset : 0;
        Dispatcher.UIThread.Post(() =>
        {
            _scroll.Offset = new Vector(0, offset);
            UpdateWindow();
            Dispatcher.UIThread.Post(() => _quiet = false, DispatcherPriority.Background);
        }, DispatcherPriority.Loaded);
    }

    // «Найти „…“ в сети» under an empty result of the collection: the owner's explicit step to the network.
    private Control WithNetworkButton(Control state)
    {
        var query = (_model.Results?.Query ?? _model.Query).Trim();
        if (state is Panel panel && _model.OnlineAvailable && query.Length > 0)
        {
            var find = Ui.Button(OnlineSearchTexts.FindInNetwork(query), () => Run(_model.FindInNetworkAsync), "primary");
            find.Name = "FindInNetwork";
            find.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetName(find, OnlineSearchTexts.FindInNetwork(query));
            panel.Children.Add(find);
        }

        return state;
    }

    private static Control State(string glyph, string title, string text, string action, System.Windows.Input.ICommand command, string name)
    {
        var state = new EmptyState(glyph, title, text, action, command) { Name = name, Margin = new Thickness(24, 40) };
        foreach (var button in state.Children.OfType<Button>())
        {
            button.HorizontalAlignment = HorizontalAlignment.Center;
            if (button.Content is string label)
            {
                AutomationProperties.SetName(button, label);
            }
        }

        return state;
    }

    private void BuildIndexing()
    {
        // Nothing can be done about it, so the state has no button (an unlabeled one would be a dead stop for TalkBack).
        var state = new EmptyState(Icons.Search, SearchTexts.IndexingTitle, SearchTexts.IndexingText) { Name = "SearchIndexing", Margin = new Thickness(24, 40) };
        if (_model.IndexProgress is >= 0 and <= 1)
        {
            state.Children.Add(new ProgressBar { Minimum = 0, Maximum = 1, Value = _model.IndexProgress, Margin = new Thickness(0, 8) });
        }

        _content.Children.Add(state);
    }

    private Control Heading(string text, string? more = null, Action? showAll = null)
    {
        var row = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new Thickness(16, 0) };
        var title = Ui.Text(text, "Title2");
        AutomationProperties.SetHeadingLevel(title, 2);
        row.Place(title, 0);
        if (showAll is not null)
        {
            var button = Ui.Button(SearchTexts.ShowAll, showAll, "chip");
            AutomationProperties.SetName(button, SearchTexts.ShowAllName(more ?? text));
            row.Place(button, 1);
        }

        return row;
    }

    // Results

    private void BuildResults(SearchResults results)
    {
        if (results.IndexBuilding)
        {
            var notice = Ui.Text(SearchTexts.IndexingPartial, "Subhead", 2);
            notice.Name = "SearchPartial";
            notice.Margin = new Thickness(16, 0);
            _content.Children.Add(notice);
        }

        if (results.Chip != SearchChip.All)
        {
            BuildChipList(results);
            return;
        }

        if (results.Best is { } best)
        {
            _content.Children.Add(Section(SearchTexts.BestResult, null, null, BestCard(best)));
        }

        if (results.Artists.Count > 0)
        {
            _content.Children.Add(Section(SearchTexts.ChipArtists, results.MoreArtists, SearchChip.Artists, [.. results.Artists.Select(ArtistRow)]));
        }

        if (results.Albums.Count > 0)
        {
            _content.Children.Add(AlbumShelf(results));
        }

        if (results.Tracks.Count > 0)
        {
            _content.Children.Add(Section(SearchTexts.ChipTracks, results.MoreTracks, SearchChip.Tracks, [.. results.Tracks.Select(t => TrackRow(t, results.Tracks))]));
        }

        if (results.Playlists.Count > 0)
        {
            _content.Children.Add(Section(SearchTexts.ChipPlaylists, results.MorePlaylists, SearchChip.Playlists, [.. results.Playlists.Select(PlaylistRow)]));
        }

        if (results.Lyrics.Count > 0)
        {
            _content.Children.Add(Section(SearchTexts.InLyrics, results.MoreLyrics, SearchChip.Lyrics, [.. results.Lyrics.Select(LyricsRow)]));
        }
        else if (results.IndexBuilding)
        {
            // Lyrics that are not indexed yet cannot be found: the section says so instead of being absent.
            var building = Ui.Text(SearchTexts.LyricsIndexing, "Subhead", 2);
            building.Name = "LyricsIndexing";
            building.Margin = new Thickness(16, 0);
            _content.Children.Add(Section(SearchTexts.InLyrics, false, null, building));
        }

        if (results.Folders.Count > 0)
        {
            var folders = results.Folders.Select(FolderRow).ToArray();
            _content.Children.Add(Section(SearchTexts.Folders, results.MoreFolders, SearchChip.Folders, folders));
        }
    }

    private void BuildChipList(SearchResults results)
    {
        switch (results.Chip)
        {
            case SearchChip.Artists:
                _items.AddRange(results.Artists.Select(item => (Func<Control>)(() => ArtistRow(item))));
                break;
            case SearchChip.Albums:
                _items.AddRange(results.Albums.Select(item => (Func<Control>)(() => AlbumRow(item))));
                break;
            case SearchChip.Tracks:
                _items.AddRange(results.Tracks.Select(item => (Func<Control>)(() => TrackRow(item, results.Tracks))));
                break;
            case SearchChip.Folders:
                _items.AddRange(results.Folders.Select(item => (Func<Control>)(() => FolderRow(item))));
                break;
            case SearchChip.Lyrics:
                _items.AddRange(results.Lyrics.Select(item => (Func<Control>)(() => LyricsRow(item))));
                break;
            default:
                _items.AddRange(results.Playlists.Select(item => (Func<Control>)(() => PlaylistRow(item))));
                break;
        }
    }

    // A long list is realised around the visible rows only; two spacers keep the height of the whole list, so the scroll position
    // survives a rebuild, a return from another page and the loading of the next page, and rows far away release their covers.
    private void BuildWindow()
    {
        if (_items.Count == 0)
        {
            return;
        }

        if (_rowHeight <= 0)
        {
            _rowHeight = Math.Max(56, 64 * _fontScale);
        }

        _content.Children.Add(_topSpacer);
        _content.Children.Add(_bottomSpacer);
        _content.Spacing = 0;
        UpdateWindow();
    }

    private void UpdateWindow()
    {
        if (_items.Count == 0 || _topSpacer.Parent is null)
        {
            return;
        }

        var viewport = _scroll.Viewport.Height > 0 ? _scroll.Viewport.Height : 800;
        var start = _topSpacer.Bounds.Top;
        if (_realized.Count > 0)
        {
            var measured = _realized.Values.Min(c => c.Bounds.Height);
            if (measured > 1)
            {
                _rowHeight = measured;
            }
        }

        var first = Math.Max(0, (int)((_scroll.Offset.Y - start) / _rowHeight) - WindowMargin);
        var last = Math.Min(_items.Count - 1, (int)((_scroll.Offset.Y + viewport - start) / _rowHeight) + WindowMargin);
        if (first > last)
        {
            first = Math.Max(0, last - 2 * WindowMargin);
        }

        foreach (var index in _realized.Keys.Where(i => i < first || i > last).ToList())
        {
            _content.Children.Remove(_realized[index]);
            _realized.Remove(index);
        }

        for (var index = first; index <= last; index++)
        {
            if (!_realized.ContainsKey(index))
            {
                var row = _items[index]();
                _realized[index] = row;
                _content.Children.Insert(_content.Children.IndexOf(_bottomSpacer), row);
            }
        }

        // Rows are kept in the order of the list.
        var ordered = _realized.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToList();
        var at = _content.Children.IndexOf(_topSpacer) + 1;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (!ReferenceEquals(_content.Children[at + i], ordered[i]))
            {
                _content.Children.Remove(ordered[i]);
                _content.Children.Insert(at + i, ordered[i]);
            }
        }

        _topSpacer.Height = first * _rowHeight;
        _bottomSpacer.Height = Math.Max(0, (_items.Count - 1 - last) * _rowHeight);
        if (last >= _items.Count - WindowMargin && _model.Results is { } results && SearchViewModel.HasMore(results))
        {
            Run(_model.LoadMoreAsync);
        }
    }

    private StackPanel Section(string title, bool more, SearchChip? chip, params Control[] rows) =>
        Section(title, more ? title : null, chip, rows);

    private StackPanel Section(string title, string? more, SearchChip? chip, params Control[] rows)
    {
        var section = new StackPanel { Spacing = 4, Name = "Section" + title };
        section.Children.Add(Heading(title, more, more is not null && chip is { } target ? () => Run(() => _model.SelectChipAsync(target)) : null));
        section.Children.AddRange(rows);
        return section;
    }

    private Control BestCard(SearchBest best)
    {
        var (title, subtitle, phrase, cover, round) = best.Item switch
        {
            SearchArtist a => (a.Name, SearchTexts.ArtistLine(a.Albums, a.Tracks), SearchTexts.SpeakArtist(a.Name), (string?)null, true),
            SearchAlbum a => (a.Title, SearchTexts.AlbumLine(a.Artist, a.Date), SearchTexts.SpeakAlbum(a.Title, a.Artist), a.Cover, false),
            SearchTrack t => (t.Title, t.Artist, SearchTexts.SpeakTrack(t.Title, t.Artist, TimeSpan.FromMilliseconds(t.DurationMs), t.IsMissing ? Strings.FileMissing : null), t.Cover, false),
            SearchPlaylist p => (p.Name, RuTracks(p.Tracks), SearchTexts.SpeakPlaylist(p.Name, p.Tracks), p.CoverPath, false),
            SearchFolder f => (f.Name, RuTracks(f.Tracks), SearchTexts.SpeakFolder(f.Name, f.Tracks), (string?)null, false),
            _ => ("", "", "", null, false),
        };
        var fallback = best.Item switch
        {
            SearchArtist => PlaceholderArt.Artist,
            SearchAlbum a => ArtworkPlaceholders.ForRelease(a.Id),
            SearchTrack t => ArtworkPlaceholders.ForTrack(t.Id, t.ReleaseId),
            SearchPlaylist => PlaceholderArt.Playlist,
            _ => (PlaceholderArt?)null,
        };
        var art = Picture(title, cover, 72, round ? 36 : 12, fallback);
        if (best.Item is SearchPlaylist { CoverPath: null } list)
        {
            LoadPlaylistArt(art, list.Id, 160);
        }

        var texts = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { Ui.Text(title, "Title2", 2), Ui.Text(subtitle, "Subhead", 2) },
        };
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 16, Margin = new Thickness(12), IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(face, AccessibilityView.Raw);
        face.Place(art, 0);
        face.Place(texts, 1);
        var open = new MediaCard(SearchTexts.BestResult + ". " + phrase) { Name = "BestResult", CornerRadius = new(16) };
        open.Click += (_, _) => Run(() => best.Item is SearchTrack t ? _model.PlayTrackAsync(t, [t]) : _model.OpenAsync(best.Kind, best.Item));
        var play = new Button { Name = "BestPlay", Content = SearchTexts.Play, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        play.Classes.Add("primary");
        AutomationProperties.SetName(play, SearchTexts.Play + ": " + title);
        play.Click += (_, _) => Run(_model.PlayBestAsync);
        var card = new Border { CornerRadius = new CornerRadius(16), Margin = new Thickness(16, 0), Child = new Grid { ColumnDefinitions = new("*,Auto"), Children = { open, face, play } } };
        Grid.SetColumnSpan(open, 2);
        Grid.SetColumn(play, 1);
        card.Role(Border.BackgroundProperty, "Surface1");
        return card;
    }

    private static string RuTracks(int count) => Core.Text.RuPlural.Track.Count(count);

    private Control ArtistRow(SearchArtist artist) =>
        ObjectRow(artist.Name, SearchTexts.ArtistLine(artist.Albums, artist.Tracks), SearchTexts.SpeakArtist(artist.Name), null, true,
            () => Run(() => _model.OpenAsync(SearchKind.Artist, artist)), fallback: PlaceholderArt.Artist);

    private Control AlbumRow(SearchAlbum album) =>
        ObjectRow(album.Title, SearchTexts.AlbumLine(album.Artist, album.Date), SearchTexts.SpeakAlbum(album.Title, album.Artist), album.Cover, false,
            () => Run(() => _model.OpenAsync(SearchKind.Album, album)), fallback: ArtworkPlaceholders.ForRelease(album.Id));

    private Control PlaylistRow(SearchPlaylist playlist) =>
        ObjectRow(playlist.Name, RuTracks(playlist.Tracks), SearchTexts.SpeakPlaylist(playlist.Name, playlist.Tracks), playlist.CoverPath, false,
            () => Run(() => _model.OpenAsync(SearchKind.Playlist, playlist)), fallback: PlaceholderArt.Playlist,
            playlistId: playlist.CoverPath is null ? playlist.Id : null);

    private Control FolderRow(SearchFolder folder) =>
        ObjectRow(folder.Name, RuTracks(folder.Tracks), SearchTexts.SpeakFolder(folder.Name, folder.Tracks), null, false,
            () => Run(() => _model.OpenAsync(SearchKind.Folder, folder)), Icons.Folder);

    private Control ObjectRow(string title, string subtitle, string phrase, string? cover, bool round, Action open, string? glyph = null,
        string? networkCover = null, string? badge = null, PlaceholderArt? fallback = null, long? playlistId = null)
    {
        var art = Picture(title, cover, round ? 56 : 48, round ? 28 : 8, fallback, glyph);
        if (playlistId is { } id)
        {
            LoadPlaylistArt(art, id, 160);
        }

        if (networkCover is not null)
        {
            LoadNetworkCover(art, networkCover, round ? 56 : 48, image => art.Source = image, trimPadding: round);
        }

        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(16, 4) };
        face.Place(art, 0);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Text(title, "Headline", 2), Ui.Text(subtitle, "Subhead", 2) } };
        if (badge is not null)
            labels.Children.Add(AlbumCard.SourceBadge(badge));
        face.Place(labels, 1);
        var button = new ObjectButton(phrase) { Content = face, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 56 };
        button.Click += (_, _) => open();
        return button;
    }

    private Artwork Picture(string title, string? cover, double size, double radius, PlaceholderArt? fallback, string? glyph = null)
    {
        var art = new Artwork(size, radius) { HorizontalAlignment = HorizontalAlignment.Center, Fallback = fallback };
        if (fallback is null && glyph is not null)
        {
            art.Placeholder.Text = glyph;
        }

        if (cover is not null)
        {
            LoadCover(art, cover, size > 104 ? 480 : 160, image => art.Source = image);
        }

        return art;
    }

    private Control AlbumShelf(SearchResults results)
    {
        var cards = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(16, 0) };
        foreach (var album in results.Albums)
        {
            var item = album;
            var card = new AlbumCard(item.Title, SearchTexts.AlbumLine(item.Artist, item.Date), DateTimeOffset.MinValue, TimeProvider.System);
            card.Cover.Fallback = ArtworkPlaceholders.ForRelease(item.Id);
            AutomationProperties.SetName(card, SearchTexts.SpeakAlbum(item.Title, item.Artist));
            if (item.Cover is not null)
            {
                LoadCover(card, item.Cover, 160, image => card.Cover.Source = image);
            }

            card.Click += (_, _) => Run(() => _model.OpenAsync(SearchKind.Album, item));
            card.MenuRequested += () => _model.Host.ShowAlbumMenu(item.Id);
            cards.Children.Add(card);
        }

        var shelf = new ScrollViewer
        {
            Name = "AlbumShelf",
            Content = cards,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var section = new StackPanel { Spacing = 12, Name = "Section" + SearchTexts.ChipAlbums };
        section.Children.Add(Heading(SearchTexts.ChipAlbums, results.MoreAlbums ? SearchTexts.ChipAlbums : null,
            results.MoreAlbums ? () => Run(() => _model.SelectChipAsync(SearchChip.Albums)) : null));
        section.Children.Add(shelf);
        return section;
    }

    private Control TrackRow(SearchTrack track, IReadOnlyList<SearchTrack> shown)
    {
        var row = new TrackRow
        {
            Model = new TrackRowModel(track.Title, track.Artist, track.Album, TimeSpan.FromMilliseconds(track.DurationMs),
                RowVariant.Library, UnavailableReason: track.IsMissing ? Strings.FileMissing : null),
        };
        if (Ui.Service<ISystemGestureInsets>() is { } insets)
        {
            row.Exclusion = new SystemGestureExclusion(insets, () => (Bounds.Width, Bounds.Height));
        }

        row.ArtworkFallback = ArtworkPlaceholders.ForTrack(track.Id, track.ReleaseId);
        if (track.Cover is not null)
        {
            LoadCover(row, track.Cover, 160, image => row.ArtworkSource = image);
        }

        row.PlayRequested += () => Run(() => _model.PlayTrackAsync(track, shown));
        row.MenuRequested += () => _model.ShowTrackMenu(track);
        row.QueueAtEndRequested += () => Run(() => _model.AddToEndAsync(track));
        return row;
    }

    /// <summary>
    /// A result of «В текстах»: the cover, the title, the artist and the found line with the match marked by weight and colour.
    /// A touch opens the lyrics at that line; «Играть с этой строки» is a button of its own, next in the focus order. A track
    /// whose file is missing is grey with «Файл не найден», does not play, and a touch shows its menu («Найти файл», «Убрать»).
    /// </summary>
    private Control LyricsRow(SearchLyricsHit hit)
    {
        var track = hit.Track;
        var missing = track.IsMissing ? Strings.FileMissing : null;
        var art = Picture(track.Title, track.Cover, 48, 8, ArtworkPlaceholders.ForTrack(track.Id, track.ReleaseId));
        var line = new TextBlock { Name = "LyricsHitLine", TextWrapping = TextWrapping.Wrap };
        line.Classes.Add("TextBody");
        var at = 0;
        foreach (var range in hit.Matches.OrderBy(r => r.Start))
        {
            if (range.Start < at || range.Start + range.Length > hit.Line.Length)
            {
                continue;
            }

            line.Inlines!.Add(new Avalonia.Controls.Documents.Run(hit.Line[at..range.Start]));
            var match = new Avalonia.Controls.Documents.Run(hit.Line.Substring(range.Start, range.Length)) { FontWeight = FontWeight.Bold };
            match.Bind(Avalonia.Controls.Documents.TextElement.ForegroundProperty, this.GetResourceObservable("Accent"));
            line.Inlines.Add(match);
            at = range.Start + range.Length;
        }

        line.Inlines!.Add(new Avalonia.Controls.Documents.Run(hit.Line[at..]));
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Ui.Text(track.Title, "Headline", 2), Ui.Text(missing ?? track.Artist, "Subhead", 2), line } };
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(16, 6, 4, 6) };
        face.Place(art, 0);
        face.Place(texts, 1);
        var open = new ObjectButton(SearchTexts.SpeakLyricsHit(track.Title, track.Artist, hit.Line, missing))
        {
            Name = "LyricsHit" + track.Id,
            Content = face,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            MinHeight = 64,
            Opacity = missing is null ? 1 : .5,
        };
        open.Click += (_, _) => Run(() => _model.OpenLyricsAsync(hit));
        open.MenuRequested += () => _model.ShowTrackMenu(track);
        var play = Ui.IconButton(Icons.PlayArrow, SearchTexts.SpeakPlayFromLine(track.Title), () => Run(() => _model.PlayFromLineAsync(hit)));
        play.Name = "PlayFromLine" + track.Id;
        play.MinWidth = play.MinHeight = 48;
        play.VerticalAlignment = VerticalAlignment.Center;
        play.Margin = new Thickness(0, 0, 8, 0);
        play.IsEnabled = missing is null;
        ToolTip.SetTip(play, SearchTexts.PlayFromLine);
        var row = new Grid { ColumnDefinitions = new("*,Auto"), Children = { open, play } };
        Grid.SetColumn(play, 1);
        return row;
    }

    // Covers load while the row is on screen and are released when it leaves.
    private void LoadCover(Control visual, string cover, int size, Action<Bitmap?> set) =>
        LoadArt(visual, () => Path.IsPathRooted(cover)
            ? Task.Run(() => File.Exists(cover) ? new Bitmap(cover) : null)
            : _model.Host.LoadCoverAsync(cover, size), set);

    // A playlist without its own cover: the mosaic or the cover of its tracks, as in the library; the playlist picture without them.
    private void LoadPlaylistArt(Artwork art, long playlistId, int size) =>
        LoadArt(art, () => _model.Host.LoadPlaylistArtAsync(playlistId, size), image => art.Source = image);

    private void LoadArt(Control visual, Func<Task<Bitmap?>> read, Action<Bitmap?> set)
    {
        Bitmap? bitmap = null;
        var version = 0;

        async Task Load()
        {
            var current = ++version;
            var image = await read();
            if (current != version)
            {
                image?.Dispose();
                return;
            }

            bitmap = image;
            set(image);
        }

        visual.AttachedToVisualTree += (_, _) => Run(Load);
        visual.DetachedFromVisualTree += (_, _) =>
        {
            version++;
            set(null);
            bitmap?.Dispose();
            bitmap = null;
        };
    }

    // The empty query

    private void BuildRecent()
    {
        if (_model.RecentQueries.Count > 0)
        {
            var section = new StackPanel { Name = "RecentQueries", Spacing = 0 };
            section.Children.Add(Heading(SearchTexts.RecentQueries));
            foreach (var recent in _model.RecentQueries)
            {
                section.Children.Add(RecentQueryRow(recent));
            }

            _content.Children.Add(section);
        }

        if (_model.RecentObjects.Count > 0)
        {
            var section = new StackPanel { Name = "RecentObjects", Spacing = 0 };
            section.Children.Add(Heading(SearchTexts.RecentObjects));
            foreach (var item in _model.RecentObjects)
            {
                var recent = item;
                var phrase = recent.Kind switch
                {
                    SearchKind.Artist => SearchTexts.SpeakArtist(recent.Title),
                    SearchKind.Album => SearchTexts.SpeakAlbum(recent.Title, recent.Subtitle),
                    SearchKind.Playlist => SearchTexts.SpeakPlaylist(recent.Title, 0).Split(',')[0],
                    _ => "Папка " + recent.Title,
                };
                var fallback = recent.Kind switch
                {
                    SearchKind.Artist => PlaceholderArt.Artist,
                    SearchKind.Album => ArtworkPlaceholders.ForRelease(recent.Id),
                    SearchKind.Playlist => PlaceholderArt.Playlist,
                    _ => (PlaceholderArt?)null,
                };
                section.Children.Add(ObjectRow(recent.Title, recent.Subtitle, phrase, recent.Cover, recent.Kind == SearchKind.Artist,
                    () => Run(() => _model.OpenRecentAsync(recent)), recent.Kind == SearchKind.Folder ? Icons.Folder : recent.Kind == SearchKind.Playlist ? Icons.PlaylistPlay : null,
                    fallback: fallback, playlistId: recent is { Kind: SearchKind.Playlist, Cover: null } ? recent.Id : null));
            }

            _content.Children.Add(section);
        }

        if (_model.Genres.Count > 0)
        {
            var section = new StackPanel { Name = "Genres", Spacing = 12 };
            section.Children.Add(Heading(SearchTexts.Genres));
            _genreGrid = new UniformGrid { Name = "GenreTiles", Columns = _fontScale >= 1.5 ? 1 : 2, Margin = new Thickness(12, 0) };
            foreach (var genre in _model.Genres)
            {
                _genreGrid.Children.Add(GenreTile(genre));
            }

            section.Children.Add(_genreGrid);
            _content.Children.Add(section);
        }

        if (_model.RecentQueries.Count > 0 || _model.RecentObjects.Count > 0)
        {
            var clear = Ui.Button(SearchTexts.ClearHistory, () => Run(_model.ClearHistoryAsync), "secondary");
            clear.Name = "ClearHistory";
            clear.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetName(clear, SearchTexts.ClearHistory);
            _content.Children.Add(clear);
        }
    }

    private Control RecentQueryRow(RecentQuery recent)
    {
        var line = new Grid { ColumnDefinitions = new("*,Auto"), MinHeight = 48 };
        var face = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(16, 0),
            IsHitTestVisible = false,
            Children = { new PmIcon { Text = Icons.Restore }, Ui.Text(recent.Query, "Body") },
        };
        var button = new ObjectButton(recent.Query);
        AutomationProperties.SetAccessibilityView(face, AccessibilityView.Raw);
        button.Click += (_, _) => Run(() => _model.UseRecentAsync(recent));
        line.Place(button, 0);
        Grid.SetColumnSpan(button, 2);
        line.Place(face, 0);
        line.Place(Ui.IconButton(Icons.Close, SearchTexts.RemoveQuery(recent.Query), () => Run(() => _model.RemoveRecentAsync(recent))), 1);
        return line;
    }

    private Control GenreTile(SearchGenre genre)
    {
        var background = new Border { CornerRadius = new CornerRadius(16), MinHeight = 80 };
        background.Role(Border.BackgroundProperty, "Surface2");
        var texts = new StackPanel
        {
            Margin = new Thickness(16, 12),
            VerticalAlignment = VerticalAlignment.Bottom,
            Children = { Ui.Text(genre.Name, "Headline", 2), Ui.Text(RuTracks(genre.Tracks), "Subhead") },
        };
        var tile = new MediaCard(SearchTexts.SpeakGenre(genre.Name, genre.Tracks))
        {
            Name = "Genre" + genre.Name,
            Margin = new Thickness(4),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new(16),
            Content = new Grid { Children = { background, texts } },
        };
        tile.Click += (_, _) => _model.OpenGenre(genre);
        if (genre.Covers.Count > 0)
        {
            _ = TintAsync(background, genre);
        }

        return tile;
    }

    // A gradient from the covers of the genre: the average colour of each cover, darkened towards the bottom for the text.
    private async Task TintAsync(Border background, SearchGenre genre)
    {
        try
        {
            var colors = new List<Color>();
            foreach (var hash in genre.Covers.Take(2))
            {
                if (await _model.Host.LoadCoverAsync(hash, 64) is { } bitmap)
                {
                    colors.Add(Average(bitmap));
                    bitmap.Dispose();
                }
            }

            if (colors.Count == 0)
            {
                return;
            }

            var brush = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative) };
            brush.GradientStops.Add(new GradientStop(colors[0], 0));
            brush.GradientStops.Add(new GradientStop(Darken(colors[^1]), 1));
            background.Background = brush;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
        {
            // The tile keeps its plain surface.
        }
    }

    private static Color Darken(Color color) => Color.FromRgb((byte)(color.R * 0.45), (byte)(color.G * 0.45), (byte)(color.B * 0.45));

    private static Color Average(Bitmap bitmap)
    {
        var width = bitmap.PixelSize.Width;
        var height = bitmap.PixelSize.Height;
        var stride = width * 4;
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(stride * height);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, width, height), buffer, stride * height, stride);
            long r = 0, g = 0, b = 0, n = 0;
            var bytes = new byte[stride * height];
            System.Runtime.InteropServices.Marshal.Copy(buffer, bytes, 0, bytes.Length);
            for (var y = 0; y < height; y += 4)
            {
                for (var x = 0; x < width; x += 4)
                {
                    var i = y * stride + x * 4;
                    b += bytes[i];
                    g += bytes[i + 1];
                    r += bytes[i + 2];
                    n++;
                }
            }

            return n == 0 ? Colors.Gray : Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n));
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }
    }

    private sealed class VisibilityObserver(SearchViewModel model) : IObserver<bool>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(bool visible)
        {
            if (!visible)
            {
                model.CancelVoice();
            }
        }
    }

    private sealed class ObjectButton(string name) : MediaCard(name, false);

    private sealed class ScaleObserver(SearchView view) : IObserver<object?>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(object? value)
        {
            view._fontScale = value is double scale ? scale : 1;
            if (view._genreGrid is { } grid)
            {
                grid.Columns = view._fontScale >= 1.5 ? 1 : 2;
            }
        }
    }
}
