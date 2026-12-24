using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Reactive;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using ResultFilter = PocketMusic.Core.Search.Online.ResultFilter;

namespace PocketMusic.Search;

/// <summary>
/// The root of «Поиск»: the field, the type chips and the results, or the recent lists and the genre tiles. Results do not appear
/// one by one; the keyboard rises only on a touch of the field or a repeated touch of the tab.
/// </summary>
public sealed partial class SearchView : Grid
{
    private readonly SearchViewModel _model;
    private readonly RootHeader _header = new(ShellTexts.Search, "RootHeader");
    private readonly SearchField _field;
    private readonly ScrollViewer _scroll = new() { Name = "SearchScroll", ClipToBounds = true };
    private readonly StackPanel _content = new() { Name = "SearchContent", Spacing = 20 };
    private readonly Border _sourceStatus = new();
    private readonly Control _chipStrip;
    private readonly Chip[] _chips;
    private WindowedRows? _collectionRows;
    private SearchResults? _shownCollection;
    private UniformGrid? _genreGrid;
    private bool _dirty, _late;
    private (bool, string, SearchChip, ResultFilter, OnlineScreenState, bool) _shownSearch;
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
        RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*");

        // The header of the shell: a 48 dp row under the status bar (the insets are the shell's), with the slot for its status strip.
        this.Place(_header, 0, 0);

        _field = new SearchField(() => Run(model.ClearQueryAsync), () => Run(model.ListenAsync)) { CanListen = model.CanListen };
        _field.TextEdited += text => Run(() => model.SetQueryAsync(text));
        _field.TextPasted += text => Run(() => model.SetQueryAsync(text, SearchInput.Pasted));
        _field.Submitted += () => Run(model.SubmitAsync);
        this.Place(WideLayout.Limit(_field), 0, 1);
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
        this.Place(_sourceStatus, 0, 4);

        _content.Role(MarginProperty, "Search.ContentMargin");
        _scroll.Content = _content;
        _scroll.ScrollChanged += OnScrolled;
        this.Place(_scroll, 0, 5);

        this.GetResourceObservable("Font.Scale").Subscribe(new ScaleObserver(this));
        ViewLifetime.Observe(this, model, OnModelChanged);
        ViewLifetime.While(this,
            () =>
            {
                model.FocusRequested += OnFocusRequested;
                model.ScrollToTopRequested += OnScrollToTop;
                model.QueryReplaced += _field.SetText;
                model.ReadAnchor = ReadOnlineAnchor;
            },
            () =>
            {
                model.FocusRequested -= OnFocusRequested;
                model.ScrollToTopRequested -= OnScrollToTop;
                model.QueryReplaced -= _field.SetText;
                model.ReadAnchor = null;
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
            model.CancelMusicLink();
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

        LoadMoreIfNearEnd();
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
        if (property is nameof(SearchViewModel.ScrollOffset))
        {
            return;
        }

        if (property is null)
        {
            _field.SetText(_model.Query);
        }

        _field.SetListening(_model.IsListening);
        _field.CanListen = _model.CanListen;
        ShowChip(_model.Chip);
        ShowMode();
        _chipStrip.IsVisible = _model.InOnline
            ? _model.ShowOnlineChips
            : _model.State is not (SearchScreenState.Recent or SearchScreenState.Link);
        Invalidate();
    }

    // Several properties change together; the content is built once per batch of changes.
    private void Invalidate()
    {
        // The answers of the sources come one by one: what they change waits until the list under the finger stands still. Another search,
        // another chip and the collection are shown at once.
        var late = _model.InOnline && _onlineResultsShown && _shownSearch.Equals(Search());
        if (_dirty && (late || !_late))
        {
            return;
        }

        _dirty = true;
        _late = late;
        Dispatcher.UIThread.Post(() =>
        {
            if (_late) Ui.AtRest(this, Refresh);
            else Refresh();
        }, DispatcherPriority.Render);

        void Refresh()
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = _late = false;
            _shownSearch = Search();
            Rebuild();
        }

        (bool, string, SearchChip, ResultFilter, OnlineScreenState, bool) Search() =>
            (_model.InOnline, _model.Query, _model.Chip, _model.Filter, _model.OnlineState, _model.ShowSkeleton);
    }

