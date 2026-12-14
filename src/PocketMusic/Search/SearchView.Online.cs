using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;
using OnlineAlbumCard = PocketMusic.Core.Search.Online.AlbumCard;
using OnlineArtistCard = PocketMusic.Core.Search.Online.ArtistCard;

namespace PocketMusic.Search;

public sealed partial class SearchView
{
    private Button? _modeCollection;
    private Button? _modeNetwork;
    private Control? _modeBar;

    // The switch «Коллекция | Найти и скачать»: two segments in the style of «Загрузки | Желаемое».
    private Control CreateModeBar()
    {
        _modeCollection = Ui.Segment(OnlineSearchTexts.ModeCollection, "SearchModeCollection", () => Run(() => _model.SelectModeAsync(SearchMode.Collection)));
        _modeNetwork = Ui.Segment(OnlineSearchTexts.ModeFindAndDownload, "SearchModeNetwork", () => Run(() => _model.SelectModeAsync(SearchMode.FindAndDownload)));
        var bar = new UniformGrid { Name = "SearchModes", Columns = 2, Margin = new Thickness(16, 8, 16, 0), Children = { _modeCollection, _modeNetwork } };
        AutomationProperties.SetName(bar, OnlineSearchTexts.ModeName);
        _modeBar = bar;
        return bar;
    }

    private void ShowMode()
    {
        _modeBar!.IsVisible = _model.OnlineAvailable;
        Ui.SelectSegment(_modeCollection!, !_model.InOnline);
        Ui.SelectSegment(_modeNetwork!, _model.InOnline);
        _chips[4].IsVisible = !_model.InOnline;
        _field.SetMode(_model.InOnline);
    }

    private Control MusicCard(MusicLinkState state)
    {
        var (header, detail, action) = MusicLinkTexts.Describe(state);
        var phrase = string.Join(", ", new[] { header, detail, action }.Where(part => !string.IsNullOrEmpty(part)));
        var service = Ui.Paragraph(header, "Headline");
        service.Role(TextBlock.ForegroundProperty, "Text.Secondary");
        var lines = new StackPanel { Spacing = 6, Children = { service } };
        if (detail.Length > 0)
        {
            var metadata = Ui.Paragraph(detail, "Body");
            metadata.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            lines.Children.Add(metadata);
        }
        if (action is not null)
        {
            var label = Ui.Paragraph(action, "Headline");
            label.Role(TextBlock.ForegroundProperty, "Accent");
            lines.Children.Add(label);
        }
        var card = new MediaCard(phrase)
        {
            Name = "MusicLinkCard", Margin = new Thickness(16, 0), Padding = new Thickness(16),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = lines,
            IsEnabled = action is not null,
            Opacity = 1,
        };
        AutomationProperties.SetAccessibilityView(lines, AccessibilityView.Raw);
        AutomationProperties.SetLiveSetting(card, AutomationLiveSetting.Polite);
        if (action is not null)
            card.Click += (_, _) => Run(_model.ActivateMusicLinkAsync);
        return card;
    }

    // The screen of the mode «Найти и скачать».
    private void BuildOnline()
    {
        if (_model.Music is { } music && _model.OnlineState != OnlineScreenState.Results)
        {
            _content.Children.Add(MusicCard(music));
            if (music.Status is not (MusicLinkStatus.Opened or MusicLinkStatus.NoAlbum)
                || _model.OnlineState == OnlineScreenState.Hint)
                return;
        }
        if (_model.Link is { } link)
        {
            var download = Ui.Button(DownloadTexts.DownloadByLink(link.Source), () => Run(() => _model.DownloadLinkAsync(link)), "primary");
            download.Name = "DownloadLink";
            _content.Children.Add(download);
            return;
        }

        switch (_model.OnlineState)
        {
            case OnlineScreenState.Idle:
                _content.Children.Add(Notice("OnlineHint", Icons.Search, OnlineSearchTexts.ModeFindAndDownload, OnlineSearchTexts.Hint));
                break;
            case OnlineScreenState.Hint:
                _content.Children.Add(Notice("OnlineHint", Icons.Search, OnlineSearchTexts.ModeFindAndDownload, OnlineSearchTexts.Hint,
                    OnlineSearchTexts.Find, () => Run(_model.SubmitAsync)));
                break;
            case OnlineScreenState.NoNetwork:
                _content.Children.Add(Notice("OnlineNoNetwork", Icons.CloudOff, OnlineSearchTexts.NoNetworkTitle, OnlineSearchTexts.NoNetworkText,
                    OnlineSearchTexts.Retry, () => Run(_model.RetryAsync)));
                break;
            case OnlineScreenState.Searching:
                // The skeletons have the shape of the rows that come: the cover, two lines and the length.
                var waiting = Ui.Text(_model.Online?.Sources.Any(s => s.Name == SourceIds.Bandcamp) == true ? OnlineSearchTexts.SearchingSources : OnlineSearchTexts.Searching, "Subhead");
                waiting.Name = "OnlineSearching";
                waiting.Margin = new Thickness(16, 16, 16, 4);
                AutomationProperties.SetLiveSetting(waiting, AutomationLiveSetting.Polite);
                _content.Children.Add(waiting);
                // Before the first card the owner already sees which source still searches, which found nothing and which failed.
                if (_model.Online is { Sources.Count: > 0 } asked)
                    _content.Children.Add(OnlineStatusRow(asked.Sources));
                for (var i = 0; i < 6; i++)
                {
                    _content.Children.Add(SkeletonRow());
                }

                break;
            case OnlineScreenState.NothingFound:
                // Each source says what it found (none), and a source that failed says so.
                _content.Children.Add(Notice("OnlineNothingFound", Icons.Search, OnlineSearchTexts.NothingFoundTitle, OnlineSearchTexts.NothingFoundText));
                AddSourcesSummary();
                break;
            case OnlineScreenState.Unreachable:
                _content.Children.Add(Notice("OnlineUnreachable", Icons.CloudOff, FailureTitle(OnlineSearchTexts.Unreachable, OnlineSearchTexts.SourcesDidNotRespond), "",
                    OnlineSearchTexts.Retry, () => Run(_model.RetryAsync)));
                AddSourcesSummary();
                break;
            case OnlineScreenState.Disabled:
                _content.Children.Add(Notice("OnlineDisabled", Icons.Block, FailureTitle(), ""));
                AddSourcesSummary();
                break;
            case OnlineScreenState.Broken:
                _content.Children.Add(Notice("OnlineBroken", Icons.Error, FailureTitle(OnlineSearchTexts.Broken, OnlineSearchTexts.SourcesFailed), "",
                    OnlineSearchTexts.Retry, () => Run(_model.RetryAsync)));
                AddSourcesSummary();
                break;
            case OnlineScreenState.FilteredOut:
                // The filters hide every card that came: the chips stay, so the owner sees what is chosen, and «Сбросить» clears them.
                _content.Children.Add(OnlineFilters(_model.Online!));
                _content.Children.Add(Notice("OnlineFilteredOut", Icons.FilterList, OnlineSearchTexts.FilteredOut, OnlineSearchTexts.FilteredOutText,
                    OnlineSearchTexts.FilterReset, _model.ResetFilter));
                break;
            default:
                BuildOnlineResults(_model.Shown!);
                break;
        }

        if (HasSourceDetails)
        {
            var empty = _model.Online!;
            _content.Children.Add(OnlineStatusRow(empty.Sources));
            if (empty.Sources.Count > 1)
            {
                foreach (var source in empty.Sources.Where(s => s.Name is SourceIds.Bandcamp or "SoundCloud" && s.Status == SourceStatus.Failed
                    && OnlineSearchTexts.SourceLine(s).Length > 0))
                {
                    var detail = Ui.Paragraph(OnlineSearchTexts.SourceLine(source), "Subhead");
                    detail.Margin = new Thickness(16, 4);
                    _content.Children.Add(detail);
                }
            }
        }
    }

