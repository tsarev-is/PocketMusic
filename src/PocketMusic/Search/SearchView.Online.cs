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
        _modeCollection = ModeSegment(OnlineSearchTexts.ModeCollection, "SearchModeCollection", SearchMode.Collection);
        _modeNetwork = ModeSegment(OnlineSearchTexts.ModeFindAndDownload, "SearchModeNetwork", SearchMode.FindAndDownload);
        var bar = new UniformGrid { Name = "SearchModes", Columns = 2, Margin = new Thickness(16, 8, 16, 0), Children = { _modeCollection, _modeNetwork } };
        AutomationProperties.SetName(bar, OnlineSearchTexts.ModeName);
        _modeBar = bar;
        return bar;
    }

    private Button ModeSegment(string label, string name, SearchMode mode)
    {
        var button = Ui.Button(label, () => Run(() => _model.SelectModeAsync(mode)), "secondary");
        button.Name = name;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.MinHeight = 48;
        return button;
    }

    private void ShowMode()
    {
        _modeBar!.IsVisible = _model.OnlineAvailable;
        SetSelected(_modeCollection!, !_model.InOnline);
        SetSelected(_modeNetwork!, _model.InOnline);
        _chips[4].IsVisible = !_model.InOnline;
        _field.SetMode(_model.InOnline);
    }

    private static void SetSelected(Button button, bool selected)
    {
        button.Classes.Set("primary", selected);
        button.Classes.Set("secondary", !selected);
        AutomationProperties.SetItemStatus(button, selected ? "выбрано" : "");
    }

    // The screen of the mode «Найти и скачать».
    private void BuildOnline()
    {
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
                if (_model.Online is { } collecting && collecting.Sources.Any(s => s.Name == SourceIds.Soulseek))
                    _content.Children.Add(OnlineStatusRow(collecting.Sources));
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
            default:
                BuildOnlineResults(_model.Online!);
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
                lines.Children.Add(Ui.Button("Подробности", ShowSoulseekSearchDetails));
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
        var chip = _model.Chip;
        var all = chip is not (SearchChip.Artists or SearchChip.Albums or SearchChip.Tracks);

        // The line of the sources: the icon and what the source found, or that it is still answering or does not answer.
        if (results.Sources.Count > 0)
        {
            var status = string.Join("  ", results.Sources.Select(OnlineSearchTexts.StatusLine));
            desired.Add(Keep(used, "status", status, () => OnlineStatusRow(results.Sources)));
        }

        if ((all || chip == SearchChip.Artists) && results.Artists.Count > 0)
        {
            var shown = all ? results.Artists.Take(OnlineArtistsInAll).ToList() : results.Artists;
            desired.Add(OnlineSection(OnlineSearchTexts.Artists, shown.Select(card =>
                Keep(used, "artist:" + card.Raw.Ref, $"{card.Raw.Title}|{card.Owned.State}", () => OnlineArtistRow(card))),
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
                    Keep(used, "album:" + card.Raw.Ref, AlbumVersion(card), () => OnlineAlbumRow(card))), SearchChip.Albums, false));
            }
        }

        if ((all || chip == SearchChip.Tracks) && results.Tracks.Count > 0)
        {
            var shown = all ? results.Tracks.Take(OnlineTracksInAll).ToList() : results.Tracks;
            desired.Add(OnlineSection(OnlineSearchTexts.Tracks, OnlineTrackRows(used, shown),
                SearchChip.Tracks, all && results.Tracks.Count > shown.Count));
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

    private IEnumerable<Control> OnlineTrackRows(HashSet<string> used, IReadOnlyList<TrackCard> cards)
    {
        foreach (var group in cards.GroupBy(card => (Folder: card.Primary.Raw.Soulseek is null ? null : card.Primary.Raw.AlbumId,
                     Track: card.Primary.Raw.Soulseek is not null && card.Primary.Raw.AlbumId is not null ? null : card.ClusterId)))
        {
            if (group.Key.Folder is { } folder && group.Skip(1).Any() &&
                group.First().Primary.Raw is { Soulseek: { } source } raw)
            {
                var title = raw.Album ?? SoulseekPaths.Name(SoulseekPaths.ReleaseFolder(source.Hit.File.Path));
                var hasTitle = !string.IsNullOrWhiteSpace(title);
                yield return Keep(used, "peer-folder:" + folder, title, () => new SettingsRow(hasTitle ? title : "Папка пира",
                    activate: () => _model.Host.Open(new SoulseekFolderRef(source.Hit)))
                {
                    Name = "SoulseekFolderGroup",
                    Description = source.Hit.Peer.Name,
                    Value = hasTitle ? "Папка пира" : null,
                    Margin = new Thickness(16, 0),
                });
            }

            foreach (var card in group)
                yield return Keep(used, "track:" + card.ClusterId, TrackVersion(card), () => OnlineTrackRow(card));
        }
    }

    private Control OnlineTrackRow(TrackCard card)
    {
        var row = new NetworkTrackRow(card, _model.Network, ShowTrackActions, OnDownloadButton);
        LoadNetworkCover(row, card.Primary.Raw.ThumbnailUrl, 48, image => row.Cover.Source = image);
        return row;
    }

    private Control OnlineStatusRow(IReadOnlyList<SourceState> sources)
    {
        var row = new WrapPanel { Margin = new Thickness(16, 0), Name = "OnlineSourceStatus" };
        foreach (var source in sources)
        {
            var glyph = source.Status switch
            {
                SourceStatus.Searching => Icons.Search,
                SourceStatus.Failed => Icons.CloudOff,
                _ => Icons.CheckCircle,
            };
            var icon = new PmIcon { Text = glyph, FontSize = 16 };
            icon.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            var item = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 6, Margin = new Thickness(0, 0, 12, 4) };
            item.Place(icon, 0);
            var status = Ui.Paragraph(OnlineSearchTexts.StatusLine(source), "Subhead");
            if (source.Failure == SourceFailure.ExcludedPhrase)
                item.Place(new StackPanel { Children = { status, Ui.Button("Подробности", ShowSoulseekSearchDetails) } }, 1);
            else
                item.Place(status, 1);
            row.Children.Add(item);
        }

        AutomationProperties.SetLiveSetting(row, AutomationLiveSetting.Polite);
        return row;
    }

    private void ShowSoulseekSearchDetails()
    {
        if (this.FindAncestorOfType<SheetHost>() is { } host)
            host.Show(new BottomSheet(Ui.Paragraph("Soulseek не ищет по этому запросу", "Title2"),
                Ui.Paragraph("Сервер Soulseek исключил часть запроса. Измените запрос и попробуйте снова.", "Body")));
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
            Keep(used, "albumcard:" + card.Raw.Ref, AlbumVersion(card), () => OnlineAlbumTile(card))).ToList());
        return _onlineShelf;
    }

    private static string AlbumVersion(OnlineAlbumCard card) =>
        $"{card.Raw.Title}|{card.Owned.State}|{card.Owned.Have}|{card.Owned.Total}|{card.Raw.ThumbnailUrl}";

    private Control OnlineAlbumTile(OnlineAlbumCard card)
    {
        var raw = card.Raw;
        var tile = new PocketMusic.DesignSystem.Controls.AlbumCard(raw.Title, AlbumLine(card), DateTimeOffset.MinValue, TimeProvider.System);
        if (raw.Source == SourceIds.Bandcamp)
            tile.AddBadge(SourceIds.Bandcamp);
        AutomationProperties.SetName(tile, AlbumPhrase(card));
        tile.Cover.Fallback = ArtworkPlaceholders.ForNetworkRelease(raw.Artists.FirstOrDefault(), raw.Title, raw.ReleaseType);
        LoadNetworkCover(tile, raw.ThumbnailUrl, 144, image => tile.Cover.Source = image);
        tile.Click += (_, _) => OpenAlbum(raw);
        tile.MenuRequested += () => ShowOnlineAlbumMenu(card);
        return tile;
    }

    private void ShowOnlineAlbumMenu(OnlineAlbumCard card)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host ||
            this.FindAncestorOfType<ShellView>()?.DataContext is not ShellViewModel { Snackbars: { } messages })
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
        host.Show(ActionMenu.Create(card.Raw.Title, AlbumLine(card), null, [actions], host, messages));
    }

    // A release of SoundCloud says where it is from on the card (a Bandcamp card has its badge; the spoken phrase names every source).
    private static string AlbumSource(OnlineAlbumCard card) => card.Raw.Source == "SoundCloud" ? OnlineSearchTexts.SourceNameOf(card.Raw.Source) : "";

    private static string AlbumLine(OnlineAlbumCard card) => string.Join(" · ",
        new[] { card.Raw.Artists.FirstOrDefault() ?? "", OnlineSearchTexts.ReleaseKind(card.Raw.ReleaseType), card.Raw.Year?.ToString() ?? "", AlbumSource(card),
            OnlineSearchTexts.OwnedLine(card.Owned) }
            .Where(p => p.Length > 0));

    private static string AlbumPhrase(OnlineAlbumCard card) =>
        SearchTexts.SpeakAlbum(card.Raw.Title, card.Raw.Artists.FirstOrDefault() ?? "") + ", " + OnlineSearchTexts.SourceLabel(card.Raw.Source)
            + (card.Owned.State == OwnedState.No ? "" : ", " + OnlineSearchTexts.OwnedLine(card.Owned));

    // Covers of the network load while the row is on screen, from the memory of the screen or through the search that was started;
    // a row asks for the size it shows, and the picture is released when the row leaves.
    private void LoadNetworkCover(Control visual, string? url, double sizeDp, Action<Bitmap?> set, bool trimPadding = false)
    {
        if (url is null)
        {
            return;
        }

        Bitmap? bitmap = null;
        CancellationTokenSource? cancellation = null;
        var version = 0;

        async Task Load()
        {
            var current = ++version;
            cancellation?.Cancel();
            var mine = cancellation = new CancellationTokenSource();
            var scale = TopLevel.GetTopLevel(visual)?.RenderScaling ?? 1;
            Bitmap? image = null;
            try
            {
                if (await _model.LoadArtworkAsync(url, (int)Math.Ceiling(sizeDp * scale), mine.Token) is { } bytes)
                {
                    image = await Task.Run(() => Decode(bytes, trimPadding), mine.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // The row left the screen or the search went away.
            }

            if (current != version || image is null)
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
            cancellation?.Cancel();
            set(null);
            bitmap?.Dispose();
            bitmap = null;
        };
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
        $"{card.Primary.Ref}|{string.Join(',', card.Alternatives.Select(a => a.Ref))}|{card.HasBetterCopy}|{card.Owned.State}|{card.Owned.TrackId}|{card.Primary.Raw.DurationMs}|{card.Primary.Title}";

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

    // The first row that is in the viewport and its distance from the top of it.
    private (Control Row, double Top)? OnlineAnchor()
    {
        foreach (var section in _content.Children.OfType<StackPanel>().Where(p => p.Name?.StartsWith("Section", StringComparison.Ordinal) == true))
        {
            foreach (var row in section.Children.Skip(1))
            {
                if (row.TranslatePoint(default, _scroll) is { } point && point.Y + row.Bounds.Height > 0)
                {
                    return (row, point.Y);
                }
            }
        }

        return null;
    }

    // More results arrived while the owner looks at the list: the rows that were shown stay where they were, whatever came above them.
    private void UpdateOnlineInPlace()
    {
        var anchor = OnlineAnchor();
        BuildOnlineResults(_model.Online!);
        if (anchor is not { } kept)
        {
            return;
        }

        _scroll.UpdateLayout();
        if (kept.Row.TranslatePoint(default, _scroll) is { } now && Math.Abs(now.Y - kept.Top) > 0.5)
        {
            _scroll.Offset = new Vector(0, Math.Max(0, _scroll.Offset.Y + now.Y - kept.Top));
        }
    }

    private Control OnlineArtistRow(OnlineArtistCard card)
    {
        var raw = card.Raw;
        var source = OnlineSearchTexts.SourceLabel(raw.Source);
        var mark = raw.IsLabel ? $"Лейбл · {source}" : source;
        var phrase = (raw.IsLabel ? $"Лейбл {raw.Title}" : SearchTexts.SpeakArtist(raw.Title)) + ", " + source;
        if (card.Owned.State != OwnedState.No)
        {
            mark += " · " + OnlineSearchTexts.OwnedArtist;
            phrase += ", " + OnlineSearchTexts.OwnedArtist;
        }
        // A SoundCloud account opens its own page; the artists of the other sources open the page of the network artist.
        return ObjectRow(raw.Title, mark, phrase, null, true, () => _model.Host.Open(raw.Source == "SoundCloud"
            ? new SoundCloudAccountRef(raw.Id, raw.Title, raw.ThumbnailUrl)
            : new NetworkArtistRef(raw.Id, raw.Title, raw.ThumbnailUrl, raw.Source)), networkCover: raw.ThumbnailUrl,
            fallback: PlaceholderArt.Artist);
    }

    private Control OnlineAlbumRow(OnlineAlbumCard card)
    {
        var raw = card.Raw;
        return ObjectRow(raw.Title, AlbumLine(card), AlbumPhrase(card), null, false, () => OpenAlbum(raw), networkCover: raw.ThumbnailUrl,
            badge: raw.Source == SourceIds.Bandcamp ? SourceIds.Bandcamp : null,
            fallback: ArtworkPlaceholders.ForNetworkRelease(raw.Artists.FirstOrDefault(), raw.Title, raw.ReleaseType));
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
        if (this.FindAncestorOfType<SheetHost>() is not { } host || Ui.Service<SnackbarQueue>() is not { } messages)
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
            new(OnlineSearchTexts.OpenBandcamp, Icons.ChevronRight, () =>
            {
                network?.OpenSource(copy.Raw.ReleaseUrl ?? copy.Raw.Url);
                return null;
            }, copy.Raw.StreamAvailable == false && copy.Raw.Url is not null),
            new(OnlineSearchTexts.Preview, Icons.PlayArrow, () =>
            {
                Run(() => network!.PreviewAsync(copy));
                return null;
            }, network is not null && network.CanPreview(copy)),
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
            // The original of the uploader is only on the site, for a signed-in user: the page opens in the browser.
            new(OnlineSearchTexts.OpenInSoundCloud, Icons.Share, () =>
            {
                network?.OpenPage(copy.Raw.PageUrl);
                return null;
            }, soundCloud && copy.Raw.OriginalOnSite && copy.Raw.PageUrl is not null),
            new(OnlineSearchTexts.ToArtist, Icons.Person, () =>
            {
                _model.Host.Open(new NetworkArtistRef(copy.Raw.ArtistId!, artist ?? "", Source: copy.Raw.Source));
                return null;
            }, copy.Raw.ArtistId is not null && !soundCloud),
            new(OnlineSearchTexts.ToAccount, Icons.Person, () =>
            {
                _model.Host.Open(new SoundCloudAccountRef(copy.Raw.ArtistId!, ""));
                return null;
            }, copy.Raw.ArtistId is not null && soundCloud),
            // A channel upload or a reserve result has no page of the artist; the name that was recovered goes to the explicit search.
            new(OnlineSearchTexts.FindArtist, Icons.Person, () =>
            {
                Run(() => _model.FindArtistAsync(artist));
                return null;
            }, copy.Raw.ArtistId is null && !string.IsNullOrWhiteSpace(artist)),
        };
        if (copy.Raw.Soulseek is { } soulseek)
        {
            actions.Add(new("Папка пира", Icons.LibraryMusic, () =>
            {
                _model.Host.Open(new SoulseekFolderRef(soulseek.Hit));
                return null;
            }));
            actions.Add(new("Подробности", Icons.Info, () =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => SoulseekResultDetails.Show(host, soulseek));
                return null;
            }));
        }
        host.Show(ActionMenu.Create(copy.Title, CopySubtitle(copy, artist), null, [actions], host, messages, NetworkTrackRow.Placeholder(copy.Raw)));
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
            var option = new Button
            {
                Content = Ui.Text(text, "Body", 2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = 56,
            };
            option.Classes.Add("row");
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
