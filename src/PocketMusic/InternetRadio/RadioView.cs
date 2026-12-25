using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.InternetRadio;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.InternetRadio;

/// <summary>
/// The page «Радио»: without the consent its explanation and «Включить интернет-радио»; with it the search with the genre chips and the
/// country, «Добавить по ссылке», the segments «Избранные» and «Недавние», and the rows of the stations with their ⋮. The rows are a
/// virtualized list brought up to date row by row; the logos are read once each, decoded off the UI thread and kept in a small cache that
/// is released when the page leaves the screen.
/// </summary>
internal sealed class RadioView : UserControl
{
    private const int GenreChips = 12;
    private const int LogoCacheSize = 64;
    private const int PageAhead = 5;

    private readonly RadioViewModel _model;
    private readonly Action? _openSettings;
    private readonly StackPanel _off;
    private readonly DockPanel _on;
    private readonly SearchField _search = new("RadioSearch", RadioTexts.Search);
    private readonly ContentControl _genres = new() { Name = "RadioGenres" };
    private readonly SettingsRow _country;
    private readonly ContentControl _segments = new() { Name = "RadioSegments" };
    private readonly ObservableCollection<StationItem> _items = [];
    private readonly RowListBox _list;
    private readonly ProgressIndicator _loading = new() { Name = "RadioLoading", IsVisible = false, Margin = new Thickness(16, 8) };
    private readonly ContentControl _empty = new() { Name = "RadioEmpty", IsVisible = false, Margin = new Thickness(16, 24) };
    private readonly EmptyState _unavailable;
    private readonly Dictionary<string, LinkedListNode<(string Key, Bitmap Bitmap)>> _logos = [];
    private readonly LinkedList<(string Key, Bitmap Bitmap)> _logoOrder = new();
    private readonly Dictionary<string, Task<Bitmap?>> _logoLoads = [];
    private CancellationTokenSource _lifetime = new();
    private string? _genreState;
    private RadioSegment? _segmentState;
    private (string Title, string Text)? _emptyState;
    private bool _scheduled;

    // A row of the list: equal items look the same, so an unchanged station keeps its row.
    private sealed record StationItem(RadioStation Station, bool Playing);