    private void Rebuild()
    {
        UpdateOnlineStatus();
        if (!_model.ShowSkeleton && _model.InOnline && _model.Link is null && _model.OnlineState == OnlineScreenState.Results && _onlineResultsShown)
        {
            UpdateOnlineInPlace();
            return;
        }

        if (!_model.InOnline && !_model.ShowSkeleton && _model.State == SearchScreenState.Results &&
            _model.Results is { } results && _collectionRows is { } rows && _shownCollection is { } previous &&
            results.Chip == previous.Chip && results.Query == previous.Query && results.IndexBuilding == previous.IndexBuilding)
        {
            if (!ReferenceEquals(results, previous))
            {
                _shownCollection = results;
                rows.SetRows(CollectionRows(results));
            }
            return;
        }

        if (!_model.InOnline && !_model.ShowSkeleton && _model.State == SearchScreenState.Recent && _recentLists is not null)
        {
            BuildRecent();
            return;
        }

        _onlineResultsShown = false;
        _quiet = true;
        _recentLists = null;
        Array.Clear(_recentSections);
        _collectionRows = null;
        _shownCollection = null;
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
                case SearchScreenState.Link when _model.Music is { } music:
                    _content.Children.Add(MusicCard(music));
                    break;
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

        var offset = _model.InOnline ? _model.OnlineState == OnlineScreenState.Results ? _model.ScrollOffset : 0
            : _model.State == SearchScreenState.Results || _model.State == SearchScreenState.Recent ? _model.ScrollOffset : 0;
        Dispatcher.UIThread.Post(() =>
        {
            _scroll.Offset = new Vector(0, offset);
            RestoreOnlineAnchor();
            LoadMoreIfNearEnd();
            Dispatcher.UIThread.Post(() => _quiet = false, DispatcherPriority.Background);
        }, DispatcherPriority.Loaded);
    }

