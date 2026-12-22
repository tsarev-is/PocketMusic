using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Input.Raw;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.DesignSystem.Motion;

namespace PocketMusic.Tests;

public sealed class DesignControlTests
{
    internal sealed record Font(double Scale) : IFontScale
    {
        public double ToDip(float sp) => Scale == 1 ? sp : sp + (Scale - 1) * Math.Min(sp, 12);
    }

    private static Point At(Control control, Window window, double x, double y) =>
        control.TranslatePoint(new Point(x, y), window)!.Value;

    internal static void Tap(Window window, Point point)
    {
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    internal static void TapRowCorner(Window window, Control row, int corner, double rightInset = 0)
    {
        window.UpdateLayout();
        Assert.That(row.Bounds.Height, Is.GreaterThanOrEqualTo(48), row.Name ?? row.GetType().Name);
        var x = (corner & 1) == 0 ? 2 : row.Bounds.Width - rightInset - 2;
        var y = (corner & 2) == 0 ? 2 : row.Bounds.Height - 2;
        Tap(window, At(row, window, x, y));
    }

    internal static void AssertItemFeedback(Window window, Control item, Control surface)
    {
        var feedback = surface.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ItemFeedback");
        Assert.That(feedback.Transitions!.OfType<Avalonia.Animation.DoubleTransition>().Single().Duration, Is.EqualTo(Motion.Press));

        // Inspect the pressed value directly without waiting for a compositor frame.
        feedback.Transitions = null;
        var layers = ((Panel)feedback.GetVisualParent()!).Children;
        var presenter = layers.OfType<ContentPresenter>().SingleOrDefault();
        var foreground = presenter?.Foreground;
        var point = At(item, window, 2, 2);
        window.MouseDown(point, MouseButton.Left);
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(feedback.Bounds.Size, Is.EqualTo(item.Bounds.Size));
                Assert.That(feedback.TranslatePoint(default, item), Is.EqualTo(new Point()));
                Assert.That(feedback.CornerRadius, Is.EqualTo(surface is ItemSurface button ? button.CornerRadius : default));
                Assert.That(feedback.Opacity, Is.EqualTo(1));
                if (surface is ItemSurface)
                {
                    Assert.That(layers[0], Is.InstanceOf<Border>().With.Property(nameof(Control.Name)).EqualTo("ItemBackground"));
                    Assert.That(layers[1], Is.SameAs(feedback));
                    Assert.That(layers[2], Is.SameAs(presenter));
                    Assert.That(presenter!.Background, Is.Null.Or.EqualTo(Brushes.Transparent));
                    Assert.That(presenter.Foreground, Is.EqualTo(foreground));
                }
                else
                {
                    Assert.That(layers[0], Is.SameAs(feedback));
                    Assert.That(layers[1], Is.TypeOf<Grid>());
                }
                Assert.That(feedback.Background, Is.EqualTo(window.FindResource(window.ActualThemeVariant, "Surface3")));
                Assert.That(surface.RenderTransform?.Value ?? Matrix.Identity, Is.EqualTo(Matrix.Identity));
                Assert.That(feedback.IsHitTestVisible, Is.False);
            });
        }
        finally
        {
            // Release just outside the item. Moving all the way to the window corner can commit a swipe.
            var outside = At(item, window, -1, -1);
            window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
            window.MouseUp(outside, MouseButton.Left);
        }
    }

    [AvaloniaTest]
    public void TextStylesScaleWithConverterAndKeepTabularDigits()
    {
        var body = Ui.Text("Ёё");
        var badge = Ui.Text("FLAC", "Badge");
        var times = new[] { "1:09", "1:11", "8:88" }.Select(t => Ui.Text(t, "Caption")).ToArray();
        var content = new StackPanel { Children = { body, badge } };
        content.Children.AddRange(times);
        var window = DesignTestApp.Show(content, font: new Font(1));
        try
        {
            Assert.That((body.FontSize, body.LineHeight), Is.EqualTo((15, 20)));
            Assert.That((badge.FontSize, badge.LineHeight, badge.FontWeight, badge.LetterSpacing), Is.EqualTo((11, 14, FontWeight.SemiBold, .3)));
            Assert.That(FontManager.Current.TryGetGlyphTypeface(new Typeface(body.FontFamily), out var face), Is.True);
            Assert.That(face!.FamilyName, Does.Contain("Inter"));
            Assert.That(face.CharacterToGlyphMap.TryGetGlyph('Ё', out _) && face.CharacterToGlyphMap.TryGetGlyph('ё', out _), Is.True);
            Assert.That(times.Select(t => t.DesiredSize.Width).Distinct().Count(), Is.EqualTo(1));
            Typography.Apply(window.Resources, new Font(2));
            window.UpdateLayout();
            Assert.That((body.FontSize, body.LineHeight), Is.EqualTo((27, 36)));
            Assert.That(AdaptiveGrid.Columns(360, 1.3), Is.EqualTo(2));
            Assert.That(AdaptiveGrid.Columns(360, 1.5), Is.EqualTo(1));
            Assert.That(AdaptiveGrid.Columns(720, 1), Is.GreaterThan(2));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// The non-linear scale of Android 14 at 200 %: large sizes grow less than small ones.
    /// </summary>
    private sealed record AndroidFont200 : IFontScale
    {
        private static readonly (float Sp, float Dp)[] Table = [(8, 16), (10, 20), (12, 24), (14, 26), (18, 30), (20, 34), (24, 36), (30, 38), (100, 100)];

        public double Scale => 2;

        public double ToDip(float sp)
        {
            var upper = Array.FindIndex(Table, point => point.Sp >= sp);
            if (upper <= 0) return upper == 0 ? Table[0].Dp * sp / Table[0].Sp : sp;
            var (fromSp, fromDp) = Table[upper - 1];
            var (toSp, toDp) = Table[upper];
            return fromDp + (sp - fromSp) * (toDp - fromDp) / (toSp - fromSp);
        }
    }

    [AvaloniaTest]
    public void AHeadingKeepsItsLineSpacingAtTheLargestSystemFont()
    {
        var title = Ui.Text("Найти копию лучше", "Title1");
        var display = Ui.Text("Возможные дубликаты", "Display");
        var window = DesignTestApp.Show(new StackPanel { Children = { title, display } }, font: new AndroidFont200());
        try
        {
            Assert.That(title.FontSize, Is.EqualTo(36));
            Assert.That(title.LineHeight / title.FontSize, Is.EqualTo(30 / 24d).Within(1e-9), "Title1 line is 30/24 of its text, as at 100 %");
            Assert.That(display.LineHeight / display.FontSize, Is.EqualTo(38 / 32d).Within(1e-9));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TypedTextGrowsWithTheSystemFontSizeLikeTheLabelAboveIt()
    {
        var label = Ui.Text("Название");
        var box = new TextBox { Text = "broken 02" };
        var window = DesignTestApp.Show(new StackPanel { Children = { label, box } }, font: new Font(1));
        try
        {
            Assert.That(box.FontSize, Is.EqualTo(label.FontSize));
            Typography.Apply(window.Resources, new Font(2));
            window.UpdateLayout();
            Assert.That((box.FontSize, label.FontSize), Is.EqualTo((27, 27)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void PillTextIsCenteredInTheRenderedFace()
    {
        Button[] buttons = [Ui.Button("Играть", () => { }, "primary"), new Chip("Системная"), new Chip("Выбранная", true),
            Ui.Button("Все", () => { }, "chip")];
        var panel = new StackPanel { Background = Brushes.Magenta };
        panel.Children.AddRange(buttons);
        var window = DesignTestApp.Show(panel, ThemeVariant.Light);
        try
        {
            using var frame = SkiaSharp.SKBitmap.Decode(DesignTestApp.Frame(window));
            foreach (var button in buttons)
            {
                var face = button.GetVisualDescendants().OfType<ContentPresenter>().First();
                var center = At(face, window, face.Bounds.Width / 2, face.Bounds.Height / 2);

                var ink = ((ISolidColorBrush)face.Foreground!).Color;
                var fill = ((ISolidColorBrush)face.Background!).Color;
                int distance = Math.Abs(fill.R - ink.R) + Math.Abs(fill.G - ink.G) + Math.Abs(fill.B - ink.B);
                var label = face.GetVisualDescendants().OfType<TextBlock>().Single(text => text is not PmIcon);
                var origin = At(label, window, 0, 0);
                var rows = Enumerable.Range((int)origin.Y, (int)label.Bounds.Height).Where(y =>
                    Enumerable.Range((int)origin.X, (int)label.Bounds.Width).Any(x =>
                    {
                        var pixel = frame.GetPixel(x, y);
                        int difference = Math.Abs(pixel.Red - ink.R) + Math.Abs(pixel.Green - ink.G) + Math.Abs(pixel.Blue - ink.B);
                        return difference < distance / 2;
                    })).ToArray();
                Assert.That(rows, Is.Not.Empty, label.Text);
                Assert.That((rows[0] + rows[^1] + 1) / 2d, Is.EqualTo(center.Y).Within(1), label.Text);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void ButtonsAndChipsRespondOutsideTheVisiblePill(bool wrapLabel)
    {
        var filter = new FilterChip();
        var chip = new Chip("Альбомы", selected: false, wrapLabel: wrapLabel);
        var primary = Ui.Button("Играть", () => { }, "primary");
        var disabled = Ui.Button("Создать", () => { }); disabled.IsEnabled = false;
        var panel = new StackPanel { Children = { primary, chip, filter, disabled } };
        var window = DesignTestApp.Show(panel, ThemeVariant.Dark);
        try
        {
            var face = primary.GetVisualDescendants().OfType<ContentPresenter>().First();
            Assert.That((primary.Bounds.Height, face.Bounds.Height, face.CornerRadius.TopLeft), Is.EqualTo((48, 40, 20)));
            Assert.That(((ISolidColorBrush)face.Foreground!).Color, Is.EqualTo(Color.Parse("#0B0C0F")));
            Assert.That(disabled.Opacity, Is.EqualTo(.38));
            var p = At(chip, window, 24, 2);
            var chipFace = (Panel)chip.Content!;
            var check = chipFace.Children.OfType<PmIcon>().Single();
            Assert.That(check.IsVisible, Is.False);
            var pressed = chip.GetVisualDescendants().OfType<ContentPresenter>().First();
            Assert.That(pressed.Transitions!.OfType<Avalonia.Animation.BrushTransition>().Single().Duration, Is.EqualTo(Motion.Press));
            pressed.Transitions = null;
            window.MouseDown(p, MouseButton.Left);
            Assert.That(chip.IsPressed, Is.True);
            Assert.That(((ISolidColorBrush)pressed.Background!).Color, Is.EqualTo(Color.Parse("#262A33")));
            window.MouseUp(p, MouseButton.Left);
            Assert.That(chip.Selected, Is.True);
            Assert.That(check.Text, Is.EqualTo(Icons.Check));
            Assert.That(chipFace.Children.OfType<TextBlock>().Single(t => t is not PmIcon).Text, Is.EqualTo("Альбомы"));
            Assert.That(chip.Classes.Contains("selected"), Is.True);
            Assert.That(AutomationProperties.GetName(chip), Does.Contain(Resources.Strings.Selected));
            Assert.That(check.IsVisible, Is.True);
            Tap(window, p);
            Assert.That(chip.Content, Is.SameAs(chipFace));
            Assert.That(check.IsVisible, Is.False);
            Assert.That(filter.Reset.IsVisible, Is.False);
            filter.ActiveCount = 2; window.UpdateLayout();
            Assert.That(filter.Filters.Content, Is.EqualTo("Фильтры (2)"));
            Assert.That(AutomationProperties.GetName(filter.Filters), Is.EqualTo("Фильтры, активно 2"));
            Tap(window, At(filter.Reset, window, 24, 24));
            Assert.That(filter.ActiveCount, Is.Zero);
            Assert.That(filter.Filters.Content, Is.EqualTo("Фильтры"));
            var outline = primary.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "FocusOutline");
            Assert.That(outline.Bounds, Is.EqualTo(face.Bounds));
            var contentBounds = face.Child!.Bounds;
            Assert.That(((ISolidColorBrush)outline.BorderBrush!).Color, Is.EqualTo(Colors.Transparent));
            primary.Focus(NavigationMethod.Tab); window.UpdateLayout();
            Assert.That(outline.BorderThickness, Is.EqualTo(new Thickness(2)));
            Assert.That(((ISolidColorBrush)outline.BorderBrush!).Color, Is.Not.EqualTo(Colors.Transparent));
            Assert.That(face.Child.Bounds, Is.EqualTo(contentBounds));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TrackRowIsTwoActionsWithIndependentTapHoldAndSwipe()
    {
        var feedback = new DesignBehaviorTests.Feedback();
        var track = new TrackRowModel("Karma Police", "Radiohead", "OK Computer", TimeSpan.FromSeconds(264));
        var row = new TrackRow { Model = track, Haptics = feedback };
        var window = DesignTestApp.Show(new StackPanel { Children = { row } });
        int plays = 0, menus = 0, queued = 0;
        row.PlayRequested += () => plays++;
        row.MenuRequested += () => menus++;
        row.QueueAtEndRequested += () => queued++;
        try
        {
            Assert.That(row.Bounds.Height, Is.EqualTo(64));
            Assert.That(row.Background, Is.Null);
            var buttons = row.GetVisualDescendants().OfType<Button>().Where(b => b.IsVisible).ToArray();
            Assert.That(ControlAutomationPeer.CreatePeerForElement(row).GetChildren().Select(p => p.GetName()),
                Is.EqualTo(new[] { track.Speech, "Ещё: „Karma Police“" }));
            Assert.That(buttons.Select(AutomationProperties.GetName), Is.EqualTo(new[] { track.Speech, "Ещё: „Karma Police“" }));
            var title = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Karma Police");
            Assert.That((title.MaxLines, title.TextTrimming), Is.EqualTo((1, TextTrimming.CharacterEllipsis)));
            Tap(window, new Point(60, 30));
            Tap(window, At(buttons[1], window, 20, 20));
            Assert.That((plays, menus), Is.EqualTo((1, 1)));
            void Swipe(double fraction)
            {
                var point = new Point(50 + row.Bounds.Width * fraction, 30);
                window.MouseDown(new(50, 30), MouseButton.Left);
                window.MouseMove(point); window.MouseUp(point, MouseButton.Left);
            }
            Swipe(.4); Swipe(.1);
            Assert.That((plays, menus, queued), Is.EqualTo((1, 1, 1)));
            Assert.That(feedback.Events, Is.EqualTo(new[] { Haptic.Confirm }));
            row.Model = track with { CanQueue = false };
            Swipe(.4);
            Assert.That((plays, menus, queued), Is.EqualTo((1, 1, 1)));
            Assert.That(feedback.Events, Is.EqualTo(new[] { Haptic.Confirm }));
            row.Model = track with { UnavailableReason = "Файл не найден" };
            Tap(window, new(70, 30));
            Assert.That((plays, menus), Is.EqualTo((1, 2)));
            row.Model = track with { Variant = RowVariant.Album, AlbumArtist = track.Artist, State = TrackState.Playing };
            Assert.That(row.Model.Subtitle, Is.Empty);
            Assert.That((row.Model with { AlbumArtist = "Various Artists" }).Subtitle, Is.EqualTo(track.Artist));
            var equalizer = row.GetVisualDescendants().OfType<Equalizer>().Single();
            Assert.That(equalizer.Running, Is.True);
            Assert.That(equalizer.Children.All(b => b.Height == 17 && b.RenderTransform is ScaleTransform), Is.True);
            row.Model = row.Model with { State = TrackState.Paused };
            Assert.That(row.GetVisualDescendants().OfType<Equalizer>().Single().Running, Is.False);
            Typography.Apply(window.Resources, new Font(2)); window.UpdateLayout();
            Assert.That(row.MinHeight, Is.GreaterThan(64));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheBarsOverACoverStayWhiteWhenTheAccentFollowsANewTrack()
    {
        var equalizer = new Equalizer { State = TrackState.Playing };
        var window = DesignTestApp.Show(equalizer);
        try
        {
            equalizer.OverCover = true;
            window.Resources["Accent"] = new SolidColorBrush(Colors.DarkBlue);
            window.UpdateLayout();
            Assert.That(equalizer.Children.OfType<Border>().Select(bar => bar.Background), Is.All.EqualTo(Brushes.White));
        }
        finally { window.Close(); }
    }

    private sealed class TopAndSides : IGestureExclusion
    {
        public bool Contains(double x, double y) => y < 100 || x < 24 || x > 340;
    }

    [AvaloniaTest]
    public void ARowIsSwipedWhereverItStandsExceptFromTheEdgesOfTheWindow()
    {
        var row = new TrackRow { Model = new("Трек", "Исполнитель", "Альбом", TimeSpan.FromMinutes(3)), Exclusion = new TopAndSides() };
        var queued = 0;
        row.QueueAtEndRequested += () => queued++;
        var window = DesignTestApp.Show(new StackPanel { Children = { new Border { Height = 200 }, row } });
        try
        {
            void Swipe(double from)
            {
                window.MouseDown(new(from, 230), MouseButton.Left);
                window.MouseMove(new(from + row.Bounds.Width * .5, 230));
                window.MouseUp(new(from + row.Bounds.Width * .5, 230), MouseButton.Left);
            }

            Swipe(10);
            Assert.That(queued, Is.Zero, "the edge belongs to the system");
            Swipe(60);
            Assert.That(queued, Is.EqualTo(1), "the area of the status bar is above the row, not in it");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AFingerSwipesARowOfAListAlongAnArcAndFromItsButtons()
    {
        int hidden = 0, queued = 0, others = 0;
        var rows = new StackPanel();
        for (var i = 0; i < 40; i++)
        {
            var row = new TrackRow { Model = new("Трек", "Исполнитель", "Альбом", TimeSpan.FromMinutes(3)) };
            row.QueueAtEndRequested += () => queued++;
            row.PlayRequested += () => others++;
            row.MenuRequested += () => others++;
            row.SetLeftSwipe("Скрыть", Icons.VisibilityOff, () => hidden++);
            rows.Children.Add(row);
        }

        var scroll = new ScrollViewer { Content = rows };
        var window = DesignTestApp.Show(scroll);
        try
        {
            var width = rows.Bounds.Width;
            void Swipe(double from, double to, double drift)
            {
                var start = new Point(from, 230);
                using var finger = window.TouchBegin(start);
                for (var i = 1; i <= 40; i++)
                {
                    var way = i / 40d;
                    window.TouchMove(finger, new(from + (to - from) * way, 230 + drift * way * way));
                }

                window.TouchEnd(finger, new(to, 230 + drift));
            }

            Swipe(width * .75, width * .25, 60);
            Assert.That((hidden, queued), Is.EqualTo((1, 0)), "to the left");
            Swipe(width * .25, width * .75, -60);
            Assert.That((hidden, queued), Is.EqualTo((1, 1)), "to the right");
            Swipe(width - 40, width * .4, 40);
            Assert.That((hidden, queued, others), Is.EqualTo((2, 1, 0)), "from the button of the menu");
            Assert.That(scroll.Offset.Y, Is.Zero, "the list stands while a row is swiped");

            Swipe(width * .5, width * .45, -100);
            Assert.That((hidden, queued, others), Is.EqualTo((2, 1, 0)), "a finger that goes up scrolls");
            Assert.That(scroll.Offset.Y, Is.GreaterThan(50));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ASwipeToTheLeftHasAHintOfItsOwnAndTheScreenReaderHasTheSwipesAsActions()
    {
        var feedback = new DesignBehaviorTests.Feedback();
        var row = new TrackRow { Model = new("Трек", "Исполнитель", "Альбом", TimeSpan.FromMinutes(3)), Haptics = feedback };
        int hidden = 0, queued = 0;
        row.QueueAtEndRequested += () => queued++;
        row.SetLeftSwipe("Скрыть", Icons.VisibilityOff, () => hidden++);
        var window = DesignTestApp.Show(new StackPanel { Children = { row } });
        try
        {
            var surface = row.GetVisualDescendants().OfType<ItemSurface>().Single();
            string?[] Spoken() => RowActions.Of("com.app:id/" + AutomationProperties.GetAutomationId(surface)).Select(action => action.Label).ToArray();
            Assert.That(Spoken(), Is.EqualTo(new[] { "В конец очереди", "Скрыть" }));
            RowActions.Of(AutomationProperties.GetAutomationId(surface))[1].Run();
            Assert.That(hidden, Is.EqualTo(1));

            var width = row.Bounds.Width;
            window.MouseDown(new(width * .8, 30), MouseButton.Left);
            window.MouseMove(new(width * .4, 30));
            window.UpdateLayout();
            var hint = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Скрыть");
            var stripe = hint.GetVisualAncestors().OfType<Border>().First();
            Assert.That(stripe.Bounds.Right, Is.EqualTo(width).Within(1));
            Assert.That(stripe.Bounds.Width, Is.EqualTo(width * .4).Within(1));
            Assert.That(feedback.Events, Is.EqualTo(new[] { Haptic.Confirm }));
            window.MouseUp(new(width * .4, 30), MouseButton.Left);
            Assert.That((hidden, queued), Is.EqualTo((2, 0)));

            row.Model = row.Model with { UnavailableReason = "Скрыт" };
            row.SetLeftSwipe("Вернуть", Icons.Undo, () => hidden--);
            Assert.That(Spoken(), Is.EqualTo(new[] { "Вернуть" }));
            row.SetLeftSwipe(null);
            Assert.That(Spoken(), Is.Empty);
        }
        finally { window.Close(); }
        Assert.That(RowActions.Of("com.app:id/other"), Is.Empty);
    }

    [AvaloniaTest]
    public void TrackPressCoversTheFullRowIncludingTheOverflowAreaWithoutScaling()
    {
        var row = new TrackRow { Model = new("Трек", "Исполнитель", "Альбом", TimeSpan.FromMinutes(3)) };
        int plays = 0, menus = 0;
        row.PlayRequested += () => plays++;
        row.MenuRequested += () => menus++;
        var window = DesignTestApp.Show(new StackPanel { Children = { row } }, ThemeVariant.Dark);
        try
        {
            var play = row.GetVisualDescendants().OfType<ItemSurface>().Single();
            var overflow = row.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("icon"));
            AssertItemFeedback(window, row, play);
            AssertArtworkFeedback(window, row.ArtworkSlot);
            Tap(window, At(row, window, 2, 2));
            Tap(window, At(row, window, row.Bounds.Width - 2, row.Bounds.Height - 2));
            Tap(window, At(overflow, window, 24, 24));
            Assert.That((plays, menus), Is.EqualTo((2, 1)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void MenuLessContinueCardKeepsItsTapAfterAHoldAndMenuCardConsumesIt()
    {
        var resume = new ContinueTile("Продолжить");
        var album = new AlbumCard("Альбом", "Исполнитель", DateTimeOffset.MinValue, TimeProvider.System);
        int resumed = 0, opened = 0, menus = 0;
        resume.Click += (_, _) => resumed++;
        album.Click += (_, _) => opened++;
        album.MenuRequested += () => menus++;
        var window = DesignTestApp.Show(new StackPanel { Children = { resume, album } });
        try
        {
            foreach (var card in new MediaCard[] { resume, album })
            {
                var point = At(card, window, card.Bounds.Width - 2, card.Bounds.Height - 2);
                window.MouseDown(point, MouseButton.Left);
                Shell.ShellHarness.Wait(TimeSpan.FromMilliseconds(850));
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.That((resumed, opened, menus), Is.EqualTo((1, 0, 1)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void SettingsPlayerChoiceAndFilterRowsAcceptAllFourCorners()
    {
        int settingsClicks = 0, choiceClicks = 0, toggles = 0;
        var settings = new SettingsRow("Настройка", activate: () => settingsClicks++);
        var choice = Player.PlayerSheets.Row("Выбор", () => choiceClicks++);
        var filter = Ui.CheckRow("Фильтр", false);
        filter.IsCheckedChanged += (_, _) => toggles++;
        var window = DesignTestApp.Show(new StackPanel
        {
            // A row of a sheet reaches over the padding of the sheet to its sides.
            Children = { settings, new Decorator { Child = choice, Padding = new Thickness(BottomSheet.Inset, 0) }, filter },
        });
        try
        {
            foreach (var row in new Control[] { settings, choice, filter })
            {
                Assert.That(row.Bounds.Height, Is.GreaterThanOrEqualTo(48));
                Assert.That(row.Bounds.Width, Is.EqualTo(window.Bounds.Width));
                foreach (double x in new[] { 2, row.Bounds.Width - 2 })
                    foreach (double y in new[] { 2, row.Bounds.Height - 2 })
                        Tap(window, At(row, window, x, y));
            }
            Assert.That((settingsClicks, choiceClicks, toggles), Is.EqualTo((4, 4, 4)));
            AssertItemFeedback(window, settings, settings.FocusTarget);
            AssertItemFeedback(window, choice, choice);
            AssertItemFeedback(window, filter, filter);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void CardsShareFullPressFeedbackInBothThemes()
    {
        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var album = new AlbumCard("Альбом", "Исполнитель", DateTimeOffset.MinValue, TimeProvider.System);
            var artist = new ArtistCard("Исполнитель");
            var resume = new ContinueTile("Продолжить");
            var window = DesignTestApp.Show(new StackPanel { Children = { album, artist, resume } }, theme);
            try
            {
                foreach (var card in new MediaCard[] { album, artist, resume })
                    AssertItemFeedback(window, card, card);

                AssertArtworkFeedback(window, album.Cover);
                AssertArtworkFeedback(window, artist.Picture);
            }
            finally { window.Close(); }
        }
    }

    private static void AssertArtworkFeedback(Window window, Artwork artwork)
    {
        var shade = artwork.GetVisualDescendants().OfType<Border>()
            .Single(border => border.Classes.Contains("artwork-feedback"));
        Assert.That(shade.Transitions!.OfType<Avalonia.Animation.DoubleTransition>().Single().Duration, Is.EqualTo(Motion.Press));
        shade.Transitions = null;
        Assert.That(shade.Opacity, Is.Zero);
        var point = At(artwork, window, artwork.Bounds.Width / 2, artwork.Bounds.Height / 2);
        window.MouseDown(point, MouseButton.Left);
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(shade.Bounds.Size, Is.EqualTo(artwork.Bounds.Size));
                Assert.That(shade.TranslatePoint(default, artwork), Is.EqualTo(new Point()));
                Assert.That(shade.Background, Is.EqualTo(Brushes.Black));
                Assert.That(shade.Opacity, Is.EqualTo(.12));
                Assert.That(shade.IsHitTestVisible, Is.False);
            });
        }
        finally { window.MouseUp(new Point(window.ClientSize.Width - 2, window.ClientSize.Height - 2), MouseButton.Left); }
        Assert.That(shade.Opacity, Is.Zero);
    }

    [AvaloniaTest]
    public void LargeTypeInNarrowTrackAndHealthRowsLeavesRoomForTheTrailingAction()
    {
        const string title = "Очень длинное название трека, которое целиком не помещается в строку";
        var track = new TrackRow { Model = new(title, "Исполнитель", "Альбом", TimeSpan.FromMinutes(250)) };
        var health = new SettingsRow(title, activate: () => { }) { Description = "Нужно проверить" };
        var menu = Ui.IconButton(Icons.MoreVert, "Действия", () => { });
        health.SetAction(menu);
        var window = DesignTestApp.Show(new StackPanel { Children = { track, health } }, font: new Font(1.3), width: 260);
        try
        {
            var titleLabel = track.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title);
            var trackMenu = track.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("icon"));
            var healthLabel = health.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title);
            Assert.Multiple(() =>
            {
                Assert.That(titleLabel.FontSize, Is.GreaterThan(15));
                Assert.That(titleLabel.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
                Assert.That(titleLabel.Bounds.Width, Is.GreaterThan(0));
                Assert.That(At(titleLabel, window, titleLabel.Bounds.Width, 0).X, Is.LessThan(At(trackMenu, window, 0, 0).X));
                Assert.That(At(healthLabel, window, healthLabel.Bounds.Width, 0).X, Is.LessThanOrEqualTo(At(menu, window, 0, 0).X));
                Assert.That(At(menu, window, menu.Bounds.Width, 0).X, Is.LessThanOrEqualTo(window.ClientSize.Width));
            });
            AssertItemFeedback(window, track, track.GetVisualDescendants().OfType<ItemSurface>().Single());
            AssertItemFeedback(window, health, health.FocusTarget);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ARowWithItsOwnActionIsTwoStopsForTheScreenReader([Values(1, 2)] double scale)
    {
        var row = new SettingsRow("ogg-flac 20.oga", activate: () => { }) { Description = "Music/PocketMusic/Inbox · Ogg FLAC · 1,8 КБ" };
        row.SetAction(Ui.IconButton(Icons.MoreVert, "Действия, ogg-flac 20.oga", () => { }));
        var window = DesignTestApp.Show(row, font: new Font(scale));
        try
        {
            static IEnumerable<AutomationPeer> Tree(AutomationPeer peer) => peer.GetChildren().SelectMany(child => Tree(child).Prepend(child));
            var named = Tree(ControlAutomationPeer.CreatePeerForElement(row)).Select(peer => peer.GetName()).Where(name => name.Any(char.IsLetterOrDigit));
            Assert.That(named, Is.EqualTo(new[] { "ogg-flac 20.oga, Music/PocketMusic/Inbox · Ogg FLAC · 1,8 КБ", "Действия, ogg-flac 20.oga" }),
                "the row and its action, not again the title and the second line on their own");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ATextButtonSaysItsLabelOnce([Values("text", "primary", "secondary")] string style)
    {
        var button = PocketMusic.Settings.SettingsLayout.Button("Готово", () => { }, style);
        var window = DesignTestApp.Show(button);
        try
        {
            static IEnumerable<AutomationPeer> Tree(AutomationPeer peer) => peer.GetChildren().SelectMany(child => Tree(child).Prepend(child));
            var peer = ControlAutomationPeer.CreatePeerForElement(button);
            var names = Tree(peer).Prepend(peer).Select(node => node.GetName()).Where(name => name.Length > 0);
            Assert.That(names, Is.EqualTo(new[] { "Готово" }), "TalkBack read «Готово. Button. Готово»");
        }
        finally { window.Close(); }
    }

    internal static void AssertInside(Control child, Control container)
    {
        var origin = child.TranslatePoint(default, container)!.Value;
        Assert.That(origin.X, Is.GreaterThanOrEqualTo(-.5), child.Name);
        Assert.That(origin.X + child.Bounds.Width, Is.LessThanOrEqualTo(container.Bounds.Width + .5), child.Name);
        Assert.That(child.Bounds.Width, Is.GreaterThan(0), child.Name);
    }

    [AvaloniaTest]
    public void NarrowSheetAtLargeTypeKeepsTheLongTitleChoicesAndFooterInTheirOwnSlots()
    {
        var title = Player.PlayerSheets.Header("Длинный заголовок листа, который переносится на несколько строк");
        var row = Ui.Row("Очень длинное название альбома для проверки ширины строки", () => { });
        var footer = Ui.Button("Продолжить загрузку выбранного альбома", () => { }, "primary");
        var sheet = new BottomSheet(title, new StackPanel { Children = { row } }, footer);
        var window = DesignTestApp.Show(sheet, font: new Font(1.3), width: 280);
        try
        {
            var rowTitle = row.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(title.TextLayout.TextLines.Count, Is.GreaterThan(1));
                Assert.That(rowTitle.TextTrimming, Is.EqualTo(TextTrimming.CharacterEllipsis));
                Assert.That(At(title, window, 0, title.Bounds.Height).Y, Is.LessThanOrEqualTo(At(sheet.Body, window, 0, 0).Y));
                Assert.That(At(sheet.Body, window, 0, sheet.Body.Bounds.Height).Y, Is.LessThanOrEqualTo(At(footer, window, 0, 0).Y));
                AssertInside(title, sheet);
                AssertInside(rowTitle, row);
                AssertInside(footer, sheet);
            });
            DesignResourceTests.AssertSharedRows(sheet);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void SeekCommitsOnReleaseAndSharesTheTimeLabelSetting()
    {
        var settings = new MemorySettings();
        var bar = new SeekBar(settings) { Duration = 240 };
        var window = DesignTestApp.Show(new StackPanel { Children = { bar } });
        List<double> requests = [];
        bar.SeekRequested += requests.Add;
        try
        {
            window.MouseDown(new(180, 24), MouseButton.Left);
            Assert.That(requests, Is.Empty);
            window.MouseUp(new(180, 24), MouseButton.Left);
            Assert.That(requests, Is.EqualTo(new[] { 120d }));
            var peer = (IRangeValueProvider)ControlAutomationPeer.CreatePeerForElement((Control)bar.Children[0]);
            List<(object?, object?)> changes = [];
            List<object?> announcedNames = [];
            ((AutomationPeer)peer).PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeValuePatternIdentifiers.ValueProperty) changes.Add((e.OldValue, e.NewValue));
                if (e.Property == AutomationElementIdentifiers.NameProperty) announcedNames.Add(e.NewValue);
            };
            peer.SetValue(peer.Value + peer.SmallChange);
            peer.SetValue(peer.Value);
            Assert.That(changes, Is.EqualTo(new[] { (120d, 130d) }));
            Assert.That(requests.Last(), Is.EqualTo(130));
            Assert.That(announcedNames, Is.EqualTo(new[] { AutomationProperties.GetName(bar.Children[0]) }));
            var scroll = (IScrollProvider)peer;
            scroll.Scroll(ScrollAmount.SmallIncrement, ScrollAmount.NoAmount);
            Assert.That(requests.Last(), Is.EqualTo(140));
            scroll.Scroll(ScrollAmount.SmallDecrement, ScrollAmount.NoAmount);
            Assert.That(requests.Last(), Is.EqualTo(130));
            var toggle = bar.GetVisualDescendants().OfType<Button>().Single();
            Assert.That(toggle.Content, Is.EqualTo("−1:50"));
            window.UpdateLayout();
            var remaining = toggle.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "−1:50");
            var elapsed = bar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Text == "2:10");
            Assert.That(At(remaining, window, 0, 0).Y, Is.EqualTo(At(elapsed, window, 0, 0).Y));
            Assert.That((remaining.FontSize, remaining.LineHeight), Is.EqualTo((elapsed.FontSize, elapsed.LineHeight)));
            Tap(window, At(toggle, window, 20, 20));
            Assert.That(toggle.Content, Is.EqualTo("4:00"));
            Assert.That(settings.Get("player.time_label"), Is.EqualTo("total"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task NewPageAcceptsInputDuringSlideAndReducedMotionUsesFade()
    {
        var app = (App)Application.Current!;
        int clicks = 0;
        // A static tap target keeps button press feedback out of the page-frame comparison.
        var target = new Border
        {
            Width = 220, Height = 96, Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        target.Tapped += (_, _) => clicks++;
        var incoming = new Border { Background = Brushes.DarkGreen, Margin = new Thickness(12), Child = target };
        var previous = new Border { Background = Brushes.Crimson, IsVisible = false };
        var window = DesignTestApp.Show(new Grid { Children = { previous, incoming } });
        try
        {
            var transition = Motion.Create(TransitionKind.ForwardSlide, app.Motion);
            var finalFrame = DesignTestApp.Frame(window);
            var task = transition.Start(previous, incoming, true, default);
            Assert.That(DesignTestApp.Frame(window), Is.Not.EqualTo(finalFrame));
            await Task.Delay(50);
            Tap(window, At(target, window, target.Bounds.Width / 2, target.Bounds.Height / 2));
            Assert.That(clicks, Is.EqualTo(1));
            await task;
            Assert.That(previous.IsVisible, Is.False);
            Assert.That(DesignTestApp.Frame(window), Is.EqualTo(finalFrame));
            await transition.Start(previous, incoming, true, default);
            Assert.That(DesignTestApp.Frame(window), Is.EqualTo(finalFrame));
            app.Motion.Reduce(true);
            var reduced = Motion.Create(TransitionKind.ForwardSlide, app.Motion);
            Assert.That((reduced.Kind, reduced.Duration), Is.EqualTo((TransitionKind.ReducedFade, TimeSpan.FromMilliseconds(120))));
        }
        finally { app.Motion.Reduce(false); window.Close(); }
    }

    [AvaloniaTest]
    public void IconsActuallyRenderDistinctFilledAndOutlinedGlyphs()
    {
        var icon = new PmIcon { Text = Icons.Favorite };
        var window = DesignTestApp.Show(icon);
        try
        {
            byte[] outline = DesignTestApp.Frame(window);
            icon.IsFilled = true;
            Assert.That(DesignTestApp.Frame(window), Is.Not.EqualTo(outline));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task FastNavigationSettlesTheFirstTransitionBeforeStartingAnother()
    {
        var oldPage = new Border();
        var middlePage = new Border();
        var lastPage = new Border();
        var window = DesignTestApp.Show(new Grid { Children = { oldPage, middlePage, lastPage } });
        var transition = new PageTransition(TransitionKind.CrossFade);
        try
        {
            var first = transition.Start(oldPage, middlePage, true, default);
            var second = transition.Start(middlePage, lastPage, true, default);
            Assert.That(oldPage.IsVisible, Is.False);
            await Task.WhenAll(first, second);
            Assert.That((middlePage.IsVisible, lastPage.IsVisible), Is.EqualTo((false, true)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheCoversOfAShelfStandInOneLineWhenACardHasNoSecondLineOfText()
    {
        var full = new AlbumCard("А", "Б", DateTimeOffset.MinValue, TimeProvider.System);
        var bare = new AlbumCard("В", "", DateTimeOffset.MinValue, TimeProvider.System);
        var window = DesignTestApp.Show(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { full, bare } });
        try
        {
            Assert.That(bare.Bounds.Height, Is.EqualTo(full.Bounds.Height));
            Assert.That(bare.Cover.TranslatePoint(default, window)!.Value.Y, Is.EqualTo(full.Cover.TranslatePoint(default, window)!.Value.Y));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheMenuSignOfACardIsSeenOverALightAndADarkCover([Values("Light", "Dark")] string theme)
    {
        var card = new AlbumCard("А", "Б", DateTimeOffset.MinValue, TimeProvider.System);
        var cell = card.WithMenu(() => { });
        var window = DesignTestApp.Show(cell);
        window.RequestedThemeVariant = theme == "Light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
        window.UpdateLayout();
        try
        {
            var more = cell.GetVisualDescendants().OfType<Button>().Single(button => button != card);
            var face = more.GetVisualDescendants().OfType<ContentPresenter>().Single(part => part.Name == "PART_ContentPresenter");
            var sign = ((ISolidColorBrush)more.Foreground!).Color;
            var backing = ((ISolidColorBrush)face.Background!).Color;
            Assert.Multiple(() =>
            {
                Assert.That(Math.Min(more.Bounds.Width, more.Bounds.Height), Is.GreaterThanOrEqualTo(48));
                Assert.That(face.Bounds.Width, Is.EqualTo(32));
                // The lightest cover under the circle gives the weakest contrast.
                var under = (byte)(255 * (255 - backing.A) / 255);
                Assert.That(sign.R - under, Is.GreaterThan(120));
                Assert.That(backing, Is.EqualTo(Color.FromArgb(backing.A, 0, 0, 0)));
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AnEmptyStateHasItsSignTextsAndButtonsOnOneAxis()
    {
        var state = new EmptyState(Icons.Search, "Заголовок", "Короткий текст", "Найти", new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
        var window = DesignTestApp.Show(state);
        try
        {
            var labels = state.Children.OfType<TextBlock>().ToList();
            Assert.That(labels, Has.Count.EqualTo(2));
            foreach (var label in labels)
            {
                var line = label.TextLayout.TextLines[0];
                Assert.That(label.Bounds.X + line.Start + line.Width / 2, Is.EqualTo(state.Bounds.Width / 2).Within(1), label.Text);
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AStateOnAPage_ScrollsToItsButtonInALowWindow_AndGoesWithItsPage()
    {
        var state = new ErrorState("Заголовок", string.Join(' ', Enumerable.Repeat("Здесь появятся исполнители", 4)), "", new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
        var page = state.InPage();
        var window = DesignTestApp.Show(new Panel { Children = { page } }, font: new Font(2));
        window.Height = 320;
        try
        {
            DesignTestApp.AssertReachable(window, state.Children.OfType<Button>().Single());
            state.IsVisible = false;
            Assert.That(page.IsVisible, Is.False, "a hidden state leaves the touches to the rows under it");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AThreeDigitNumberOfATrackIsWholeAtTheLargestFont_AndThePlayingSignMovesNothing([Values(1, 2)] int font)
    {
        TrackRow Row(int track) => new() { Model = new("Трек", "Исполнитель", "Альбом", TimeSpan.FromMinutes(3)) { Variant = RowVariant.Album, AlbumArtist = "Исполнитель", Number = track } };
        TrackRow first = Row(7), last = Row(188);
        var window = DesignTestApp.Show(new StackPanel { Children = { first, last } }, font: new Font(font));
        try
        {
            TextBlock Label(TrackRow row, string text) => row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == text);
            double Left(TrackRow row) => Label(row, "Трек").TranslatePoint(default, window)!.Value.X;
            var number = Label(last, "188");
            Assert.That(number.TextLayout.TextLines, Has.Count.EqualTo(1));
            var free = new TextBlock { Text = "188", FontSize = number.FontSize, FontFamily = number.FontFamily, FontWeight = number.FontWeight };
            free.Measure(Size.Infinity);
            Assert.That(number.Bounds.Width, Is.GreaterThanOrEqualTo(free.DesiredSize.Width));
            Assert.That(Label(first, "7").Bounds.Width, Is.EqualTo(32), "the usual place");

            var before = Left(last);
            last.Model = last.Model with { State = TrackState.Playing };
            window.UpdateLayout();
            Assert.That(Left(last), Is.EqualTo(before));
            Assert.That(number.Opacity, Is.Zero, "the sign takes its place");
            last.Model = last.Model with { State = TrackState.Idle };
            window.UpdateLayout();
            Assert.That(number.Opacity, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheButtonsOfAnErrorStandUnderItsTexts()
    {
        var state = new ErrorState("Заголовок", "Короткий текст", "EIO", new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
        var window = DesignTestApp.Show(state);
        try
        {
            var buttons = state.Children.OfType<Button>().ToList();
            Assert.That(buttons, Has.Count.EqualTo(2));
            Assert.That(buttons.Select(b => b.Bounds.Center.X), Has.All.EqualTo(state.Bounds.Width / 2).Within(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheExplanationOfAnEmptyStateIsReadToItsEndAtTheLargestFont()
    {
        var text = string.Join(' ', Enumerable.Repeat("Здесь появятся исполнители", 4));
        var state = new EmptyState(Icons.Search, "Заголовок", text);
        var window = DesignTestApp.Show(state, font: new Font(2));
        try
        {
            var lines = state.Children.OfType<TextBlock>().Last().TextLayout.TextLines;
            Assert.That(lines, Has.Count.GreaterThan(3));
            Assert.That(lines.Any(line => line.HasCollapsed), Is.False);
            Assert.That(lines.Sum(line => line.Length), Is.GreaterThanOrEqualTo(text.Length));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void GalleryGridReflowsInPlaceAndUsesOneColumnAtLargeScale()
    {
        var grid = new AdaptiveGridPanel
        {
            Children = {new AlbumCard("А","Б",DateTimeOffset.MinValue,TimeProvider.System),
            new AlbumCard("В","Г",DateTimeOffset.MinValue,TimeProvider.System)}
        };
        var viewport = new Border { Width = 360, Child = grid };
        var window = DesignTestApp.Show(viewport, font: new Font(1.3), width: 720);
        try
        {
            Assert.That(grid.Columns, Is.EqualTo(2));
            viewport.Width = 720;
            window.UpdateLayout();
            Assert.That(grid.Bounds.Width, Is.EqualTo(720));
            Assert.That(grid.Columns, Is.EqualTo(AdaptiveGrid.Columns(720, 1.3)));
            Typography.Apply(window.Resources, new Font(1.5));
            window.UpdateLayout();
            Assert.That(grid.Columns, Is.EqualTo(1));
            Assert.That(grid.Children[1].Bounds.Y, Is.GreaterThan(grid.Children[0].Bounds.Y));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void ALineOfTheGridIsAsHighAsItsOwnTallestCard()
    {
        var grid = new AdaptiveGridPanel { RowSpacing = 16, Children = { new Border { Height = 80 }, new Border { MinHeight = 50 }, new Border { MinHeight = 40 }, new Border { MinHeight = 40 } } };
        var window = DesignTestApp.Show(new Border { Width = 360, Child = grid }, width: 720);
        try
        {
            Assert.That(grid.Columns, Is.EqualTo(2));
            Assert.That(grid.Children[1].Bounds.Height, Is.EqualTo(80), "the cards of one line are equally high");
            Assert.That(grid.Children[2].Bounds, Is.EqualTo(new Rect(0, 96, 180, 40)), "the next line has no empty room");
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AppRequiresTheHostServiceProvider()
    {
        var host = App.Services;
        try
        {
            App.Services = null;
            Assert.That(() => new App().Initialize(), Throws.InvalidOperationException.With.Message.Contains("App.Services"));
        }
        finally { App.Services = host; }
    }

    [AvaloniaTest]
    public void OnlyDebugOffersGalleryAndEveryActionHasAnAdequateTarget()
    {
        var app = (App)Application.Current!;
        Assert.That(app.CreateStartView(null), Is.TypeOf<PocketMusic.Shell.ShellView>());
        var gallery = app.CreateStartView("gallery");
#if DEBUG
        Assert.That(gallery, Is.TypeOf<DesignSystem.Gallery.DesignSystemGalleryView>());
        var window = DesignTestApp.Show(gallery);
        try
        {
            using var frame = window.CaptureRenderedFrame();
            Assert.That(frame, Is.Not.Null);
            var shelf = gallery.GetVisualDescendants().OfType<Shelf>().Single();
            Assert.That(At(shelf, window, 0, 0).X, Is.Zero);
            Assert.That(shelf.Bounds.Width, Is.EqualTo(window.ClientSize.Width));
            foreach (var b in gallery.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible))
            {
                Assert.That(Math.Min(b.Bounds.Width, b.Bounds.Height), Is.GreaterThanOrEqualTo(48), b.Content?.ToString());
                if (b.Classes.Contains("icon")) Assert.That(AutomationProperties.GetName(b), Is.Not.Null.And.Not.Empty);
            }
        }
        finally { window.Close(); }
#else
        Assert.That(gallery,Is.TypeOf<PocketMusic.Shell.ShellView>());
#endif
    }
}
