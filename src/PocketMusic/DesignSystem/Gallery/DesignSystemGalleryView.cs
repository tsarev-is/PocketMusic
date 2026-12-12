#if DEBUG
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;
using SkiaSharp;
using PocketMusic.Resources;

namespace PocketMusic.DesignSystem.Gallery;

/// <summary>
/// Hosts interactive examples of the design system in debug builds.
/// </summary>
public sealed class DesignSystemGalleryView : UserControl
{
    private readonly StackPanel sections = new() { Margin = new(0, 16), Spacing = 16 };
    private readonly SheetHost sheets = new();
    private readonly SnackbarQueue messages = Ui.Service<SnackbarQueue>() ?? new(TimeProvider.System, new DefaultTimeouts());
    private readonly QueueIncrement increment = new();
    private readonly TextBlock log = Ui.Text("", "Caption", 3);
    private readonly BackgroundCache backgrounds = Ui.Service<BackgroundCache>() ?? new();
    private readonly ArtworkBackground backdrop = new();
    private readonly App app = (App)Application.Current!;
    private readonly List<Guid> queue = [];
    private readonly DateTimeOffset now = TimeProvider.System.GetUtcNow();

    /// <summary>
    /// Creates the interactive component gallery available in debug builds.
    /// </summary>
    public DesignSystemGalleryView()
    {
        this.Role(BackgroundProperty, "Bg.Base");
        sections.Children.Add(Ui.Text("Дизайн-система", "Display"));
        sections.Children.Add(new SheetProbe { Height = 600 });
        var themes = new[] { ("Системная", Appearance.System), ("Тёмная", Appearance.Dark), ("Светлая", Appearance.Light) };
        sections.Children.Add(new ChipStrip(themes.Select(t => Ui.Button(t.Item1, async () => await app.Theme.ApplyAsync(t.Item2), "chip"))));
        var large = new Chip("Крупный шрифт");
        large.SelectionChanged += enabled =>
        {
            if (enabled) Typography.Apply(Resources, new PreviewScale(2));
            else
            {
                foreach (var key in Resources.Keys.OfType<string>().Where(k =>
                    k.StartsWith("FontSize.") || k.StartsWith("LineHeight.") || k is "Size.TrackRow" or "Font.Scale").ToArray())
                    Resources.Remove(key);
            }
        };
        var reduced = new Chip("Уменьшить движение", !app.Motion.AnimationsEnabled);
        reduced.SelectionChanged += app.Motion.Reduce;
        sections.Children.Add(new ChipStrip([large, reduced]));
        SettingsRow? switchRow = null;
        switchRow = new SettingsRow("Цвет из обложки", "переключатель", async () =>
        {
            await app.Theme.SetArtworkEnabledAsync(!app.Theme.ArtworkEnabled);
            switchRow!.IsOn = app.Theme.ArtworkEnabled;
        }, "включён", "выключен")
        {
            Description = "Акцент меняется вместе с обложкой",
            IsOn = app.Theme.ArtworkEnabled,
        };
        sections.Children.Add(switchRow);
        sections.Children.Add(new SettingsRow("Папка коллекции", "сведения") { Value = "Music/\u2060PocketMusic" });
        AddArtwork();
        AddButtons();
        AddTracks();
        AddCards();
        AddStates();
        AddMotion();
        var feedback = new[] { ("Шаг", Haptic.Tick), ("Подтвердить", Haptic.Confirm), ("Удержать", Haptic.LongPress), ("Отклонить", Haptic.Reject) };
        sections.Children.Add(new ChipStrip(feedback.Select(f => Ui.Button(f.Item1, () => Ui.Service<IHaptics>()?.Perform(f.Item2)))));
        foreach (var section in sections.Children)
            if (section is not Shelf) section.Margin += new Thickness(16, 0);
        var snack = new SnackbarHost(messages);
        sheets.Page = new Grid { Children = { new ScrollViewer { Content = sections, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden }, snack } };
        Content = sheets;
        DetachedFromVisualTree += (_, _) => { app.Motion.Reduce(false); backgrounds.Clear(); };
    }