    /// <summary>
    /// Creates the page.
    /// </summary>
    /// <param name="model">
    /// The section.
    /// </param>
    /// <param name="openSettings">
    /// Opens «Внешние сервисы» for «Изменить» of «Радио только по Wi-Fi».
    /// </param>
    internal RadioView(RadioViewModel model, Action? openSettings = null)
    {
        _model = model;
        _openSettings = openSettings;
        var explanation = Ui.Text(RadioTexts.Explanation, "Body", 12);
        explanation.Name = "RadioExplanation";
        var turnOn = Ui.Button(RadioTexts.TurnOnRadio, ShowConsent, "primary");
        turnOn.Name = "RadioTurnOn";
        _off = new StackPanel { Name = "RadioOff", Spacing = 16, Margin = new Thickness(16, 8), Children = { explanation, turnOn } };

        _search.Box.TextChanged += (_, _) => model.SetQuery(_search.Box.Text ?? "");
        _search.Submitted += () =>
        {
            model.SetQuery(_search.Box.Text ?? "");
            _ = model.SearchAsync();
        };
        _country = new SettingsRow(RadioTexts.Country, Strings.SettingsChoice, ShowCountries) { Name = "RadioCountry" };
        var add = new SettingsRow(RadioTexts.AddByLink, Strings.SettingsOpen, ShowAddLink) { Name = "RadioAddByLink", IsVisible = model.CanAddLink };
        _unavailable = new EmptyState(Icons.CloudOff, RadioTexts.CatalogUnavailable, "", RadioTexts.Retry, new RelayCommand(() => _ = model.RetryAsync()))
        {
            Name = "RadioCatalogUnavailable",
            IsVisible = false,
            Margin = new Thickness(16, 8),
        };
        var top = new StackPanel { Spacing = 8, Children = { _search, _genres, new StackPanel { Margin = new Thickness(16, 0), Children = { _country, add } }, _segments } };
        _list = new RowListBox
        {
            Name = "RadioStations",
            ItemsSource = _items,
            ItemTemplate = new FuncDataTemplate<StationItem>((item, _) => item is null ? null : Row(item)),
        };
        // The next page is asked when one of the last rows comes into view.
        _list.ContainerPrepared += (_, e) =>
        {
            if (e.Index >= _items.Count - PageAhead)
                Dispatcher.UIThread.Post(() => _ = _model.MoreAsync());
        };
        var area = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(_unavailable, 0);
        var rows = new Panel { Children = { _list, _empty } };
        Grid.SetRow(rows, 1);
        Grid.SetRow(_loading, 2);
        area.Children.Add(_unavailable);
        area.Children.Add(rows);
        area.Children.Add(_loading);
        _on = new DockPanel { Name = "RadioOn" };
        DockPanel.SetDock(top, Dock.Top);
        _search.Box.FocusOnOpen(_on);
        _on.Children.Add(top);
        _on.Children.Add(area);
        // One scroll area: with a large font the search, the filters and the notice may take the whole page, so they scroll with the
        // stations. The list does not scroll by itself and makes only the rows in the visible part of the page.
        ScrollViewer.SetVerticalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        var page = new ScrollViewer { Name = "RadioPage", Content = new Panel { Children = { _off, _on } }, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Content = SettingsLayout.PageWithContent(RadioTexts.Section, page);

        AttachedToVisualTree += (_, _) =>
        {
            _lifetime = new CancellationTokenSource();
            model.PropertyChanged += OnModelChanged;
            Render();
            model.Open();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= OnModelChanged;
            model.Close();
            Release();
        };
    }

    private void OnModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Schedule();

    // Changes that come together (a page of the search, the favourites) render once.
    private void Schedule()
    {
        if (_scheduled)
            return;
        _scheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scheduled = false;
            if (this.IsAttachedToVisualTree())
                Render();
        });
    }

    private void Render()
    {
        var on = _model.IsOn;
        _off.IsVisible = !on;
        _on.IsVisible = on;
        if (!on)
        {
            _items.Clear();
            return;
        }

        _search.SetText(_model.Query);
        var genres = string.Join('\n', _model.Tags.Take(GenreChips).Select(t => t.Name)) + "\n=" + _model.Genre;
        if (genres != _genreState)
        {
            _genreState = genres;
            _genres.Content = GenreStrip();
        }

        _country.Value = _model.CountryLabel;
        _segments.IsVisible = !_model.IsSearching;
        RadioSegment? segment = _model.IsSearching ? null : _model.Segment;
        if (segment != _segmentState)
        {
            _segmentState = segment;
            _segments.Content = segment is null ? null : SegmentStrip();
        }

        var shown = _model.Shown;
        var playing = _model.PlayingKey;
        KeyedRows.Apply(_items, shown.Select(s => new StationItem(s, s.Key == playing)).ToList(), item => item.Station.Key);
        _list.IsVisible = shown.Count > 0;
        _loading.IsVisible = _model.IsLoading;
        _unavailable.IsVisible = _model.IsSearching && _model.IsCatalogUnavailable || _model.AreFiltersUnavailable;
        // When the next page did not come, the notice stands where it was expected, not above everything that was scrolled through.
        Grid.SetRow(_unavailable, _model.IsSearching && _model.IsCatalogUnavailable && shown.Count > 0 ? 2 : 0);
        var empty = shown.Count == 0 && !_model.IsLoading && !(_model.IsSearching && _model.IsCatalogUnavailable);
        _empty.IsVisible = empty;
        if (empty)
        {
            var state = _model.IsSearching ? (RadioTexts.NothingFoundTitle, RadioTexts.NothingFoundText)
                : _model.Segment == RadioSegment.Favorites ? (RadioTexts.NoFavoritesTitle, RadioTexts.NoFavoritesText)
                : (RadioTexts.NoRecentTitle, RadioTexts.NoRecentText);
            if (state != _emptyState)
            {
                _emptyState = state;
                _empty.Content = new EmptyState(Icons.Speaker, state.Item1, state.Item2);
            }
        }
    }

    private ChipStrip GenreStrip()
    {
        var chips = new List<Control> { Chip(RadioTexts.AnyGenre, _model.Genre is null, () => _ = _model.SelectGenreAsync(null)) };
        var tags = _model.Tags.Take(GenreChips).Select(t => t.Name).ToList();
        if (_model.Genre is { } chosen && !tags.Contains(chosen))
            tags.Insert(0, chosen);
        chips.AddRange(tags.Select(tag => Chip(tag, tag == _model.Genre, () => _ = _model.SelectGenreAsync(tag == _model.Genre ? null : tag))));
        return Strip(chips);
    }

    private ChipStrip SegmentStrip() => Strip(
    [
        Chip(RadioTexts.Favorites, _model.Segment == RadioSegment.Favorites, () => _model.Segment = RadioSegment.Favorites),
        Chip(RadioTexts.Recent, _model.Segment == RadioSegment.Recent, () => _model.Segment = RadioSegment.Recent),
    ]);

    private static ChipStrip Strip(IEnumerable<Control> chips)
    {
        var strip = new ChipStrip(chips);
        ((StackPanel)strip.Content!).Margin = new Thickness(16, 0);
        return strip;
    }

    private static Chip Chip(string label, bool selected, Action click)
    {
        var chip = new Chip(label, selected);
        chip.SelectionChanged += _ => click();
        return chip;
    }

    private ItemRow Row(StationItem item)
    {
        var station = item.Station;
        var logo = new Artwork(ArtworkSize.Row);
        logo.Placeholder.Text = Icons.Speaker;
        if (CachedLogo(station.Key) is { } known)
            logo.Source = known;
        else if (station.FaviconUrl is not null)
            _ = ShowLogoAsync(station, logo);
        var details = RadioTexts.Details(station);
        var face = ItemRow.ArtworkAndLabels(logo, station.Name, item.Playing ? Join(RadioTexts.OnAir, details) : details);
        var more = Ui.IconButton(Icons.MoreVert, RadioTexts.More + " · " + station.Name, () => ShowMenu(station));
        return new ItemRow(RadioTexts.Speech(station, item.Playing), () => _ = _model.PlayAsync(station), face, more)
        {
            Name = "RadioStation." + station.Key,
        };
    }

    private static string Join(string a, string b) => string.IsNullOrEmpty(b) ? a : a + " · " + b;

    private Bitmap? CachedLogo(string key)
    {
        if (!_logos.TryGetValue(key, out var node))
            return null;
        _logoOrder.Remove(node);
        _logoOrder.AddFirst(node);
        return node.Value.Bitmap;
    }

    private async Task ShowLogoAsync(RadioStation station, Artwork target)
    {
        if (!_logoLoads.TryGetValue(station.Key, out var load))
        {
            load = LoadLogoAsync(station, _lifetime.Token);
            if (!load.IsCompleted)
                _logoLoads[station.Key] = load;
        }

        if (await load is { } bitmap && target.IsAttachedToVisualTree())
            target.Source = bitmap;
    }

    // One reading of a logo however many rows ask for it; the picture is decoded off the UI thread.
    private async Task<Bitmap?> LoadLogoAsync(RadioStation station, CancellationToken token)
    {
        try
        {
            var bytes = await _model.LogoAsync(station, token);
            if (bytes is null || token.IsCancellationRequested)
                return null;
            var bitmap = await Task.Run(() =>
            {
                using var stream = new MemoryStream(bytes);
                return Bitmap.DecodeToWidth(stream, 96);
            }, token);
            if (token.IsCancellationRequested)
            {
                bitmap.Dispose();
                return null;
            }

            Remember(station.Key, bitmap);
            return bitmap;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A logo that is not a picture, or a page that left the screen, leaves the placeholder.
            return null;
        }
        finally
        {
            if (!token.IsCancellationRequested)
                _logoLoads.Remove(station.Key);
        }
    }

    // The most recently shown logos are kept; an older one is let go (a row on the screen may still show it).
    private void Remember(string key, Bitmap bitmap)
    {
        if (_logos.ContainsKey(key))
            return;
        _logos[key] = _logoOrder.AddFirst((key, bitmap));
        while (_logoOrder.Count > LogoCacheSize)
        {
            var last = _logoOrder.Last!;
            _logoOrder.RemoveLast();
            _logos.Remove(last.Value.Key);
        }
    }

    // The page left the screen: the logo reads stop, the rows go and the kept pictures are released.
    private void Release()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        _items.Clear();
        _logoLoads.Clear();
        foreach (var (_, bitmap) in _logoOrder)
            bitmap.Dispose();
        _logoOrder.Clear();
        _logos.Clear();
    }

    private void ShowMenu(RadioStation station)
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var items = new StackPanel { Name = "RadioStationMenu" };
        var favorite = _model.FavoriteKeys.Contains(station.Key);
        items.Children.Add(new SettingsRow(favorite ? RadioTexts.RemoveFavorite : RadioTexts.ToFavorites, Strings.SettingsOpen, () =>
        {
            host.TryCloseTop();
            _ = _model.ToggleFavoriteAsync(station);
        }) { Name = "RadioToggleFavorite" });
        if (_model.HasSite(station))
        {
            items.Children.Add(new SettingsRow(RadioTexts.OpenSite, Strings.SettingsOpen, () =>
            {
                host.TryCloseTop();
                _model.OpenSite(station);
            }) { Name = "RadioOpenSite" });
        }

        host.Show(new BottomSheet(PlayerSheets.Header(station.Name), items) { Kind = SheetKind.Menu, IsBesideItsSubject = true });
    }

    private void ShowConsent()
    {
        if (this.FindAncestorOfType<SheetHost>() is { } host)
            host.Show(RadioConsentControls.Sheet(host, _model.Consent));
    }

    private void ShowCountries()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var options = new StackPanel { Name = "RadioCountries" };
        var phone = RadioTexts.PhoneCountry();
        var countries = _model.Countries.OrderByDescending(c => c.Code == phone)
            .ThenBy(c => RadioTexts.CountryName(c.Code, c.Name), StringComparer.Create(Core.Text.TextFormat.Current.Culture, false));
        options.Children.Add(Option(RadioTexts.AnyCountry, null));
        foreach (var country in countries)
            options.Children.Add(Option(RadioTexts.CountryName(country.Code, country.Name), country.Code));
        host.Show(new BottomSheet(SettingsLayout.Heading(RadioTexts.Country), new ScrollViewer { Content = options, MaxHeight = 480 }), _country.FocusTarget);

        RadioButton Option(string label, string? code)
        {
            var option = new RadioButton
            {
                Content = SettingsLayout.Text(label), IsChecked = _model.Country == code, GroupName = "RadioCountry", MinHeight = 48,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            option.Classes.Add("choice");
            AutomationProperties.SetName(option, label);
            option.Click += (_, _) =>
            {
                host.TryCloseTop();
                _ = _model.SelectCountryAsync(code);
            };
            return option;
        }
    }

    private void ShowAddLink()
    {
        if (this.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var link = new TextBox { Name = "RadioLinkInput", PlaceholderText = RadioTexts.LinkField };
        AutomationProperties.SetName(link, RadioTexts.LinkField);
        var name = new TextBox { Name = "RadioLinkName", PlaceholderText = RadioTexts.NameField };
        AutomationProperties.SetName(name, RadioTexts.NameField);
        // Closing the sheet gives up the check: nothing is added and no answer comes back to a sheet that is gone.
        var check = new CancellationTokenSource();
        BottomSheet? sheet = null;
        var status = Ui.Text("", "Subhead", 4);
        status.Name = "RadioLinkStatus";
        status.IsVisible = false;
        var change = SettingsLayout.Button(RadioTexts.Change, OpenSettings, "secondary");
        change.Name = "RadioLinkChange";
        change.IsVisible = false;
        Button? add = null;
        add = SettingsLayout.Button(RadioTexts.Add, () => _ = AddAsync(), "primary");
        add.Name = "RadioLinkAdd";
        link.SubmitWith(add);
        name.SubmitWith(add);
        var body = new StackPanel { Spacing = 12, Children = { link, name, status, change } };
        sheet = new BottomSheet(SettingsLayout.Heading(RadioTexts.AddByLink), body, add);
        host.Closed += OnClosed;
        host.Show(sheet);
        link.Focus();

        void OnClosed(BottomSheet closed)
        {
            if (closed != sheet)
                return;
            host.Closed -= OnClosed;
            check.Cancel();
        }

        async Task AddAsync()
        {
            if (check.IsCancellationRequested)
                return;
            add!.IsEnabled = false;
            change.IsVisible = false;
            Show(RadioTexts.Checking);
            RadioLinkResult result;
            try
            {
                result = await _model.AddLinkAsync(link.Text ?? "", name.Text, check.Token);
            }
            catch (OperationCanceledException) when (check.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                result = new RadioLinkResult(RadioLinkOutcome.Unreachable);
            }
            finally
            {
                add.IsEnabled = true;
            }

            if (check.IsCancellationRequested)
                return;
            switch (result.Outcome)
            {
                case RadioLinkOutcome.Added:
                    // Only this sheet is closed: another one the owner opened meanwhile stays.
                    if (host.Current == sheet)
                        host.TryCloseTop();
                    break;
                case RadioLinkOutcome.NotAddress:
                    Show(RadioTexts.NotAddress);
                    break;
                case RadioLinkOutcome.NoStream:
                    Show(RadioTexts.NoStream);
                    break;
                case RadioLinkOutcome.Unreachable:
                    Show(RadioTexts.Unreachable);
                    break;
                case RadioLinkOutcome.WifiOnly:
                    Show(RadioTexts.LinkWifiOnly);
                    change.IsVisible = _openSettings is not null;
                    break;
                default:
                    Show(RadioTexts.ConsentRequired);
                    break;
            }
        }

        void OpenSettings()
        {
            if (host.Current == sheet)
                host.TryCloseTop();
            _openSettings?.Invoke();
        }

        void Show(string text)
        {
            status.Text = text;
            status.IsVisible = true;
            AutomationProperties.SetName(status, text);
        }
    }
}