    // «Найти "..." в сети» under an empty result of the collection: the owner's explicit step to the network.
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
        return new EmptyState(glyph, title, text, action, command) { Name = name, Margin = new Thickness(24, 40) };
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
        var row = new Grid
        {
            ColumnDefinitions = new("*,Auto"),
            RowDefinitions = new("Auto,Auto"),
            ColumnSpacing = 8,
            Margin = new Thickness(16, 0),
        };
        var title = Ui.Paragraph(text, "Title2");
        AutomationProperties.SetHeadingLevel(title, 2);
        row.Place(title, 0);
        if (showAll is not null)
        {
            var button = Ui.Button(SearchTexts.ShowAll, showAll, "chip");
            button.HorizontalAlignment = HorizontalAlignment.Right;
            AutomationProperties.SetName(button, SearchTexts.ShowAllName(more ?? text));
            row.Place(button, 1);
            IDisposable? scaleSubscription = null;
            ViewLifetime.While(row,
                () => scaleSubscription = row.GetResourceObservable("Font.Scale").Subscribe(new AnonymousObserver<object?>(value =>
                {
                    var stacked = value is double scale && scale >= 1.5;
                    Grid.SetColumnSpan(title, stacked ? 2 : 1);
                    Grid.SetRow(button, stacked ? 1 : 0);
                    Grid.SetColumn(button, stacked ? 0 : 1);
                    Grid.SetColumnSpan(button, stacked ? 2 : 1);
                    row.RowSpacing = stacked ? 4 : 0;
                })),
                () => scaleSubscription?.Dispose());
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
            _shownCollection = results;
            _collectionRows = CreateList("CollectionRows");
            _collectionRows.SetRows(CollectionRows(results));
            _content.Children.Add(_collectionRows);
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
            _content.Children.Add(Section(SearchTexts.ChipTracks, results.MoreTracks, SearchChip.Tracks, [.. results.Tracks.Select(TrackRow)]));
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

    private WindowedRows CreateList(string name)
    {
        var list = new WindowedRows { Name = name };
        list.ShiftedAbove += shift =>
        {
            if (list.IsAttachedToVisualTree() && _scroll.Offset.Y >= 1)
                _scroll.Offset = _scroll.Offset.WithY(Math.Max(0, _scroll.Offset.Y + shift));
        };
        return list;
    }

    private IReadOnlyList<WindowedRow> CollectionRows(SearchResults results) => results.Chip switch
    {
        SearchChip.Artists => results.Artists.Select(item => new WindowedRow($"artist:{item.Id}", item.ToString(), () => ArtistRow(item))).ToList(),
        SearchChip.Albums => results.Albums.Select(item => new WindowedRow($"album:{item.Id}", item.ToString(), () => AlbumRow(item))).ToList(),
        SearchChip.Tracks => results.Tracks.Select(item => new WindowedRow($"track:{item.Id}", item.ToString(), () => TrackRow(item))).ToList(),
        SearchChip.Folders => results.Folders.Select(item => new WindowedRow($"folder:{item.Id}", item.ToString(), () => FolderRow(item))).ToList(),
        SearchChip.Lyrics => results.Lyrics.Select(hit => new WindowedRow($"lyrics:{hit.Track.Id}:{hit.LineIndex}",
            $"{hit.Track}|{hit.Line}|{hit.TimeMs}|{string.Join(',', hit.Matches)}", () => LyricsRow(hit))).ToList(),
        _ => results.Playlists.Select(item => new WindowedRow($"playlist:{item.Id}", item.ToString(), () => PlaylistRow(item))).ToList(),
    };

    private void LoadMoreIfNearEnd()
    {
        if (_shownCollection is { } shown && ReferenceEquals(shown, _model.Results) && SearchViewModel.HasMore(shown) &&
            _scroll.Viewport.Height > 0 && _scroll.Extent.Height - _scroll.Offset.Y <= _scroll.Viewport.Height * 2)
            Run(_model.LoadMoreAsync);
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
            SearchPlaylist p => (p.Name, PlaylistCount(p), SearchTexts.SpeakPlaylist(p.Name, p.Tracks), p.CoverPath, false),
            SearchFolder f => (f.Name, RuTracks(f.Tracks), SearchTexts.SpeakFolder(f.Name, f.Tracks), (string?)null, false),
            _ => ("", "", "", null, false),
        };
        var fallback = best.Item switch
        {
            SearchArtist a => ArtworkPlaceholders.ForArtist(a.Name, a.Mbid),
            SearchAlbum a => ArtworkPlaceholders.ForRelease(a.Id),
            SearchTrack t => ArtworkPlaceholders.ForTrack(t.Id, t.ReleaseId),
            SearchPlaylist => PlaceholderArt.Playlist,
            _ => (PlaceholderArt?)null,
        };
        var art = Picture(title, cover, 72, round ? 36 : 12, fallback);
        if (best.Item is SearchPlaylist { CoverPath: null, Smart: false } list)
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
        face.Place(best.Item is SearchPlaylist { Smart: true } ? Library.LibraryScreen.SmartIcon(72) : art, 0);
        face.Place(texts, 1);
        var play = Ui.Button(SearchTexts.Play, () => Run(_model.PlayBestAsync), "primary");
        play.Name = "BestPlay";
        play.VerticalAlignment = VerticalAlignment.Center;
        play.Margin = new Thickness(0, 0, 12, 0);
        AutomationProperties.SetName(play, SearchTexts.Play + ": " + title);
        var card = new ItemRow(SearchTexts.BestResult + ". " + phrase,
            () => Run(() => best.Item is SearchTrack track ? _model.PlayTrackAsync(track, [track]) : _model.OpenAsync(best.Kind, best.Item)),
            face, play, card: true) { Margin = new Thickness(16, 0) };
        card.Surface.Name = "BestResult";
        return card;
    }