    private void AddArtwork()
    {
        backdrop.Height = 88;
        sections.Children.Add(backdrop);
        var buttons = new List<Control>();
        foreach (var (name, color) in new[] { ("Красная", SKColors.Firebrick), ("Серая", SKColors.Gray), ("Белая", SKColors.White) })
        {
            var button = new Button { Content = name };
            button.Classes.Add("chip");
            button.Click += async (_, _) =>
            {
                using var bitmap = new SKBitmap(128, 128);
                bitmap.Erase(color);
                using var image = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                byte[] bytes = image.ToArray();
                Stream Open() => new MemoryStream(bytes, false);
                if (Ui.Service<IArtworkPalette>() is { } palette) await app.Theme.Global.LoadAsync(name, Open, palette);
                else app.Theme.Global.Set(new(new(Rgb.FromBytes(color.Red, color.Green, color.Blue), 1)));
                await backdrop.SetAsync(name, name, Open, backgrounds);
            };
            buttons.Add(button);
        }
        sections.Children.Add(new ChipStrip(buttons));
    }

    private void AddButtons()
    {
        sections.Children.Add(Ui.Text("Действия", "Title2"));
        var disabled = Ui.Button("Создать", () => { }, "primary");
        disabled.IsEnabled = false;
        AutomationProperties.SetHelpText(disabled, "Введите название");
        sections.Children.Add(new ChipStrip([Ui.Button(Strings.Play,() => log.Text = Strings.Play,"primary"),
            Ui.Button("Сохранить",() => messages.Show(new("Сохранено")),"secondary"),disabled]));
        sections.Children.Add(Ui.Text("Введите название", "Subhead"));
        var filter = new FilterChip();
        bool flac = false, synced = false;
        filter.ResetRequested += () => { flac = false; synced = false; };
        filter.OpenRequested += () =>
        {
            var format = new Chip("FLAC", flac);
            var lyrics = new Chip("С текстом", synced);
            void Count()
            {
                filter.ActiveCount = (flac ? 1 : 0) + (synced ? 1 : 0);
            }
            format.SelectionChanged += value => { flac = value; Count(); };
            lyrics.SelectionChanged += value => { synced = value; Count(); };
            sheets.Show(new BottomSheet(Ui.Text(Strings.Filters, "Headline"),
                new StackPanel { Children = { format, lyrics } }), filter.Filters);
        };
        sections.Children.Add(new ChipStrip([filter,new ChoiceChip("Формат", () =>
        {
            var options = new StackPanel();
            foreach (var codec in new[]{"MP3","FLAC","Opus"})
                options.Children.Add(Ui.Button(codec,() => { log.Text = codec; sheets.TryCloseTop(); }));
            sheets.Show(new BottomSheet(Ui.Text("Формат","Headline"),options));
        })]));
        sections.Children.Add(new ChipStrip([new FavoriteButton(), new PlayPauseButton(), new ShuffleButton(), new RepeatModeButton(), increment]));
    }

    private void AddTracks()
    {
        sections.Children.Add(Ui.Text("Треки", "Title2"));
        var track = new TrackRowModel("Karma Police", "Radiohead", "OK Computer", TimeSpan.FromSeconds(264));
        foreach (var model in new[]{track,track with { Title = "Paranoid Android", State = TrackState.Playing, Badges = ["LIVE","FLAC","♪"] },
            track with { Title = "Lucky", Variant = RowVariant.Album, AlbumArtist = "Radiohead", Number = 11, State = TrackState.Paused },
            track with { Title = "Let Down",Variant = RowVariant.Queue },track with { UnavailableReason = Strings.FileMissing }})
        {
            var row = new TrackRow { Model = model };
            row.PlayRequested += () => log.Text = model.Title + ", играет сейчас";
            row.QueueAtEndRequested += () => messages.Show(Enqueue(model.Title));
            row.MenuRequested += () =>
            {
                MenuAction[] actions = model.UnavailableReason == null
                    ? [new(Strings.QueueAtEnd,Icons.PlaylistAdd,() => Enqueue(model.Title)),
                       new("Играть следующим",Icons.SkipNext,() => Enqueue(model.Title,true))]
                    : [new("Найти файл", Icons.Folder, () => new("Выберите файл"))];
                var menu = ActionMenu.Create(model.Title, model.Artist, null, [actions,
                    [new("В корзину",Icons.Delete,() => new("Перемещено в корзину",new Undo(() => log.Text = "Восстановлено")), IsDestructive:true)]],
                    sheets, messages);
                sheets.Show(menu);
            };
            sections.Children.Add(row);
        }
        sections.Children.Add(log);
    }