    private static string FailureHeading(OnlineResults? snapshot, string fallback, string multiple)
    {
        if (snapshot?.Sources.Any(s => s.Name == SourceIds.Bandcamp) != true)
            return fallback;
        return snapshot.Sources.Count == 1 ? OnlineSearchTexts.SourceLine(snapshot.Sources[0]) : multiple;
    }

    // The title of a failed search names the source that failed, from the snapshot: never a source that was not asked. With Bandcamp in
    // the line, the heading of the search of several sources.
    private string FailureTitle(string? fallback = null, string? multiple = null) =>
        fallback is not null && multiple is not null && _model.Online?.Sources.Any(s => s.Name == SourceIds.Bandcamp) == true
            ? FailureHeading(_model.Online, fallback, multiple)
            : _model.Online?.Sources.FirstOrDefault(s => s.Status == SourceStatus.Failed) is { } failed
                ? OnlineSearchTexts.FailureTitle(failed)
                : OnlineSearchTexts.Unreachable;

    // With Bandcamp in the line, the empty and failed screens show the line of the sources and the details of the failed ones below.
    private bool HasSourceDetails => _model.OnlineState is OnlineScreenState.NothingFound or OnlineScreenState.Unreachable or OnlineScreenState.Broken &&
        _model.Online is { } empty && empty.Sources.Any(s => s.Name == SourceIds.Bandcamp);

    // Otherwise each source says what it found, or how it failed, under the notice.
    private void AddSourcesSummary()
    {
        if (!HasSourceDetails)
            _content.Children.Add(SourcesSummary());
    }

    private Control SourcesSummary()
    {
        var lines = new StackPanel { Name = "OnlineSourcesSummary", Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24, 0) };
        foreach (var source in _model.Online?.Sources ?? [])
        {
            var line = Ui.Text(OnlineSearchTexts.StatusLine(source), "Subhead");
            line.HorizontalAlignment = HorizontalAlignment.Center;
            lines.Children.Add(line);
            if (source.Failure == SourceFailure.ExcludedPhrase)
                lines.Children.Add(Ui.Button(Strings.Search_Details, ShowSoulseekSearchDetails));
        }

