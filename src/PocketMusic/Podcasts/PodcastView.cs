using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Podcasts;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;

namespace PocketMusic.Podcasts;

internal sealed class PodcastView : UserControl
{
    private readonly PodcastViewModel _model;
    private readonly RowListBox _list = new() { Name = "PodcastRows" };
    private readonly TextBox _query = new() { Name = "PodcastQuery", IsUndoEnabled = false, MinHeight = 48, PlaceholderText = "Название подкаста" };
    private readonly StackPanel _top = new() { Margin = new Thickness(16, 8), Spacing = 6 };
    private readonly ProgressIndicator _loading = new() { Name = "PodcastLoading" };
    private readonly TextBlock _message = Ui.Paragraph("");
    private PodcastSegment? _segment = PodcastSegment.New;
    private SheetHost? Host => this.FindAncestorOfType<SheetHost>();

    internal PodcastView(PodcastViewModel model, NavRef page)
    {
        _model = model;
        model.SearchPage = page is PodcastSearchRef;
        model.Show = (page as PodcastRef)?.Id;
        if (model.Show is not null)
            _segment = PodcastSegment.Show;
        _message.Name = "PodcastMessage";
        AutomationProperties.SetName(_query, "Название подкаста");
        _query.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Find();
            }
        };
        _list.ItemTemplate = new FuncDataTemplate<object>((item, _) => item switch
        {
            Podcast show => ShowRow(show),
            PodcastHit hit => HitRow(hit),
            EpisodeLine line => EpisodeRow(line),
            Control control => control,
            _ => null,
        });
        double pull = 0;
        _list.AddHandler(ScrollGestureEvent, (_, e) =>
        {
            if (_list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.Offset.Y == 0)
                pull = Math.Max(0, pull - e.Delta.Y);
        }, RoutingStrategies.Bubble, true);
        _list.AddHandler(ScrollGestureEndedEvent, (_, _) =>
        {
            if (pull >= 72 && !model.SearchPage && model.Consent.Main.Enabled)
                _ = model.RefreshAsync(true);
            pull = 0;
        }, RoutingStrategies.Bubble, true);
        var panel = new DockPanel();
        DockPanel.SetDock(_top, Dock.Top);
        panel.Children.AddRange([_top, _list]);
        Content = SettingsLayout.PageWithContent(model.SearchPage ? "Найти подкаст" : "Подкасты", panel);
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += Changed;
            model.EpisodeChanged += UpdateEpisode;
            _ = model.EnterAsync();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            model.EpisodeChanged -= UpdateEpisode;
            model.Leave();
            _query.Text = "";
            _list.ItemsSource = null;
        };
    }

    private void Changed(object? sender, PropertyChangedEventArgs args) => Render();

    private void Render()
    {
        var model = _model;
        _top.Children.Clear();
        var rows = new List<object>();
        if (!model.Consent.Main.Enabled)
        {
            _query.Text = "";
            rows.Add(Inset(Ui.Paragraph(PodcastConsent.Explanation)));
            var button = SettingsLayout.Button("Включить подкасты", () => model.Consent.Ask(this, model.Consent.Main), "primary");
            button.Name = "PodcastEnable";
            rows.Add(Inset(button));
            if (!model.SearchPage)
            {
                _segment = PodcastSegment.Downloads;
                rows.AddRange(EpisodeQueue.For(model.Episodes, _segment.Value));
            }
        }
        else if (model.SearchPage)
        {
            if (!model.SearchingAllowed)
            {
                _query.Text = "";
                rows.Add(Inset(SettingsLayout.Button("Найти подкаст", AskSearch)));
            }
            else
            {
                var find = SettingsLayout.Button("Найти", Find, "primary");
                find.Name = "PodcastFind";
                find.IsEnabled = !model.Busy;
                _top.Children.AddRange([_query, find]);
                rows.AddRange(model.Results);
            }
        }
        else if (model.Show is { } id)
        {
            if (model.Shows.FirstOrDefault(s => s.Id == id) is { } show)
            {
                rows.Add(ShowRow(show, details: true));
                rows.Add(Inset(Ui.Paragraph(show.Description, "Subhead")));
                rows.Add(new SettingsRow("Скачивать новые", Strings.SettingsSwitch,
                    () => _ = model.RunAsync(_ => model.Store.AutomaticAsync(id, !show.Automatic), "Не удалось изменить настройку"), Strings.SettingsOn, Strings.SettingsOff)
                {
                    IsOn = show.Automatic, Description = "До трёх эпизодов за ночь, если включено ночное обновление",
                });
                rows.Add(Remove(show));
                _segment = PodcastSegment.Show;
                rows.AddRange(EpisodeQueue.For(model.Episodes, PodcastSegment.Show, id));
            }
            else if (!model.Busy)
                rows.Add(Inset(Ui.Paragraph("Подписка удалена")));
        }
        else
        {
            if (_segment == PodcastSegment.Downloads)
                _segment = PodcastSegment.New;
            _top.Children.Add(new ChipStrip([Segment("Новые", PodcastSegment.New), Segment("Продолжить", PodcastSegment.Continue),
                Segment("Подписки", null)]));
            rows.Add(new SettingsRow("Найти подкаст", Strings.SettingsOpen, AskSearch) { Name = "PodcastSearch" });
            rows.Add(new SettingsRow("Добавить по ссылке", Strings.SettingsOpen, AddLink) { Name = "PodcastLink" });
            rows.Add(new SettingsRow("Подписки OPML", Strings.SettingsOpen, Transfer) { Name = "PodcastOpml" });
            var before = rows.Count;
            if (_segment is { } segment)
                rows.AddRange(EpisodeQueue.For(model.Episodes, segment));
            else
                rows.AddRange(model.Shows);
            if (!model.Busy && before == rows.Count)
                rows.Add(EmptySegment());
        }

        _message.Text = model.Message;
        _message.IsVisible = model.Message.Length > 0;
        _loading.IsVisible = model.Busy;
        _top.Children.AddRange([_message, _loading]);
        _list.ItemsSource = new ObservableCollection<object>(rows.Select(item => item is Episode e ? new EpisodeLine(e) : item));
    }

    private Border EmptySegment()
    {
        var empty = Inset(Ui.Paragraph(_segment switch
        {
            PodcastSegment.New => "Новых эпизодов пока нет",
            PodcastSegment.Continue => "Здесь появятся начатые эпизоды",
            _ => "Подписок пока нет",
        }));
        empty.Name = "PodcastEmpty";
        return empty;
    }

    private sealed class EpisodeLine(Episode item)
    {
        internal Episode Value { get; set; } = item;
        internal Action? Update { get; set; }
    }

    private void UpdateEpisode(Episode item)
    {
        if (_segment is not { } segment || _list.ItemsSource is not ObservableCollection<object> rows)
            return;
        var line = rows.OfType<EpisodeLine>().FirstOrDefault(row => row.Value.Id == item.Id);
        if (!EpisodeQueue.For([item], segment, _model.Show ?? 0).Any())
        {
            if (line is not null)
            {
                rows.Remove(line);
                if (!rows.OfType<EpisodeLine>().Any() && segment is PodcastSegment.Continue or PodcastSegment.New)
                    rows.Add(EmptySegment());
            }
            return;
        }
        if (line is null)
        {
            if (rows.LastOrDefault() is Border { Name: "PodcastEmpty" })
                rows.RemoveAt(rows.Count - 1);
            var next = rows.OfType<EpisodeLine>().FirstOrDefault(row => row.Value.Published < item.Published);
            rows.Insert(next is null ? rows.Count : rows.IndexOf(next), new EpisodeLine(item));
            return;
        }
        line.Value = item;
        line.Update?.Invoke();
    }

    private static Border Inset(Control control) => new() { Padding = new Thickness(16, 8), Child = control };

    private Chip Segment(string label, PodcastSegment? segment)
    {
        var chip = new Chip(label, _segment == segment);
        chip.SelectionChanged += _ => { _segment = segment; Render(); };
        return chip;
    }

    private void AskSearch() => _model.Consent.Ask(this, _model.Consent.Search, () =>
    {
        if (!_model.SearchPage && TopLevel.GetTopLevel(this) is not null)
            _model.Open(new PodcastSearchRef());
    });

    private void Find() => _ = _model.FindAsync(_query.Text ?? "");

    private ItemRow HitRow(PodcastHit hit)
    {
        var subscribed = _model.Shows.Any(show => show.Feed == hit.Feed);
        var action = subscribed ? "Вы подписаны" : "Подписаться";
        var labels = new StackPanel
        {
            Margin = new Thickness(16, 8), Spacing = 4,
            Children = { Ui.Paragraph(hit.Title, "Headline"), Ui.Paragraph(hit.Author, "Subhead"),
                Ui.Paragraph(hit.Feed.IdnHost, "Subhead"), Ui.Paragraph(action) },
        };
        return new ItemRow($"{hit.Title}, {hit.Author}, {hit.Feed.IdnHost}, {action}", () =>
        {
            if (!subscribed)
                _ = _model.SubscribeAsync(hit.Feed.AbsoluteUri);
        }, labels) { Name = "PodcastResult" };
    }

    private SettingsRow Remove(Podcast show) => new("Убрать подписку", Strings.SettingsOpen, () =>
    {
        if (Host is not { } host)
            return;
        var remove = SettingsLayout.Button("Убрать подписку", () =>
        {
            host.TryCloseTop();
            _ = _model.RunAsync(_ => _model.Store.RemoveAsync(show.Id), "Не удалось убрать подписку");
        });
        remove.Name = "PodcastRemoveConfirm";
        var cancel = SettingsLayout.Button("Отмена", () => host.TryCloseTop());
        host.Show(new BottomSheet(SettingsLayout.Heading("Убрать подписку?"),
            SettingsLayout.Text($"Прогресс и загрузки подкаста «{show.Title}» будут удалены"),
            new StackPanel { Children = { remove, cancel } }));
    }) { Name = "PodcastRemove" };

    private ItemRow ShowRow(Podcast show, bool details = false)
    {
        var art = new Artwork(details ? ArtworkSize.AlbumCard : ArtworkSize.Row);
        art.AttachedToVisualTree += async (_, _) =>
        {
            var path = _model.Store.Cover(show.Id);
            if (show.Image is null || !File.Exists(path))
                return;
            try
            {
                var image = await Task.Run(() =>
                {
                    using var file = File.OpenRead(path);
                    return Bitmap.DecodeToWidth(file, details ? 360 : 144);
                });
                if (TopLevel.GetTopLevel(art) is null)
                    image.Dispose();
                else
                    art.Source = image;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException) { }
        };
        art.DetachedFromVisualTree += (_, _) => { (art.Source as Bitmap)?.Dispose(); art.Source = null; };
        var unavailable = show.Failures >= 3;
        var line = unavailable ? "Лента недоступна" : show.Author;
        return new ItemRow($"{show.Title}, {line}", () =>
        {
            if (!details)
                _model.Open(new PodcastRef(show.Id));
        }, ItemRow.ArtworkAndLabels(art, show.Title, line), footer: unavailable && !details ? Remove(show) : null);
    }

    private ItemRow EpisodeRow(EpisodeLine line)
    {
        var item = line.Value;
        var date = new RuRelativeDate(_model.Time, _model.Time.LocalTimeZone).Format(DateTimeOffset.FromUnixTimeMilliseconds(item.Published));
        var metadata = Ui.Paragraph("", "Subhead");
        var status = Ui.Paragraph("", "Subhead");
        var state = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
        if (item.Downloaded)
            state.Children.Add(new PmIcon { Text = Icons.Download, FontSize = 18 });
        state.Children.Add(status);
        var face = new StackPanel { Margin = new Thickness(16, 8), Spacing = 4,
            Children = { Ui.Paragraph(item.Title, "Headline"), metadata, state } };
        var more = Ui.IconButton(Icons.MoreVert, "Действия · " + item.Title, () => Menu(line.Value));
        var row = new ItemRow(item.Title, () => _ = _model.PlayAsync(line.Value, _segment ?? PodcastSegment.Show), face, more)
            { Name = "PodcastEpisode" };
        void Update()
        {
            var episode = line.Value;
            var duration = episode.Duration > 0 ? RuDuration.Track(TimeSpan.FromMilliseconds(episode.Duration)) : "";
            var minutes = Math.Max(0, (episode.Duration - episode.Position + 59999) / 60000);
            var remaining = episode.Played ? "Прослушано" : episode.Duration > 0 ? $"осталось {minutes} мин" : "";
            var spoken = episode.Played || episode.Duration <= 0 ? remaining : "осталось " + RuPlural.Minute.Count(minutes);
            var file = episode.Downloaded ? "Скачано" : episode.Failed ? "Не удалось скачать" : episode.Pending ? "В загрузках" : "";
            metadata.Text = Join(" · ", episode.Show, date, duration);
            status.Text = Join(" · ", remaining, file);
            state.IsVisible = status.Text.Length > 0;
            AutomationProperties.SetName(row.Surface, Join(", ", episode.Title, episode.Show, date, duration, spoken, file));
        }
        row.AttachedToVisualTree += (_, _) => { line.Update = Update; Update(); };
        row.DetachedFromVisualTree += (_, _) => line.Update = null;
        return row;

        static string Join(string separator, params string[] values) => string.Join(separator, values.Where(s => s.Length > 0));
    }

    private void Menu(Episode episode)
    {
        if (Host is not { } host)
            return;
        var menu = new StackPanel();
        void Add(string name, Func<Task> run) => menu.Children.Add(new SettingsRow(name, Strings.SettingsOpen, () =>
        {
            host.TryCloseTop();
            _ = run();
        }));
        if (episode.Downloaded)
            Add("Удалить загрузку", () => _model.RunAsync(_ => _model.Downloads.ClearAsync(episode.Id), "Не удалось удалить загрузку"));
        else
            Add(episode.Failed ? "Повторить загрузку" : episode.Pending ? "Продолжить загрузку" : "Скачать", () => _model.DownloadAsync(episode));
        Add("Отметить прослушанным", () => _model.RunAsync(_ => _model.Store.ProgressAsync(episode, episode.Position, true), "Не удалось отметить эпизод"));
        Add("Сбросить прогресс", () => _model.ResetAsync(episode));
        host.Show(new BottomSheet(SettingsLayout.Heading(episode.Title), menu));
    }

    private void AddLink()
    {
        if (Host is not { } host)
            return;
        var link = new TextBox { Name = "PodcastAddress", PlaceholderText = "Адрес RSS-ленты", MinHeight = 48 };
        AutomationProperties.SetName(link, "Адрес RSS-ленты");
        var add = SettingsLayout.Button("Подписаться", () =>
        {
            host.TryCloseTop();
            _segment = null;
            _ = _model.SubscribeAsync(link.Text ?? "");
        }, "primary");
        host.Show(new BottomSheet(SettingsLayout.Heading("Добавить по ссылке"), link, add));
    }

    private void Transfer()
    {
        if (Host is not { } host)
            return;
        var actions = new StackPanel();
        actions.Children.Add(new SettingsRow("Импортировать OPML", Strings.SettingsOpen, () =>
        {
            host.TryCloseTop();
            _ = _model.RunAsync(PickAsync, "Не удалось прочитать файл OPML");
        }));
        actions.Children.Add(new SettingsRow("Выгрузить OPML", Strings.SettingsOpen, () =>
        {
            host.TryCloseTop();
            _ = _model.ExportAsync();
        }));
        host.Show(new BottomSheet(SettingsLayout.Heading("Подписки OPML"), actions));
    }

    private async Task PickAsync(CancellationToken token)
    {
        var storage = TopLevel.GetTopLevel(this)!.StorageProvider;
        var selected = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false, Title = "Выберите файл OPML" });
        using var file = selected.FirstOrDefault();
        if (file is null)
            return;
        await using var input = await file.OpenReadAsync();
        using var buffer = new MemoryStream();
        var data = new byte[16384];
        int length;
        while ((length = await input.ReadAsync(data, token)) > 0)
        {
            if (buffer.Length + length > FeedParser.Limit)
                throw new InvalidDataException();
            buffer.Write(data, 0, length);
        }
        Confirm(Opml.Read(buffer.ToArray()));
    }

    internal void Confirm(IReadOnlyList<Subscription> subscriptions)
    {
        if (Host is not { } host)
            return;
        var label = "Подписаться на " + new RuPlural("подкаст", "подкаста", "подкастов").Count(subscriptions.Count);
        var list = new StackPanel { Spacing = 8 };
        foreach (var row in subscriptions)
            list.Children.Add(Ui.Paragraph($"{row.Title} · {row.Feed.IdnHost}"));
        var action = SettingsLayout.Button("Подписаться", () =>
        {
            host.TryCloseTop();
            _segment = null;
            _ = _model.ImportAsync(subscriptions);
        }, "primary");
        action.Name = "PodcastImportAccept";
        host.Show(new BottomSheet(SettingsLayout.Heading(label), list, action));
    }
}