    private static string RuTracks(int count) => Core.Text.Nouns.Track.Count(count);

    private Control ArtistRow(SearchArtist artist) =>
        ObjectRow(artist.Name, SearchTexts.ArtistLine(artist.Albums, artist.Tracks), SearchTexts.SpeakArtist(artist.Name), null, true,
            () => Run(() => _model.OpenAsync(SearchKind.Artist, artist)), fallback: ArtworkPlaceholders.ForArtist(artist.Name, artist.Mbid));

    private Control AlbumRow(SearchAlbum album) =>
        ObjectRow(album.Title, SearchTexts.AlbumLine(album.Artist, album.Date), SearchTexts.SpeakAlbum(album.Title, album.Artist), album.Cover, false,
            () => Run(() => _model.OpenAsync(SearchKind.Album, album)), fallback: ArtworkPlaceholders.ForRelease(album.Id),
            menu: () => _model.Host.ShowAlbumMenu(album.Id));

    private static string PlaylistCount(SearchPlaylist playlist) =>
        playlist.Smart ? Loc.Format(Strings.Search_SmartSubtitle, RuTracks(playlist.Tracks)) : RuTracks(playlist.Tracks);

    private Control PlaylistRow(SearchPlaylist playlist) => playlist.Smart
        ? new ItemRow(playlist.Name + ", " + PlaylistCount(playlist), () => Run(() => _model.OpenAsync(SearchKind.Playlist, playlist)),
            ItemRow.ArtworkAndLabels(Library.LibraryScreen.SmartIcon(48), playlist.Name, PlaylistCount(playlist)))
        : ObjectRow(playlist.Name, PlaylistCount(playlist), SearchTexts.SpeakPlaylist(playlist.Name, playlist.Tracks), playlist.CoverPath, false,
            () => Run(() => _model.OpenAsync(SearchKind.Playlist, playlist)), fallback: PlaceholderArt.Playlist,
            playlistId: playlist.CoverPath is null ? playlist.Id : null);

    private Control FolderRow(SearchFolder folder) =>
        ObjectRow(folder.Name, RuTracks(folder.Tracks), SearchTexts.SpeakFolder(folder.Name, folder.Tracks), null, false,
            () => Run(() => _model.OpenAsync(SearchKind.Folder, folder)), Icons.Folder);