        lines.IsVisible = lines.Children.Count > 0;
        return lines;
    }

    private static Control Notice(string name, string glyph, string title, string text, string? action = null, Action? click = null)
    {
        var state = action is null || click is null
            ? new EmptyState(glyph, title, text) { Name = name, Margin = new Thickness(24, 40) }
            : new EmptyState(glyph, title, text, action, new RelayCommand(click)) { Name = name, Margin = new Thickness(24, 40) };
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

    // The cards of the results are kept between snapshots: a card that did not change stays the same control, so a press, the
    // focus of TalkBack and the position of the rows survive the arrival of more results.
    private readonly Dictionary<string, (string Version, Control Control)> _onlineRows = [];
    private readonly Dictionary<string, StackPanel> _onlineSections = [];
    private bool _onlineResultsShown;

    private static Control SkeletonRow()
    {
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12, Margin = new Thickness(16, 4), MinHeight = 56, Name = "OnlineSkeleton" };
        row.Place(new Skeleton { Width = 48, Height = 48, VerticalAlignment = VerticalAlignment.Center }, 0);
        var lines = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Skeleton { MinHeight = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Left, Width = 180 },
                new Skeleton { MinHeight = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Left, Width = 120 },
            },
        };
        row.Place(lines, 1);
        row.Place(new Skeleton { MinHeight = 14, Height = 14, Width = 32, VerticalAlignment = VerticalAlignment.Center }, 2);
        AutomationProperties.SetAccessibilityView(row, AccessibilityView.Raw);
        return row;
    }

    // «Всё» shows a few of every kind: the artists up to 3, the albums on a shelf, the tracks up to 5.
    private const int OnlineArtistsInAll = 3;
    private const int OnlineAlbumsOnShelf = 10;
    private const int OnlineTracksInAll = 5;

    private ScrollViewer? _onlineShelf;
    private StackPanel? _onlineShelfCards;
    private readonly Dictionary<string, bool> _onlineMore = [];

    private void BuildOnlineResults(OnlineResults results)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var desired = new List<Control>();
        if (_model.Music is { } music)
            desired.Add(Keep(used, "music", MusicLinkTexts.Describe(music).ToString(), () => MusicCard(music)));
        var chip = _model.Chip;
        var all = chip is not (SearchChip.Artists or SearchChip.Albums or SearchChip.Tracks);

        // The filters of what came: «Источник», «Формат», «Только полный альбом» and «Сбросить» when something is chosen.
        if (_model.Online is { } all0)
        {
            var filters = FiltersVersion(all0);
            desired.Add(Keep(used, "filters", filters, () => OnlineFilters(all0)));
        }

        if ((all || chip == SearchChip.Artists) && results.Artists.Count > 0)
        {
            var shown = all ? results.Artists.Take(OnlineArtistsInAll).ToList() : results.Artists;
            desired.Add(OnlineSection(OnlineSearchTexts.Artists, shown.Select(card => new WindowedRow("artist:" + card.Key,
                $"{card.Raw.Title}|{card.Owned.State}|{card.Others.Count}|{card.Detail}", () => OnlineArtistRow(card))), used, all,
                SearchChip.Artists, all && results.Artists.Count > shown.Count));
        }

        if ((all || chip == SearchChip.Albums) && results.Albums.Count > 0)
        {
            if (all)
            {
                var shown = results.Albums.Take(OnlineAlbumsOnShelf).ToList();
                desired.Add(OnlineSection(OnlineSearchTexts.Albums, [OnlineAlbumShelf(used, shown)], SearchChip.Albums, results.Albums.Count > shown.Count));
            }
            else
            {
                desired.Add(OnlineSection(OnlineSearchTexts.Albums, results.Albums.Select(card =>
                    new WindowedRow("album:" + card.Key, AlbumVersion(card), () => OnlineAlbumRow(card))), used, all, SearchChip.Albums, false));
            }
        }

        if ((all || chip == SearchChip.Tracks) && results.Tracks.Count > 0)
        {
            var shown = all ? results.Tracks.Take(OnlineTracksInAll).ToList() : results.Tracks;
            desired.Add(OnlineSection(OnlineSearchTexts.Tracks, OnlineTrackRows(shown), used, all,
                SearchChip.Tracks, all && results.Tracks.Count > shown.Count));
        }

        // While a source still answers (the window of Soulseek), the end of the list says so.
        if (results.Searching)
        {
            desired.Add(Keep(used, "more", OnlineSearchTexts.SearchingMore, () =>
            {
                var more = Ui.Text(OnlineSearchTexts.SearchingMore, "Subhead");
                more.Name = "OnlineSearchingMore";
                more.Margin = new Thickness(16, 0);
                return more;
            }));
        }

        // Why a source did not answer while the others did.
        foreach (var source in results.Sources.Where(s => OnlineSearchTexts.SourceLine(s).Length > 0))
        {
            var text = OnlineSearchTexts.SourceLine(source);
            desired.Add(Keep(used, "source:" + source.Name, text, () =>
            {
                var line = Ui.Text(text, "Subhead", 2);
                line.Name = "OnlineSource";
                line.Margin = new Thickness(16, 0);
                AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
                return line;
            }));
        }

        SyncChildren(_content, desired);
        foreach (var stale in _onlineRows.Keys.Where(k => !used.Contains(k)).ToList())
        {
            _onlineRows.Remove(stale);
        }

        _onlineResultsShown = true;
    }

    private IEnumerable<WindowedRow> OnlineTrackRows(IReadOnlyList<TrackCard> cards)
    {
        foreach (var group in cards.GroupBy(card => (Folder: card.Primary.Raw.Soulseek is null ? null : card.Primary.Raw.AlbumId,
                     Track: card.Primary.Raw.Soulseek is not null && card.Primary.Raw.AlbumId is not null ? null : card.ClusterId)))
        {
            if (group.Key.Folder is { } folder && group.Skip(1).Any() &&
                group.First().Primary.Raw is { Soulseek: { } source } raw)
            {
                var title = raw.Album ?? SoulseekPaths.Name(SoulseekPaths.ReleaseFolder(source.Hit.File.Path));
                var hasTitle = !string.IsNullOrWhiteSpace(title);
                yield return new("peer-folder:" + folder, title, () => new SettingsRow(hasTitle ? title : Strings.Search_PeerFolder,
                    activate: () => _model.Host.Open(new SoulseekFolderRef(source.Hit)))
                {
                    Name = "SoulseekFolderGroup",
                    Description = source.Hit.Peer.Name,
                    Value = hasTitle ? Strings.Search_PeerFolder : null,
                    Margin = new Thickness(16, 0),
                });
            }

            foreach (var card in group)
                yield return new("track:" + card.ClusterId, TrackVersion(card), () => OnlineTrackRow(card));
        }
    }

    private Control OnlineTrackRow(TrackCard card)
    {
        var row = new NetworkTrackRow(card, _model.Network, ShowTrackActions, OnDownloadButton);
        LoadNetworkCover(row, 48, (size, cacheOnly, token) => LoadTrackCoverAsync(card, size, cacheOnly, token),
            image => row.Cover.Source = image, cancelOutsideViewport: true);
        return row;
    }

    private IReadOnlyList<SourceState>? _shownSourceStates;

    private void UpdateOnlineStatus()
    {
        var sources = !_model.ShowSkeleton && _model.InOnline && _model.Link is null &&
            _model.OnlineState is OnlineScreenState.Results or OnlineScreenState.FilteredOut &&
            _model.Online is { Sources.Count: > 0 } results ? results.Sources : null;
        if (sources == _shownSourceStates || sources is not null && _shownSourceStates is not null && sources.SequenceEqual(_shownSourceStates))
            return;

        _shownSourceStates = sources;
        _sourceStatus.Child = sources is null ? null : OnlineStatusRow(sources);
    }

    // One line of signs: a sign with a magnifier still searches, with a crossed cloud did not answer; the number is what the source found.
    // The names are spoken, and a touch tells them with the state in words. TalkBack announces completion once.
    private Control OnlineStatusRow(IReadOnlyList<SourceState> sources)
    {
        var row = new WrapPanel { Name = "OnlineSourceStatus" };
        row.Role(MarginProperty, "Search.StatusMargin");
        row.Role(WrapPanel.ItemSpacingProperty, "Space.12");
        AutomationProperties.SetName(row, OnlineSearchTexts.SourcesStatusName);
        foreach (var source in sources)
        {
            var failed = source.Status == SourceStatus.Failed;
            var badge = source.Status == SourceStatus.Searching ? Icons.Search : failed ? Icons.CloudOff : null;
            var face = new StackPanel { Orientation = Orientation.Horizontal, Spacing = badge is null ? 6 : 10 };
            face.Children.Add(new SourceIcon(source.Id ?? source.Name, 20, badge) { Opacity = failed || source.Empty ? 0.5 : 1 });
            if (!failed && (source.Found > 0 || source.Status == SourceStatus.Done))
            {
                var found = Ui.Text(Core.Text.TextFormat.Number(source.Found), "Subhead");
                found.VerticalAlignment = VerticalAlignment.Center;
                face.Children.Add(found);
            }

            var state = source;
            var press = new ItemSurface
            {
                Name = "OnlineSourceItem",
                Content = face,
                Padding = new Thickness(4, 0),
                CornerRadius = new CornerRadius(8),
                MinHeight = 48,
                MinWidth = 48,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            var text = OnlineSearchTexts.StatusLine(source);
            AutomationProperties.SetName(press, failed && source.Failure != SourceFailure.Disabled ? text + ". " + OnlineSearchTexts.SourceReason(state) : text);
            press.Click += (_, _) => ShowSourceState(state);
            row.Children.Add(press);
        }

        return row;
    }

    private void ShowSourceState(SourceState state)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
        {
            return;
        }

        var text = Ui.Paragraph(state.Status == SourceStatus.Failed ? OnlineSearchTexts.SourceReason(state) : OnlineSearchTexts.StatusLine(state), "Body");
        text.Name = "OnlineSourceReason";
        var body = new StackPanel { Spacing = 16, Children = { text } };
        var title = Ui.Text(state.Name, "Title2");
        title.Name = "OnlineSourceSheetTitle";
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new SourceIcon(state.Id ?? state.Name, 24), title } };
        host.Show(new BottomSheet(heading, body));
    }

    private string FiltersVersion(OnlineResults results) =>
        $"{_model.Filter}|{string.Join(',', ResultFilter.SourcesOf(results))}|{string.Join(',', ResultFilter.FormatsOf(results))}|{results.Albums.Any(a => a.Total is > 0)}";

    // The chips of the filters: a press on «Источник» or «Формат» opens the list of what the results have; «Только полный альбом» toggles;
    // «Сбросить» is there only when something is chosen. Nothing is sent.
    private Control OnlineFilters(OnlineResults results)
    {
        var filter = _model.Filter;
        var source = new Chip(OnlineSearchTexts.FilterSource) { Name = "FilterSource" };
        var format = new Chip(OnlineSearchTexts.FilterFormat) { Name = "FilterFormat" };
        var full = new Chip(OnlineSearchTexts.FilterFullAlbum, filter.FullAlbumOnly) { Name = "FilterFullAlbum" };
        var reset = new Chip(OnlineSearchTexts.FilterReset) { Name = "FilterReset", IsVisible = filter.Active };
        Dropdown(source, filter.Source is { } chosen ? OnlineSearchTexts.FilterSource + ": " + _model.SourceName(chosen) : OnlineSearchTexts.FilterSource,
            filter.Source is not null);
        Dropdown(format, filter.Format is { } family ? OnlineSearchTexts.FilterFormat + ": " + family : OnlineSearchTexts.FilterFormat, filter.Format is not null);
        source.SelectionChanged += _ =>
        {
            source.SetSelected(filter.Source is not null);
            ShowFilterChoices(OnlineSearchTexts.FilterSource, OnlineSearchTexts.AnySource,
                ResultFilter.SourcesOf(results).Select(id => (id, _model.SourceName(id))).ToList(), filter.Source,
                id => _model.SetFilter(_model.Filter with { Source = id }));
        };
        format.SelectionChanged += _ =>
        {
            format.SetSelected(filter.Format is not null);
            ShowFilterChoices(OnlineSearchTexts.FilterFormat, OnlineSearchTexts.AnyFormat,
                ResultFilter.FormatsOf(results).Select(f => (f, f)).ToList(), filter.Format,
                f => _model.SetFilter(_model.Filter with { Format = f }));
        };
        full.SelectionChanged += selected => _model.SetFilter(_model.Filter with { FullAlbumOnly = selected });
        reset.SelectionChanged += _ => _model.ResetFilter();
        var strip = new ChipStrip([source, format, full, reset]) { Name = "OnlineFilters" };
        strip.Role(MarginProperty, "Screen.Padding");
        return strip;
    }

    // A chip that opens a list: its label and the sign of the list, an icon (the text has no arrow).
    private static void Dropdown(Chip chip, string label, bool selected)
    {
        chip.Classes.Add("chip-select");
        chip.SpokenName = isSelected => isSelected ? string.Format(PocketMusic.Resources.Strings.ActionState, label, PocketMusic.Resources.Strings.Selected) : label;
        chip.SetSelected(selected);
        var icon = new PmIcon { Text = Icons.ExpandMore, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
        var text = Ui.Text(label);
        chip.UseChipForeground(text);
        chip.UseChipForeground(icon);
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        chip.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children = { text, icon },
        };
    }

    private void ShowFilterChoices(string title, string any, IReadOnlyList<(string Value, string Label)> options, string? current, Action<string?> choose)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host || Ui.Service<SnackbarQueue>() is not { } messages)
        {
            return;
        }

        var actions = new List<MenuAction>
        {
            new(any, current is null ? Icons.Check : Icons.FilterList, () =>
            {
                choose(null);
                return null;
            }),
        };
        foreach (var (value, label) in options)
        {
            var chosen = value;
            actions.Add(new MenuAction(label, current == value ? Icons.Check : Icons.FilterList, () =>
            {
                choose(chosen);
                return null;
            }));
        }

        host.Show(ActionMenu.Create(title, "", null, [actions], host, messages));
    }

    // The sheet of «Подробности» when the Soulseek server excluded a phrase of the query.
    private void ShowSoulseekSearchDetails()
    {
        if (this.FindAncestorOfType<SheetHost>() is { } host)
            host.Show(new BottomSheet(Ui.Paragraph(OnlineSearchTexts.SoulseekExcluded, "Title2"),
                Ui.Paragraph(Strings.Search_SoulseekExcludedText, "Body")));
    }

    // The albums of «Всё» are a shelf; its cards are kept between snapshots, so the shelf does not jump back when more albums arrive.
    private Control OnlineAlbumShelf(HashSet<string> used, IReadOnlyList<OnlineAlbumCard> albums)
    {
        if (_onlineShelf is null)
        {
            _onlineShelfCards = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(16, 0) };
            _onlineShelf = new ScrollViewer
            {
                Name = "AlbumShelf",
                Content = _onlineShelfCards,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
        }

        SyncChildren(_onlineShelfCards!, albums.Select(card =>
            Keep(used, "albumcard:" + card.Key, AlbumVersion(card), () => OnlineAlbumTile(card))).ToList());
        return _onlineShelf;
    }

    private static string AlbumVersion(OnlineAlbumCard card) =>
        $"{card.Raw.Ref}|{card.Raw.Title}|{card.Owned.State}|{card.Owned.Have}|{card.Owned.Total}|{card.Raw.ThumbnailUrl}|{AlbumSources(card)}";

    // An edition of several sources lists each with what it has: «Bandcamp · 12/12; Soulseek · FLAC · 12/12».
    private static string AlbumSources(OnlineAlbumCard card) => card.AllSources.Count > 1 || card.Raw.CopyOrigin is not null
        ? string.Join("; ", card.AllSources.Select(s => OnlineSearchTexts.AlbumSourceLine(s, card.Total)))
        : "";

    private Control OnlineAlbumTile(OnlineAlbumCard card)
    {
        var raw = card.Raw;
        var tile = new PocketMusic.DesignSystem.Controls.AlbumCard(raw.Title, AlbumLine(card), DateTimeOffset.MinValue, TimeProvider.System);
        if (card.AllSources.Any(source => source.Source == SourceIds.Bandcamp))
            tile.AddBadge(SourceIds.Bandcamp);
        if (card.AllSources.Any(source => source.CopyOrigin is not null))
            tile.WrapLabels();
        AutomationProperties.SetName(tile, AlbumPhrase(card));
        tile.Cover.Fallback = ArtworkPlaceholders.ForNetworkRelease(raw.Artists.FirstOrDefault(), raw.Title, raw.ReleaseType);
        LoadNetworkCover(tile, raw.ThumbnailUrl, 144, image => tile.Cover.Source = image);
        tile.Click += (_, _) => OpenAlbum(raw);
        return tile.WithMenu(() => ShowOnlineAlbumMenu(card));
    }

    private void ShowOnlineAlbumMenu(OnlineAlbumCard card)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host ||
            this.FindAncestorOfType<ShellView>()?.DataContext is not ShellViewModel { Snackbars: { } messages } shell)
            return;

        var actions = new List<MenuAction>
        {
            new(OnlineSearchTexts.Open, Icons.Album, () => { OpenAlbum(card.Raw); return null; }),
        };
        if (_model.Network is { } network)
            actions.Add(new(OnlineSearchTexts.OpenInSource, Icons.ChevronRight, () =>
            {
                network.OpenSource(NetworkDownloads.UrlOf(card.Raw));
                return null;
            }));
        var raw = card.Raw;
        actions.Add(FindElsewhere.Action(FindElsewhere.ForResult(raw), shell));
        host.Show(ActionMenu.Create(raw.Title, AlbumLine(card), null, [actions], host, messages,
            fallback: ArtworkPlaceholders.ForNetworkRelease(raw.Artists.FirstOrDefault(), raw.Title, raw.ReleaseType),
            loadCover: artwork => LoadNetworkCover(artwork, raw.ThumbnailUrl, artwork.Width, image => artwork.Source = image)));
    }

    // A release of SoundCloud says where it is from on the card (a Bandcamp card has its badge; the spoken phrase names every source).
    private static string AlbumSource(OnlineAlbumCard card) => card.Raw.Source == "SoundCloud" ? OnlineSearchTexts.SourceNameOf(card.Raw.Source) : "";

    private static string AlbumLine(OnlineAlbumCard card)
    {
        var sources = AlbumSources(card);
        var line = string.Join(" · ",
            new[] { card.Raw.Artists.FirstOrDefault() ?? "", OnlineSearchTexts.ReleaseKind(card.Raw.ReleaseType), card.Raw.Year?.ToString() ?? "",
                    sources.Length == 0 ? AlbumSource(card) : "", OnlineSearchTexts.OwnedLine(card.Owned) }
                .Where(p => p.Length > 0));
        return sources.Length > 0 ? line + "\n" + sources : line;
    }

    private static string AlbumPhrase(OnlineAlbumCard card) =>
        SearchTexts.SpeakAlbum(card.Raw.Title, card.Raw.Artists.FirstOrDefault() ?? "") + ", "
            + (AlbumSources(card) is { Length: > 0 } sources ? sources : OnlineSearchTexts.SourceLabel(card.Raw.Source))
            + (card.Owned.State == OwnedState.No ? "" : ", " + OnlineSearchTexts.OwnedLine(card.Owned));

    private async Task<Bitmap?> LoadTrackCoverAsync(TrackCard card, int size, bool cacheOnly, CancellationToken token)
    {
        var owned = card.Owned.TrackId is { } id ? await _model.Host.TrackArtworkHashAsync(id) : null;
        token.ThrowIfCancellationRequested();
        var cover = TrackCardCover.Pick(card, owned);
        if (cover.CollectionHash is { Length: > 0 } hash && await _model.Host.LoadCoverAsync(hash, size) is { } local)
            return local;

        token.ThrowIfCancellationRequested();
        if (cover.ThumbnailUrl is { } url && await ReadNetworkCoverAsync(url, size, cacheOnly, token) is { } thumbnail)
            return thumbnail;

        token.ThrowIfCancellationRequested();
        if (cover.Artist is not { } artist || cover.Album is not { } album ||
            await _model.FindAlbumCoverAsync(artist, album, cacheOnly, token) is not { } path)
            return null;

        return await Task.Run(() =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                return Bitmap.DecodeToWidth(stream, size);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }, token);
    }

    private async Task<Bitmap?> ReadNetworkCoverAsync(string url, int size, bool cacheOnly, CancellationToken token, bool trimPadding = false)
    {
        if (await _model.LoadArtworkAsync(url, size, token, cacheOnly) is not { } bytes)
            return null;
        return await Task.Run(() => Decode(bytes, trimPadding), token);
    }

    private void LoadNetworkCover(Control visual, string? url, double sizeDp, Action<Bitmap?> set, bool trimPadding = false)
    {
        if (url is not null)
            LoadNetworkCover(visual, sizeDp, (size, cacheOnly, token) => ReadNetworkCoverAsync(url, size, cacheOnly, token, trimPadding), set);
    }

    // Load artwork near the viewport and release the bitmap on detach.
    private void LoadNetworkCover(Control visual, double sizeDp, Func<int, bool, CancellationToken, Task<Bitmap?>> read, Action<Bitmap?> set,
        bool cancelOutsideViewport = false)
    {
        Bitmap? bitmap = null;
        CancellationTokenSource? loading = null;
        Rect? viewport = null;
        var retryAfterLoad = false;
        var builtForFilter = _model.Filter.Active;
        var loadingCacheOnly = false;

        async Task Load()
        {
            using var mine = new CancellationTokenSource();
            loading = mine;
            loadingCacheOnly = builtForFilter || _model.Filter.Active;
            var scale = TopLevel.GetTopLevel(visual)?.RenderScaling ?? 1;
            try
            {
                if (await read((int)Math.Ceiling(sizeDp * scale), loadingCacheOnly, mine.Token) is { } image)
                {
                    if (loading == mine && !mine.IsCancellationRequested)
                    {
                        bitmap = image;
                        set(image);
                    }
                    else
                    {
                        image.Dispose();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The row left the screen or the search went away.
            }
            finally
            {
                if (loading == mine)
                {
                    loading = null;
                    if (retryAfterLoad)
                    {
                        retryAfterLoad = false;
                        TryLoad();
                    }
                }
            }
        }

        void TryLoad(bool reconnected = false)
        {
            if (bitmap is not null || !visual.IsAttachedToVisualTree() || !visual.IsEffectivelyVisible ||
                viewport is not { } current ||
                !InArtworkViewport(current, visual.Bounds.Size, _model.HasRestoredResults))
            {
                return;
            }

            if (loading is null)
            {
                Run(Load);
            }
            else if (reconnected || loading.IsCancellationRequested)
            {
                // Retry a cancelled load after the row re-enters, or a cache-only load after reconnecting.
                retryAfterLoad = true;
            }
        }

        void OnNetworkRestored()
        {
            if (!builtForFilter && !_model.Filter.Active && _model.HasRestoredResults)
            {
                TryLoad(reconnected: true);
            }
        }

        ViewLifetime.While(visual, () => _model.ArtworkNetworkRestored += OnNetworkRestored,
            () => _model.ArtworkNetworkRestored -= OnNetworkRestored);
        ViewLifetime.Observe(visual, _model, property =>
        {
            if (property == nameof(SearchViewModel.Filter) && _model.Filter.Active && !loadingCacheOnly && loading is { } active)
            {
                retryAfterLoad = true;
                active.Cancel();
            }
        });
        visual.EffectiveViewportChanged += (_, e) =>
        {
            viewport = e.EffectiveViewport;
            if (cancelOutsideViewport && !InArtworkViewport(e.EffectiveViewport, visual.Bounds.Size, _model.HasRestoredResults))
            {
                retryAfterLoad = false;
                loading?.Cancel();
                return;
            }
            TryLoad();
        };
        visual.DetachedFromVisualTree += (_, _) =>
        {
            viewport = null;
            retryAfterLoad = false;
            var cancelled = loading;
            loading = null;
            cancelled?.Cancel();
            set(null);
            bitmap?.Dispose();
            bitmap = null;
        };
    }

    // Restored results load within the viewport. Fresh results prefetch one extra viewport around it.
    private static bool InArtworkViewport(Rect viewport, Size size, bool visibleOnly)
    {
        if (visibleOnly)
        {
            return viewport.Width > 0 && viewport.Height > 0 && viewport.Intersects(new Rect(size));
        }

        if (viewport.Width <= 0 && viewport.Height <= 0)
        {
            return false;
        }

        var near = viewport.Inflate(new Thickness(viewport.Width, viewport.Height));
        return near.Intersects(new Rect(new Point(0, 0), size)) || size == default && near.Contains(new Point(0, 0));
    }

    // The bytes come from a server: a picture that cannot be read leaves the placeholder.
    private static Bitmap? Decode(byte[] bytes, bool trimPadding = false)
    {
        try
        {
            using var stream = new MemoryStream(trimPadding ? ArtistImagePadding.Trim(bytes) : bytes);
            return new Bitmap(stream);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static string TrackVersion(TrackCard card) =>
        $"{card.Primary.Ref}|{card.Primary.Raw.CopyOrigin}|{card.Primary.MatchesMusicLink}|{card.Primary.TargetIsrc}|{string.Join(',', card.Alternatives.Select(a => (a.Ref, a.Raw.CopyOrigin)))}|{card.HasBetterCopy}|{card.BetterReason}|{card.Owned.State}|{card.Owned.TrackId}|{card.Primary.Raw.DurationMs}|{card.Primary.Title}";

    private Control Keep(HashSet<string> used, string key, string version, Func<Control> make)
    {
        used.Add(key);
        if (_onlineRows.TryGetValue(key, out var kept) && kept.Version == version)
        {
            return kept.Control;
        }

        var made = make();
        _onlineRows[key] = (version, made);
        return made;
    }

    // The long lists of one kind, each with the rows of its section around the visible part.
    private readonly Dictionary<string, WindowedRows> _onlineLists = [];

    // A section of «Всё» holds a few rows as they are; the whole list of one kind (a search finds a thousand copies) builds only the rows
    // around the visible part: all of them at once stopped the app until the system closed it.
    private StackPanel OnlineSection(string title, IEnumerable<WindowedRow> rows, HashSet<string> used, bool few, SearchChip chip, bool more)
    {
        if (few)
        {
            return OnlineSection(title, rows.Select(row => Keep(used, row.Key, row.Version, row.Make)), chip, more);
        }

        if (!_onlineLists.TryGetValue(title, out var list))
        {
            list = _onlineLists[title] = new WindowedRows { Name = "OnlineRows" };
            list.ShiftedAbove += shift =>
            {
                if (list.IsAttachedToVisualTree() && _scroll.Offset.Y >= 1)
                {
                    _scroll.Offset = _scroll.Offset.WithY(Math.Max(0, _scroll.Offset.Y + shift));
                }
            };
        }

        list.SetRows(rows.ToList());
        return OnlineSection(title, [list], chip, more);
    }

    // One panel per section, kept: its heading stays (it changes only when «Показать все» appears) and its rows are brought in line with the snapshot.
    private StackPanel OnlineSection(string title, IEnumerable<Control> rows, SearchChip chip, bool more)
    {
        var rowList = rows.ToList();
        if (!_onlineSections.TryGetValue(title, out var section))
        {
            section = Section(title, more ? title : null, chip);
            section.Spacing = 0;
            _onlineSections[title] = section;
            _onlineMore[title] = more;
        }
        else if (_onlineMore[title] != more)
        {
            section.Children[0] = Heading(title, more ? title : null, more ? () => Run(() => _model.SelectChipAsync(chip)) : null);
            _onlineMore[title] = more;
        }

        var desired = new List<Control> { section.Children[0] };
        desired.AddRange(rowList);
        SyncChildren(section, desired);
        return section;
    }

    private static void SyncChildren(Panel panel, IReadOnlyList<Control> desired)
    {
        var children = panel.Children;
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < children.Count && ReferenceEquals(children[i], desired[i]))
            {
                continue;
            }

            var at = children.IndexOf(desired[i]);
            if (at >= 0)
            {
                children.Move(at, i);
            }
            else
            {
                children.Insert(i, desired[i]);
            }
        }

        while (children.Count > desired.Count)
        {
            children.RemoveAt(children.Count - 1);
        }
    }

    private static IEnumerable<Control> RowsOf(StackPanel section) =>
        section.Children.Skip(1).SelectMany(child => child is WindowedRows list ? list.Children : Enumerable.Repeat(child, 1));

    private string? KeyOfRow(Control row) => row.Parent is WindowedRows list ? list.KeyOf(row)
        : _onlineRows.FirstOrDefault(r => ReferenceEquals(r.Value.Control, row)).Key;

    // The first visible row and its position on the screen, including the space above the scroller.
    private (Control Row, double Top)? OnlineAnchor()
    {
        foreach (var section in _content.Children.OfType<StackPanel>().Where(p => p.Name?.StartsWith("Section", StringComparison.Ordinal) == true))
        {
            foreach (var row in RowsOf(section))
            {
                if (row.TranslatePoint(default, _scroll) is { } point && point.Y + row.Bounds.Height > 0 &&
                    row.TranslatePoint(default, this) is { } onScreen)
                {
                    return (row, onScreen.Y);
                }
            }
        }

        return null;
    }

    // More results arrived while the owner looks at the list: the rows that were shown stay where they were, whatever came above them.
    // At the top of the list, new results are placed without scrolling.
    private void UpdateOnlineInPlace()
    {
        if (_scroll.Offset.Y < 1)
        {
            BuildOnlineResults(_model.Shown!);
            _scroll.Offset = new Vector(_scroll.Offset.X, 0);
            return;
        }

        var anchor = OnlineAnchor();
        // A card that changed (a new copy, «Есть копия лучше») is a new control under the same key: the anchor follows the key.
        var anchorKey = anchor is { } a ? KeyOfRow(a.Row) : null;
        BuildOnlineResults(_model.Shown!);
        if (anchor is not { } kept)
        {
            return;
        }

        if (anchorKey is not null && _onlineLists.Values.FirstOrDefault(list => list.IsAttachedToVisualTree() && list.TopOf(anchorKey) is not null) is { } rows)
        {
            KeepInPlace(rows, anchorKey, kept.Top);
            return;
        }

        var row = anchorKey is not null && _onlineRows.TryGetValue(anchorKey, out var current) ? current.Control : kept.Row;
        _scroll.UpdateLayout();
        if (row.TranslatePoint(default, this) is { } now && Math.Abs(now.Y - kept.Top) > 0.5)
        {
            _scroll.Offset = new Vector(0, Math.Max(0, _scroll.Offset.Y + now.Y - kept.Top));
        }
    }

    private ResultAnchor? ReadOnlineAnchor() =>
        _onlineResultsShown && _scroll.Offset.Y >= 1 && OnlineAnchor() is { } anchor && KeyOfRow(anchor.Row) is { } key ? new(key, anchor.Top) : null;

    private void RestoreOnlineAnchor()
    {
        if (!_onlineResultsShown || _model.RestoredAnchor is not { } anchor)
        {
            return;
        }

        _model.RestoredAnchor = null;
        if (_onlineLists.Values.FirstOrDefault(list => list.IsAttachedToVisualTree() && list.TopOf(anchor.Key) is not null) is { } rows)
        {
            KeepInPlace(rows, anchor.Key, anchor.Top);
        }
    }

    // The row may have gone far from the visible part, where it is no control: the page first goes to where the row is expected, and then
    // corrects the place by the row itself.
    private void KeepInPlace(WindowedRows rows, string key, double top)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            _scroll.UpdateLayout();
            var now = rows.ControlOf(key) is { } control && control.TranslatePoint(default, this) is { } shown ? shown.Y
                : rows.TranslatePoint(new Point(0, rows.TopOf(key) ?? 0), this)?.Y;
            if (now is not { } y || Math.Abs(y - top) <= 0.5)
            {
                return;
            }

            _scroll.Offset = new Vector(0, Math.Max(0, _scroll.Offset.Y + y - top));
        }
    }

    private Control OnlineArtistRow(OnlineArtistCard card)
    {
        var raw = card.Raw;
        // One artist of several sources is one row that names them; one of several artists of MusicBrainz with the name says which.
        var source = string.Join(", ", card.AllSources.Select(r => OnlineSearchTexts.SourceLabel(r.Source)).Distinct());
        if (card.Detail is { Length: > 0 } detail)
            source = detail + " · " + source;
        var mark = raw.IsLabel ? Loc.Format(Strings.Search_LabelMark, source) : source;
        var phrase = (raw.IsLabel ? Loc.Format(Strings.Search_SpeakLabel, raw.Title) : SearchTexts.SpeakArtist(raw.Title)) + ", " + source;
        if (card.Owned.State != OwnedState.No)
        {
            mark += " · " + OnlineSearchTexts.OwnedArtist;
            phrase += ", " + OnlineSearchTexts.OwnedArtist;
        }
        // An account found only in SoundCloud opens its own page; any other row opens the common discography of every catalog that knows the
        // artist, anchored on its YouTube Music copy, else its Bandcamp page, whichever source answered first.
        var anchor = card.AllSources.FirstOrDefault(r => r.Source == "YouTubeMusic") ?? card.AllSources.FirstOrDefault(r => r.Source == SourceIds.Bandcamp)
            ?? raw;
        var soundCloudOnly = card.Mbid is null && card.AllSources.All(r => r.Source == "SoundCloud");
        var fallback = card.Placeholder;
        return ObjectRow(raw.Title, mark, phrase, null, true, () => _model.Host.Open(soundCloudOnly
            ? new SoundCloudAccountRef(raw.Id, raw.Title, raw.ThumbnailUrl) { ArtistPlaceholder = fallback }
            // Disambiguated rows share the same source results. Only the MusicBrainz ID identifies the chosen artist.
            : new NetworkArtistRef(card.Mbid is null ? anchor.Id : null, raw.Title, anchor.ThumbnailUrl ?? raw.ThumbnailUrl,
                anchor.Source, card.Mbid) { ArtistPlaceholder = fallback }),
            networkCover: raw.ThumbnailUrl, fallback: fallback);
    }

    private Control OnlineAlbumRow(OnlineAlbumCard card)
    {
        var raw = card.Raw;
        return ObjectRow(raw.Title, AlbumLine(card), AlbumPhrase(card), null, false, () => OpenAlbum(raw), networkCover: raw.ThumbnailUrl,
            badge: raw.Source == SourceIds.Bandcamp ? SourceIds.Bandcamp : null,
            fallback: ArtworkPlaceholders.ForNetworkRelease(raw.Artists.FirstOrDefault(), raw.Title, raw.ReleaseType),
            menu: () => ShowOnlineAlbumMenu(card), wrapSubtitle: card.AllSources.Any(source => source.CopyOrigin is not null));
    }

    // A release of YouTube Music, Bandcamp or SoundCloud (an album or a set) opens its album page; only that page's button leads to the site.
    private void OpenAlbum(RawResult raw) =>
        _model.Host.Open(new NetworkAlbumRef(raw.Id, raw.Title, raw.Artists.FirstOrDefault(), raw.Source, raw.ArtistId, raw.ThumbnailUrl));

    // The button at the end of a card acts on the primary copy that the card shows at this moment.
    private void OnDownloadButton(TrackCard card, NetworkDownloadState state)
    {
        switch (state.Phase)
        {
            case NetworkPhase.Idle when _model.Network is { } network:
                var copy = card.Primary;
                Run(() => network.DownloadAsync(copy, card.Alternatives));
                break;
            case NetworkPhase.Choice:
                ShowChoice(card);
                break;
            case NetworkPhase.Held when state.JobId is { } held:
                _model.Network?.AskMobile(held);
                break;
            case NetworkPhase.Blocked:
                _model.Network?.OpenDownloads();
                break;
            case NetworkPhase.Done when state.TrackId is { } track:
                Run(() => _model.PlayOwnedAsync(track));
                break;
        }
    }

    private void ShowChoice(TrackCard card)
    {
        if (_model.Network is not { } network || network.JobOf(card) is not { } job || this.FindAncestorOfType<SheetHost>() is not { } host)
        {
            return;
        }

        host.Show(CandidateSheet.Create(host, card.Primary.Title, DownloadCandidates.Read(job.CandidatesJson), Ui.Service<ICandidatePreview>(),
            candidate => network.ChooseAsync(job.Id, candidate), () => network.RejectAsync(job.Id)));
    }

    private void ShowTrackActions(TrackCard card) => ShowCopyActions(card, card.Primary);

    // The menu of a copy; the copy is the one the owner touched, not the one a later snapshot may prefer.
    private void ShowCopyActions(TrackCard card, NormalizedCopy copy)
    {
        var shell = this.FindAncestorOfType<ShellView>()?.DataContext as ShellViewModel;
        if (this.FindAncestorOfType<SheetHost>() is not { } host || (shell?.Snackbars ?? Ui.Service<SnackbarQueue>()) is not { } messages)
        {
            return;
        }

        var network = _model.Network;
        var owned = card.Owned.State == OwnedState.Yes;
        var artist = copy.Artists.FirstOrDefault();
        var soundCloud = copy.Raw.Source == "SoundCloud";
        var available = NetworkSearchActions.CanDownload(copy);
        var actions = new List<MenuAction>
        {
            new(OnlineSearchTexts.Download, Icons.Download, () =>
            {
                Run(() => network!.DownloadAsync(copy, card.Alternatives));
                return null;
            }, network is not null && !owned && available),
            // Without a fragment of its own (Soulseek) the card plays the fragment of another copy of it, and says its source.
            new(OnlineSearchTexts.Preview, Icons.PlayArrow, () =>
            {
                Run(() => network!.PreviewCardAsync(card, copy));
                return null;
            }, network is not null && network.PreviewCopyOf(card, copy) is not null),
            new(OnlineSearchTexts.AddToWishlist, Icons.Favorite, () =>
            {
                Run(() => network!.AddToWishlistAsync(copy));
                return null;
            }, network is not null && !owned),
            new(OnlineSearchTexts.CopiesCaption(card.Alternatives.Count), Icons.LibraryMusic, () =>
            {
                ShowCopies(card);
                return null;
            }, card.Alternatives.Count > 0 && ReferenceEquals(copy, card.Primary)),
            new(OnlineSearchTexts.OpenBandcamp, Icons.ChevronRight, () =>
            {
                network?.OpenSource(copy.Raw.ReleaseUrl ?? copy.Raw.Url);
                return null;
            }, copy.Raw.StreamAvailable == false && copy.Raw.Url is not null),
            // The original of the uploader is only on the site, for a signed-in user: the page opens in the browser.
            new(OnlineSearchTexts.OpenInSoundCloud, Icons.Share, () =>
            {
                network?.OpenPage(copy.Raw.PageUrl);
                return null;
            }, soundCloud && copy.Raw.OriginalOnSite && copy.Raw.PageUrl is not null),
            FindElsewhere.Action(FindElsewhere.ForResult(copy.Raw, artist, copy.Title), shell),
            new(soundCloud ? OnlineSearchTexts.ToAccount : OnlineSearchTexts.ToArtist, Icons.Person, () =>
            {
                Run(() => _model.OpenCopyArtistAsync(copy.Raw, artist));
                return null;
            }, copy.Raw.ArtistId is not null),
            // A channel upload or a reserve result has no page of the artist; the name that was recovered goes to the explicit search.
            new(OnlineSearchTexts.FindArtist, Icons.Person, () =>
            {
                Run(() => _model.FindArtistAsync(artist));
                return null;
            }, copy.Raw.ArtistId is null && !string.IsNullOrWhiteSpace(artist)),
        };
        if (copy.Raw.Soulseek is { } soulseek)
        {
            actions.Add(new(Strings.Search_PeerFolder, Icons.LibraryMusic, () =>
            {
                _model.Host.Open(new SoulseekFolderRef(soulseek.Hit));
                return null;
            }));
            actions.Add(new(Strings.Search_Details, Icons.Info, () =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => SoulseekResultDetails.Show(host, soulseek));
                return null;
            }));
        }
        var subtitle = CopySubtitle(copy, artist);
        if (OnlineSearchTexts.CopyOriginLabel(copy.Raw) is { } origin)
            subtitle += " · " + origin;
        host.Show(ActionMenu.Create(copy.Title, subtitle, null, [actions], host, messages,
            fallback: NetworkTrackRow.Placeholder(copy.Raw),
            loadCover: artwork => LoadNetworkCover(artwork, copy.Raw.ThumbnailUrl, artwork.Width, image => artwork.Source = image)));
    }

    // The source and the artist (for Bandcamp, that a purchase is needed); for SoundCloud also why the copy cannot be had, or that the original of the uploader is on the site.
    private static string CopySubtitle(NormalizedCopy copy, string? artist)
    {
        if (copy.Raw.Soulseek is { } soulseek)
            return string.Join(" · ", new[] { SourceIds.Soulseek, artist, SoulseekResultDetails.Info(soulseek) }.OfType<string>());
        var line = string.Join(" · ", new[]
        {
            OnlineSearchTexts.SourceLabel(copy.Raw.Source), artist ?? "", copy.Raw.StreamAvailable == false ? OnlineSearchTexts.BandcampPurchase : "",
        }.Where(p => p.Length > 0));
        var note = OnlineSearchTexts.RestrictionText(copy.Raw.Restriction)
            ?? (copy.Raw.Source == "SoundCloud" && copy.Raw.OriginalOnSite ? OnlineSearchTexts.OriginalOnSite : null);
        return note is null ? line : line + "\n" + note;
    }

    private void ShowCopies(TrackCard card)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
        {
            return;
        }

        var body = new StackPanel { Name = "CopyList", Spacing = 4 };
        foreach (var copy in card.Alternatives)
        {
            var item = copy;
            var text = OnlineSearchTexts.CopyLine(item);
            // The title line and the facts of the copy: the source, the format, the size, the duration, the slot or queue of a peer.
            var facts = OnlineSearchTexts.CopyFacts(item);
            var lines = new StackPanel { Children = { Ui.Text(text, "Body", 2), Ui.Text(facts, "Caption", 2) } };
            text = text + ". " + facts;
            if (OnlineSearchTexts.CopyOriginLabel(item.Raw) is { } origin)
            {
                lines.Children.Add(Ui.Text(origin, "Caption"));
                text += ". " + origin;
            }
            var option = new ItemSurface
            {
                Name = "CopyOption",
                Content = lines,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 56,
            };
            AutomationProperties.SetName(option, text);
            option.Click += (_, _) =>
            {
                host.TryCloseTop();
                ShowCopyActions(card, item);
            };
            body.Children.Add(option);
        }

        var heading = Ui.Text(OnlineSearchTexts.OtherCopiesTitle, "Title2");
        heading.Name = "CopiesSheetTitle";
        host.Show(new BottomSheet(heading, body));
    }
}