    private SnackbarMessage Enqueue(string title, bool next = false)
    {
        var entry = Guid.NewGuid();
        queue.Insert(next ? 0 : queue.Count, entry);
        log.Text = $"{Strings.Queued}: „{title}“"; increment.Show();
        return new(next ? $"Будет следующим: „{title}“" : Strings.Queued, new Undo(() =>
        {
            queue.Remove(entry);
            log.Text = $"В очереди: {queue.Count}";
        }));
    }

    private void AddCards()
    {
        sections.Children.Add(new Shelf("Альбомы", new[] { "In Rainbows", "Kid A", "OK Computer" }.Select((name, i) =>
        {
            var card = new AlbumCard(name, "Radiohead", now.AddDays(-12 * i), TimeProvider.System);
            card.Click += (_, _) => log.Text = name;
            card.MenuRequested += () => sheets.Show(ActionMenu.Create(name, "Radiohead", null,
                [[new(Strings.QueueAtEnd, Icons.PlaylistAdd, () => Enqueue(name))]], sheets, messages), card);
            return card;
        })));
        sections.Children.Add(new ArtistCard("Земфира"));
        sections.Children.Add(new AdaptiveGridPanel
        {
            Children =
            { new ContinueTile("Продолжить · In Rainbows"), new ContinueTile("Продолжить · Kid A") }
        });
    }

    private void AddStates()
    {
        sections.Children.Add(Ui.Text("Состояния", "Title2"));
        sections.Children.Add(new SeekBar { Duration = 240, Position = 87 });
        var bar = new ProgressIndicator();
        bar.Report(Strings.Scan, 1240, 5000);
        var ring = new ProgressIndicator(true);
        ring.Report(Strings.Scan, 0, null);
        var quarter = new ProgressIndicator(true);
        quarter.Report(Strings.Scan, 1, 4);
        sections.Children.AddRange([bar,ring,quarter,new Skeleton(),new EmptyState(Icons.LibraryMusic,Strings.EmptyPlaylists,Strings.EmptyHelp,
            Strings.CreatePlaylist,new RelayCommand(() => sheets.Show(new BottomSheet(Ui.Text(Strings.CreatePlaylist),
                new TextBox { PlaceholderText = "Название" },Ui.Button("Создать",() => sheets.TryCloseTop(),"primary"))))),
            new ErrorState("Не удалось открыть библиотеку","Повторите или перезапустите приложение.","EIO",
                new RelayCommand(() => messages.Show(new("Чтение библиотеки"))))]);
    }

    private void AddMotion()
    {
        var page = new TransitioningContentControl { Content = Ui.Text("Альбомы", "Title2"), MinHeight = 48 };
        int index = 0;
        var choices = new[] { ("Вперёд", TransitionKind.ForwardSlide), ("Назад", TransitionKind.BackSlide), ("Сменить вкладку", TransitionKind.CrossFade) };
        sections.Children.Add(page);
        sections.Children.Add(new ChipStrip(choices.Select(choice => Ui.Button(choice.Item1, () =>
        {
            page.PageTransition = Motion.Motion.Create(choice.Item2, app.Motion);
            page.Content = Ui.Text(++index % 2 == 0 ? "Альбомы" : "Исполнители", "Title2");
        }))));
    }

    private sealed record Undo(Action Restore) : IUndoableOperation { void IUndoableOperation.Undo() => Restore(); }
    private sealed class DefaultTimeouts : IAccessibilityTimeouts { public TimeSpan Recommended(TimeSpan normal) => normal; }
    private sealed record PreviewScale(double Scale) : IFontScale { public double ToDip(float sp) => sp * Scale; }
}
#endif