    private Control ObjectRow(string title, string subtitle, string phrase, string? cover, bool round, Action open, string? glyph = null,
        string? networkCover = null, string? badge = null, PlaceholderArt? fallback = null, long? playlistId = null, Action? menu = null,
        bool wrapSubtitle = false, IReadOnlyList<string>? covers = null)
    {
        var art = Picture(title, cover, round ? 56 : 48, round ? 28 : 8, fallback, glyph);
        if (playlistId is { } id)
        {
            LoadPlaylistArt(art, id, 160, covers);
        }

        if (networkCover is not null)
        {
            LoadNetworkCover(art, networkCover, round ? 56 : 48, image => art.Source = image, trimPadding: round);
        }

        var face = ItemRow.ArtworkAndLabels(art, title, subtitle, badge, wrapSubtitle);
        if (menu is not null)
        {
            var row = new ItemRow(phrase, open, face, Ui.IconButton(Icons.MoreVert, ShellTexts.More, menu));
            row.Surface.MenuRequested += menu;
            return row;
        }
        return new ItemSurface(phrase, open) { Content = face, MinHeight = 56 };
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

    private Control TrackRow(SearchTrack track)
    {
        var row = new TrackRow
        {
            TrackId = track.Id,
            Model = new TrackRowModel(track.Title, track.Artist, track.Album, TimeSpan.FromMilliseconds(track.DurationMs),
                RowVariant.Library, UnavailableReason: track.IsMissing ? Strings.FileMissing : null),
        };
        row.Exclusion = WindowGestureZone.Of(this);
        row.ArtworkFallback = ArtworkPlaceholders.ForTrack(track.Id, track.ReleaseId);
        if (track.Cover is not null)
        {
            LoadCover(row, track.Cover, 160, image => row.ArtworkSource = image);
        }

        // The row can outlive the page of results that first contained it.
        row.PlayRequested += () => Run(() => _model.PlayTrackAsync(track, _model.Results?.Tracks ?? []));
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
        var play = Ui.IconButton(Icons.PlayArrow, SearchTexts.SpeakPlayFromLine(track.Title), () => Run(() => _model.PlayFromLineAsync(hit)));
        play.Name = "PlayFromLine" + track.Id;
        play.MinWidth = play.MinHeight = 48;
        play.VerticalAlignment = VerticalAlignment.Center;
        play.Margin = new Thickness(0, 0, 8, 0);
        play.IsEnabled = missing is null;
        ToolTip.SetTip(play, SearchTexts.PlayFromLine);
        var row = new ItemRow(SearchTexts.SpeakLyricsHit(track.Title, track.Artist, hit.Line, missing),
            () => Run(() => _model.OpenLyricsAsync(hit)), face, play) { MinHeight = 64 };
        row.Surface.Name = "LyricsHit" + track.Id;
        row.Surface.Opacity = face.Opacity = missing is null ? 1 : .5;
        row.Surface.MenuRequested += () => _model.ShowTrackMenu(track);
        return row;
    }

    // Covers load while the row is on screen and are released when it leaves.
    private void LoadCover(Control visual, string cover, int size, Action<Bitmap?> set) =>
        LoadArt(visual, () => Path.IsPathRooted(cover)
            ? Task.Run(() => ReadCoverFile(cover, size))
            : _model.Host.LoadCoverAsync(cover, size), set);

    // The owner's own cover of a playlist is a file of any size, and it can be damaged or gone: the row keeps its placeholder then.
    private static Bitmap? ReadCoverFile(string path, int size)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, size);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    // A playlist without its own cover: the mosaic or the cover of its tracks, as in the library; the playlist picture without them.
    private void LoadPlaylistArt(Artwork art, long playlistId, int size, IReadOnlyList<string>? covers = null) =>
        LoadArt(art, () => _model.Host.LoadPlaylistArtAsync(playlistId, size, covers), image => art.Source = image);

    /// <summary>
    /// The pictures being read, for the tests.
    /// </summary>
    internal int PicturesLoading { get; private set; }

    private void LoadArt(Control visual, Func<Task<Bitmap?>> read, Action<Bitmap?> set)
    {
        Bitmap? bitmap = null;
        var version = 0;

        async Task Load()
        {
            var current = ++version;
            Bitmap? image;
            PicturesLoading++;
            try
            {
                image = await read();
            }
            finally
            {
                PicturesLoading--;
            }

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

    // The sections in their places: the queries, the objects, the genres and the button. Only a section whose list changed is built anew: a
    // scan changes the counts of the genres all the time, and a press on a recent query must survive that.
    private readonly Control?[] _recentSections = new Control?[4];
    private (IReadOnlyList<RecentQuery> Queries, IReadOnlyList<RecentObject> Objects, IReadOnlyList<SearchGenre> Genres)? _recentLists;

    private void BuildRecent()
    {
        var shown = _recentLists;
        _recentLists = (_model.RecentQueries, _model.RecentObjects, _model.Genres);
        if (!ReferenceEquals(shown?.Queries, _model.RecentQueries))
            Put(0, RecentQueriesSection());
        if (!ReferenceEquals(shown?.Objects, _model.RecentObjects))
            Put(1, RecentObjectsSection());
        if (!ReferenceEquals(shown?.Genres, _model.Genres))
            Put(2, GenresSection());
        var history = _model.RecentQueries.Count > 0 || _model.RecentObjects.Count > 0;
        if (history != (_recentSections[3] is not null))
            Put(3, history ? ClearHistoryButton() : null);

        void Put(int place, Control? section)
        {
            if (_recentSections[place] is { } old)
                _content.Children.Remove(old);
            _recentSections[place] = section;
            if (section is not null)
                _content.Children.Insert(_recentSections.Take(place).Count(s => s is not null), section);
        }
    }

    private Control? RecentQueriesSection()
    {
        if (_model.RecentQueries.Count == 0)
            return null;

        var section = new StackPanel { Name = "RecentQueries", Spacing = 0 };
        section.Children.Add(Heading(SearchTexts.RecentQueries));
        foreach (var recent in _model.RecentQueries)
        {
            section.Children.Add(RecentQueryRow(recent));
        }

        return section;
    }

    private Control? RecentObjectsSection()
    {
        if (_model.RecentObjects.Count == 0)
            return null;

        var section = new StackPanel { Name = "RecentObjects", Spacing = 0 };
        section.Children.Add(Heading(SearchTexts.RecentObjects));
        foreach (var item in _model.RecentObjects)
        {
            var recent = item;
            var phrase = recent.Kind switch
            {
                SearchKind.Artist => SearchTexts.SpeakArtist(recent.Title),
                SearchKind.Album => SearchTexts.SpeakAlbum(recent.Title, recent.Subtitle),
                SearchKind.Playlist => Loc.Format(Strings.Search_SpeakPlaylistName, recent.Title),
                _ => Loc.Format(Strings.Search_SpeakFolderName, recent.Title),
            };
            var fallback = recent.Kind switch
            {
                SearchKind.Artist => ArtworkPlaceholders.ForArtist(recent.Title, recent.ArtistMbid),
                SearchKind.Album => ArtworkPlaceholders.ForRelease(recent.Id),
                SearchKind.Playlist => PlaceholderArt.Playlist,
                _ => (PlaceholderArt?)null,
            };
            section.Children.Add(ObjectRow(recent.Title, recent.Subtitle, phrase, recent.Cover, recent.Kind == SearchKind.Artist,
                () => Run(() => _model.OpenRecentAsync(recent)), recent.Kind == SearchKind.Folder ? Icons.Folder : recent.Kind == SearchKind.Playlist ? Icons.PlaylistPlay : null,
                fallback: fallback, playlistId: recent is { Kind: SearchKind.Playlist, Cover: null } ? recent.Id : null,
                covers: recent.Mosaic?.Split('/', StringSplitOptions.RemoveEmptyEntries)));
        }

        return section;
    }

    private Control? GenresSection()
    {
        _genreGrid = null;
        if (_model.Genres.Count == 0)
            return null;

        var section = new StackPanel { Name = "Genres", Spacing = 12 };
        section.Children.Add(Heading(SearchTexts.Genres));
        _genreGrid = new UniformGrid { Name = "GenreTiles", Columns = GenreColumns, Margin = new Thickness(12, 0) };
        foreach (var genre in _model.Genres)
        {
            _genreGrid.Children.Add(GenreTile(genre));
        }

        section.Children.Add(_genreGrid);
        return section;
    }

    private Button ClearHistoryButton()
    {
        var clear = Ui.Button(SearchTexts.ClearHistory, () => Run(_model.ClearHistoryAsync), "secondary");
        clear.Name = "ClearHistory";
        clear.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(clear, SearchTexts.ClearHistory);
        return clear;
    }

    private Control RecentQueryRow(RecentQuery recent)
    {
        var face = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(16, 0) };
        face.Place(new PmIcon { Text = Icons.Restore }, 0);
        face.Place(Ui.Text(recent.Query), 1);
        var remove = Ui.IconButton(Icons.Close, SearchTexts.RemoveQuery(recent.Query), () => Run(() => _model.RemoveRecentAsync(recent)));
        return new ItemRow(recent.Query, () => Run(() => _model.UseRecentAsync(recent)), face, remove) { MinHeight = 48 };
    }

    private Control GenreTile(SearchGenre genre)
    {
        var background = new Border { MinHeight = 80 };
        background.Role(Border.CornerRadiusProperty, "Radius.Card");
        var fallback = background.Bind(Border.BackgroundProperty, background.GetResourceObservable("Surface2"));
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
            Content = new Grid { Children = { background, texts } },
        };
        tile.Click += (_, _) => _model.OpenGenre(genre);
        _ = TintAsync(background, texts, genre, fallback);
        return tile;
    }

    private async Task TintAsync(Border background, StackPanel texts, SearchGenre genre, IDisposable fallback)
    {
        try
        {
            var colors = new List<Color>();
            foreach (var hash in genre.Covers.Take(2))
            {
                using var bitmap = await _model.Host.LoadCoverAsync(hash, 64);
                if (bitmap is not null) colors.Add(Average(bitmap));
            }

            // A genre without covers has a color of its own, so the tiles look alike.
            if (colors.Count == 0)
            {
                colors.Add(Color.FromUInt32(0xff000000 | CardColor.Background(null, genre.Name).Packed));
            }

            var gradient = GenreGradient(colors[0], colors[^1]);
            fallback.Dispose();
            background.Background = gradient;
            foreach (var label in texts.Children.OfType<TextBlock>())
                label.Role(TextBlock.ForegroundProperty, "OnMedia");
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
        {
            Ui.Service<ILogger<SearchView>>()?.LogDebug(exception, "Could not read the genre tile artwork.");
        }
    }

    private static LinearGradientBrush GenreGradient(Color first, Color last)
    {
        var start = Rgb.FromBytes(first.R, first.G, first.B);
        var end = Rgb.FromBytes(last.R, last.G, last.B);
        var darkening = 0d;
        var upper = 1d;
        var maxLuminance = (CardColor.Text.Luminance + 0.05) / AccentTuning.ContrastTarget - 0.05;
        // Relative luminance is convex along an sRGB gradient. Bound both stops so every
        // point under the text is readable, even when large type extends above the bottom third.
        if (Math.Max(start.Luminance, end.Luminance) > maxLuminance)
        {
            for (var i = 0; i < 12; i++)
            {
                var middle = (darkening + upper) / 2;
                var brightest = Math.Max(start.Mix(default, middle).Luminance, end.Mix(default, middle).Luminance);
                if (brightest <= maxLuminance) upper = middle;
                else darkening = middle;
            }
            darkening = upper;
        }

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromUInt32(0xff000000 | start.Mix(default, darkening).Packed), 0),
                new GradientStop(Color.FromUInt32(0xff000000 | end.Mix(default, darkening).Packed), 1),
            ],
        };
    }

    private static Color Average(Bitmap bitmap)
    {
        var width = bitmap.PixelSize.Width;
        var height = bitmap.PixelSize.Height;
        var stride = width * 4;
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(stride * height);
        try
        {
            using var pixels = new LockedFramebuffer(buffer, bitmap.PixelSize, stride, bitmap.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul, null);
            bitmap.CopyPixels(pixels);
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
                model.CancelMusicLink();
            }
        }
    }


    private int _genreColumns = 2;

    private int GenreColumns => _fontScale >= 1.5 ? 1 : _genreColumns;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        // A tile keeps its size on a wide page: there are more of them in a row, not longer ones.
        _genreColumns = WideLayout.IsPage(availableSize.Width) ? Math.Clamp((int)(availableSize.Width / 230), 3, 8) : 2;
        _genreGrid?.Columns = GenreColumns;
        return base.MeasureOverride(availableSize);
    }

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
                grid.Columns = view.GenreColumns;
            }
        }
    }
}
