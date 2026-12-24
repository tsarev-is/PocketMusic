using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Settings;

/// <summary>
/// The screen «Эквалайзер», its row in «Звук» and its sheet from «Сейчас играет».
/// </summary>
public sealed class EqualizerViewTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly Window _window;

        internal Fixture(double fontScale = 1, bool enabled = true, OutputKind output = OutputKind.Speaker, Action<Fixture>? arrange = null)
        {
            Status.ReportOutput(output);
            if (enabled)
                Store.SetAsync(EqualizerSettings.Enabled, true).GetAwaiter().GetResult();
            arrange?.Invoke(this);
            Model = new EqualizerViewModel(Store, Status, Announcer);
            View = new EqualizerView(Model);
            _window = DesignTestApp.Show(new SheetHost { Page = View }, font: new DesignControlTests.Font(fontScale));
            Pump();
        }

        internal TestSettingsStore Store { get; } = new();
        internal EqualizerStatus Status { get; } = new();
        internal RecordingAnnouncer Announcer { get; } = new();
        internal EqualizerViewModel Model { get; }
        internal EqualizerView View { get; }

        internal T Get<T>(string name) where T : Control => _window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

        internal void Click(string name) => Click(Get<Button>(name));

        internal void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
        }

        internal static void Pump()
        {
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose() => _window.Close();
    }

    [AvaloniaTest]
    public void BandThumbAndFilledTrackFollowTheCoverAccent()
    {
        using var fixture = new Fixture();
        var panel = fixture.View.Panel;
        var band = fixture.Get<Slider>("EqualizerBand0");
        var first = Color.Parse("#FF7733");
        var next = Color.Parse("#2EBE80");

        foreach (var color in new[] { first, next })
        {
            panel.Resources["Accent"] = new SolidColorBrush(color);
            Fixture.Pump();
            var thumb = band.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.That(thumb.GetVisualDescendants().OfType<Border>().Select(part => (part.Background as ISolidColorBrush)?.Color),
                Does.Contain(color));
            Assert.That(band.GetVisualDescendants().OfType<Border>().Where(part => !thumb.IsVisualAncestorOf(part))
                .Select(part => (part.Background as ISolidColorBrush)?.Color), Does.Contain(color));
        }
    }

    [AvaloniaTest]
    public void TheChosenPresetAndProfileStayReadableWhileTheEqualizerIsOff()
    {
        using var fixture = new Fixture(enabled: false);
        var chosen = fixture.View.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Classes.Contains("selected") || button.Classes.Contains("segment") && button.Classes.Contains("primary")).ToList();
        Assert.That(chosen, Has.Count.GreaterThanOrEqualTo(2));
        foreach (var button in chosen)
        {
            Assert.That(button.IsEffectivelyEnabled, Is.False);
            var label = button.GetVisualDescendants().OfType<TextBlock>().First(text => text is not PmIcon && text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text));
            var fill = ((ISolidColorBrush)button.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First().Background!).Color;
            var ink = ((ISolidColorBrush)label.Foreground!).Color;
            Assert.That(Rgb.FromBytes(ink.R, ink.G, ink.B).Contrast(Rgb.FromBytes(fill.R, fill.G, fill.B)), Is.GreaterThan(7), label.Text);
        }
    }

    [AvaloniaTest]
    public void TheCarProfileIsSelectedOnAConfirmedCar()
    {
        using var fixture = new Fixture(output: OutputKind.Car);
        Assert.That(AutomationProperties.GetName(fixture.Get<Button>("EqualizerSegmentCar")), Is.EqualTo("Машина, сейчас"));
        Assert.That(fixture.Model.Selected, Is.EqualTo(EqualizerProfile.Car));
    }

    [AvaloniaTest]
    public void AtTheLargestFontEveryBandIsReadableAndReachable()
    {
        using var fixture = new Fixture(fontScale: 2, output: OutputKind.Wired);
        var panel = fixture.View.Panel;
        var texts = panel.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(texts.Select(text => text.Text), Is.SupersetOf(new[] { "31\u00A0Гц", "16\u00A0кГц", "Наушники", "сейчас", "0\u00A0дБ" }));
            foreach (var text in texts)
            {
                Assert.That(text.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False, $"«{text.Text}» is not cut");
                Assert.That(text.Bounds.Width, Is.GreaterThanOrEqualTo(text.DesiredSize.Width - 0.5), $"«{text.Text}» fits");
            }
            var bands = fixture.Get<ScrollViewer>("EqualizerBands");
            Assert.That(bands.Extent.Width, Is.GreaterThan(bands.Viewport.Width), "the bands scroll sideways at 200 %");
            Assert.That(fixture.Get<Button>("EqualizerRaise9").Bounds.Height, Is.GreaterThanOrEqualTo(48));
            Assert.That(fixture.Get<Button>("EqualizerLower9").Bounds.Width, Is.GreaterThanOrEqualTo(48));
            Assert.That(fixture.Get<Slider>("EqualizerBand0").Orientation, Is.EqualTo(Avalonia.Layout.Orientation.Vertical));
        });
    }

    [AvaloniaTest]
    public void BandsSayTheirFrequencyAndValueAndTheButtonsMoveThemByHalfADecibel()
    {
        using var fixture = new Fixture();
        var names = Enumerable.Range(0, 10).Select(i => AutomationProperties.GetName(fixture.Get<Slider>($"EqualizerBand{i}"))).ToArray();
        Assert.That(names, Is.EqualTo(new[] { "31 герц, 0 дБ", "62 герца, 0 дБ", "125 герц, 0 дБ", "250 герц, 0 дБ", "500 герц, 0 дБ",
            "1 килогерц, 0 дБ", "2 килогерца, 0 дБ", "4 килогерца, 0 дБ", "8 килогерц, 0 дБ", "16 килогерц, 0 дБ" }));

        fixture.Click("EqualizerRaise2");
        var band = fixture.Get<Slider>("EqualizerBand2");
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Store.Get(EqualizerSettings.Speaker).Bands[2], Is.EqualTo(0.5m));
            Assert.That(fixture.Announcer.Messages, Is.EqualTo(new[] { "125 герц, плюс 0,5 дБ" }));
            Assert.That(AutomationProperties.GetName(band), Is.EqualTo("125 герц, плюс 0,5 дБ"));
            Assert.That(band.Value, Is.EqualTo(0.5));
            Assert.That(AutomationProperties.GetName(fixture.Get<Button>("EqualizerRaise2")), Is.EqualTo("Увеличить, 125 герц"));
            Assert.That(fixture.Get<Chip>("EqualizerPresetCustom").IsVisible, Is.True, "«Своя» appears after a band was edited");
            Assert.That(fixture.Get<Chip>("EqualizerPresetCustom").Selected, Is.True);
        });

        fixture.Click("EqualizerLower2");
        fixture.Click("EqualizerLower2");
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Announcer.Messages.Last(), Is.EqualTo("125 герц, минус 0,5 дБ"));
            Assert.That(fixture.Get<Chip>("EqualizerPresetCustom").IsVisible, Is.True);
        });

        band.Value = 12;
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Store.Get(EqualizerSettings.Speaker).Bands[2], Is.EqualTo(12m));
            Assert.That(fixture.Get<Button>("EqualizerRaise2").IsEnabled, Is.False, "the limit is +12 dB");
        });
    }

    [AvaloniaTest]
    public void AHandEditOfVoiceSelectsCustom()
    {
        using var fixture = new Fixture();
        fixture.Get<Chip>("EqualizerPresetVoice").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Fixture.Pump();
        Assert.That(fixture.Get<Chip>("EqualizerPresetVoice").Selected, Is.True);
        Assert.That(fixture.Get<Chip>("EqualizerPresetCustom").IsVisible, Is.False);

        for (var i = 0; i < 4; i++)
            fixture.Click("EqualizerRaise7");
        var curve = fixture.Store.Get(EqualizerSettings.Speaker);
        Assert.Multiple(() =>
        {
            Assert.That(curve.Preset, Is.EqualTo(EqualizerPreset.Custom));
            Assert.That(curve.Bands[7], Is.EqualTo(4m));
            Assert.That(fixture.Get<Chip>("EqualizerPresetCustom").Selected, Is.True);
            Assert.That(fixture.Get<Chip>("EqualizerPresetVoice").Selected, Is.False);
        });
    }

    [AvaloniaTest]
    public void TheCurrentOutputIsMarkedAndResetLeavesTheOtherOutputsAlone()
    {
        using var fixture = new Fixture(output: OutputKind.Wired, arrange: f =>
        {
            f.Store.SetAsync(EqualizerSettings.Speaker, EqualizerCurve.Of(EqualizerPreset.Voice)).GetAwaiter().GetResult();
            f.Store.SetAsync(EqualizerSettings.Wired, EqualizerCurve.Of(EqualizerPreset.BassBoost)).GetAwaiter().GetResult();
            f.Store.SetAsync(EqualizerSettings.Bluetooth, EqualizerCurve.Of(EqualizerPreset.TrebleBoost)).GetAwaiter().GetResult();
        });
        var wired = fixture.Get<Button>("EqualizerSegmentWired");
        Assert.Multiple(() =>
        {
            Assert.That(AutomationProperties.GetName(wired), Is.EqualTo("Наушники, сейчас"));
            Assert.That(AutomationProperties.GetItemStatus(wired), Is.EqualTo("выбрано"));
            Assert.That(AutomationProperties.GetName(fixture.Get<Button>("EqualizerSegmentSpeaker")), Is.EqualTo("Динамик"));
            Assert.That(fixture.Get<Chip>("EqualizerPresetBassBoost").Selected, Is.True);
        });

        fixture.Click("EqualizerReset");
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Store.Get(EqualizerSettings.Wired), Is.EqualTo(EqualizerCurve.Flat));
            Assert.That(fixture.Store.Get(EqualizerSettings.Speaker), Is.EqualTo(EqualizerCurve.Of(EqualizerPreset.Voice)));
            Assert.That(fixture.Store.Get(EqualizerSettings.Bluetooth), Is.EqualTo(EqualizerCurve.Of(EqualizerPreset.TrebleBoost)));
            Assert.That(fixture.Get<Button>("EqualizerReset").IsEnabled, Is.False, "nothing left to reset");
        });

        fixture.Click("EqualizerSegmentBluetooth");
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Get<Chip>("EqualizerPresetTrebleBoost").Selected, Is.True);
            Assert.That(AutomationProperties.GetItemStatus(fixture.Get<Button>("EqualizerSegmentBluetooth")), Is.EqualTo("выбрано"));
        });

        fixture.Status.ReportOutput(OutputKind.Bluetooth);
        Fixture.Pump();
        Assert.That(AutomationProperties.GetName(fixture.Get<Button>("EqualizerSegmentBluetooth")), Is.EqualTo("Bluetooth, сейчас"));
        Assert.That(AutomationProperties.GetName(wired), Is.EqualTo("Наушники"));
    }

    [AvaloniaTest]
    public void OneSettingForAllStartsFromTheCurrentOutputAndHidesTheSegments()
    {
        using var fixture = new Fixture(output: OutputKind.Wired, arrange: f =>
            f.Store.SetAsync(EqualizerSettings.Wired, EqualizerCurve.Of(EqualizerPreset.BassBoost)).GetAwaiter().GetResult());
        fixture.Click("EqualizerSegmentSpeaker");
        fixture.Click((Button)fixture.Get<SettingsRow>("EqualizerShared").FocusTarget);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Store.Get(EqualizerSettings.Shared), Is.EqualTo(EqualizerCurve.Of(EqualizerPreset.BassBoost)),
                "the switch and its curve are one value: the sound does not change");
            Assert.That(fixture.Get<AdaptiveGridPanel>("EqualizerSegments").IsVisible, Is.False);
            Assert.That(fixture.Get<Chip>("EqualizerPresetBassBoost").Selected, Is.True);
            Assert.That(EqualizerSettings.Effective(fixture.Store, OutputKind.Bluetooth), Is.EqualTo(EqualizerCurve.Of(EqualizerPreset.BassBoost)));
        });
    }

    [AvaloniaTest]
    public void AnUnavailableEffectDisablesTheSwitchAndSaysWhy()
    {
        using var fixture = new Fixture();
        Assert.That(fixture.Get<TextBlock>("EqualizerUnavailable").IsVisible, Is.False);
        fixture.Status.Report(EqualizerAvailability.Unavailable);
        Fixture.Pump();
        var toggle = fixture.Get<SettingsRow>("EqualizerSwitch");
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Get<TextBlock>("EqualizerUnavailable").IsVisible, Is.True);
            Assert.That(fixture.Get<TextBlock>("EqualizerUnavailable").Text, Is.EqualTo("Эквалайзер недоступен на этом устройстве"));
            Assert.That(toggle.FocusTarget.IsEffectivelyEnabled, Is.False);
            Assert.That(toggle.IsOn, Is.False);
            Assert.That(fixture.Get<ScrollViewer>("EqualizerBands").IsEffectivelyEnabled, Is.False);
            Assert.That(fixture.Model.Summary, Is.EqualTo("Выключен"));
        });
    }

    [AvaloniaTest]
    public void TheSwitchTurnsTheEqualizerOnAndOff()
    {
        using var fixture = new Fixture(enabled: false);
        var toggle = fixture.Get<SettingsRow>("EqualizerSwitch");
        Assert.Multiple(() =>
        {
            Assert.That(toggle.IsOn, Is.False, "off after installation");
            Assert.That(fixture.Get<ScrollViewer>("EqualizerBands").IsEffectivelyEnabled, Is.False);
        });
        fixture.Click((Button)toggle.FocusTarget);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Store.Get(EqualizerSettings.Enabled), Is.True);
            Assert.That(toggle.IsOn, Is.True);
            Assert.That(fixture.Get<ScrollViewer>("EqualizerBands").IsEffectivelyEnabled, Is.True);
        });
    }

    [AvaloniaTest]
    public void TheRowOfTheSettingsShowsThePresetOfTheCurrentOutput()
    {
        var store = new TestSettingsStore();
        var status = new EqualizerStatus();
        status.ReportOutput(OutputKind.Bluetooth);
        var equalizer = new EqualizerViewModel(store, status);
        using var settings = new SettingsViewFixture(store: store, equalizer: equalizer);
        var page = new SoundSettingsView(settings.Model);
        var window = DesignTestApp.Show(new SheetHost { Page = page });
        try
        {
            var row = window.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "EqualizerRow");
            var chart = row.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "EqualizerPreview");
            var bars = chart.Children.OfType<Grid>().Select(grid => (Border)grid.Children.Single()).ToArray();
            Assert.That(row.Value, Is.EqualTo("Выключен"));
            Assert.That(chart.Opacity, Is.LessThan(1));

            store.SetAsync(EqualizerSettings.Enabled, true).GetAwaiter().GetResult();
            store.SetAsync(EqualizerSettings.Bluetooth, EqualizerCurve.Of(EqualizerPreset.Voice)).GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
            Assert.That(row.Value, Is.EqualTo("Голос"));
            Assert.That(chart.Opacity, Is.EqualTo(1));
            Assert.That(bars.Select(Grid.GetRow), Does.Contain(1));
            Assert.That(bars.Select(bar => bar.Height), Has.Some.GreaterThan(1));
            Assert.That(AutomationProperties.GetName(row.FocusTarget), Does.StartWith("Эквалайзер,").And.Contain("Голос"));

            status.ReportOutput(OutputKind.Speaker);
            Dispatcher.UIThread.RunJobs();
            Assert.That(row.Value, Is.EqualTo("Ровно"));
            Assert.That(bars.Select(bar => bar.Height), Is.All.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task TheMenuOfNowPlayingOpensTheSheetAtTheCurrentOutput()
    {
        await using var shell = ShellHarness.Create(equalizer: true);
        shell.EqualizerState.ReportOutput(OutputKind.Bluetooth);
        await shell.EqualizerStore.SetAsync(EqualizerSettings.Enabled, true);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        shell.Click("NowPlayingMenuButton");
        NowPlayingViewTests.ClickByName(shell, "Эквалайзер");
        ShellHarness.PumpUntil(() => shell.View.Sheets.GetVisualDescendants().OfType<EqualizerPanel>().Any());
        var sheet = shell.View.Sheets.GetVisualDescendants().OfType<EqualizerPanel>().Single();
        var bluetooth = sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "EqualizerSegmentBluetooth");
        Assert.Multiple(() =>
        {
            Assert.That(AutomationProperties.GetItemStatus(bluetooth), Is.EqualTo("выбрано"));
            Assert.That(AutomationProperties.GetName(bluetooth), Is.EqualTo("Bluetooth, сейчас"));
        });
        Assert.That(shell.View.HandleBack(), Is.True);
        Assert.That(shell.View.Sheets.IsOpen, Is.False);
    }

    // The settings store as the app has it: the value changes at once, the write completes later, or fails.
    private sealed class HeldStore : Core.Settings.ISettingsStore
    {
        private readonly TestSettingsStore _values = new();

        public event Action<string>? Changed
        {
            add => _values.Changed += value;
            remove => _values.Changed -= value;
        }

        internal TaskCompletionSource? Hold { get; set; }
        internal bool Fails { get; set; }
        internal List<string> Writes { get; } = [];

        public T Get<T>(Core.Settings.SettingKey<T> key) => _values.Get(key);

        public async Task SetAsync<T>(Core.Settings.SettingKey<T> key, T value)
        {
            Writes.Add(key.Name);
            await _values.SetAsync(key, value);
            if (Hold is { } hold)
                await hold.Task;
            if (Fails)
                throw new InvalidOperationException("The disk is full.");
        }

        public Task TakeAsync(string key, string? value, long at) => _values.TakeAsync(key, value, at);

        public void Reload()
        {
        }
    }

    [AvaloniaTest]
    public async Task OneSettingForAllIsOneWriteAndEditsDuringItGoToTheSharedCurve()
    {
        var store = new HeldStore();
        var status = new EqualizerStatus();
        status.ReportOutput(OutputKind.Wired);
        await store.SetAsync(EqualizerSettings.Enabled, true);
        await store.SetAsync(EqualizerSettings.Wired, EqualizerCurve.Of(EqualizerPreset.BassBoost));
        store.Writes.Clear();
        var model = new EqualizerViewModel(store, status);

        store.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var sharing = model.SetSharedAsync(true);
        var editing = model.StepAsync(0, up: false);
        store.Hold.SetResult();
        await Task.WhenAll(sharing, editing);
        Assert.Multiple(() =>
        {
            Assert.That(store.Writes, Is.EqualTo(new[] { "playback.eq.shared", "playback.eq.shared" }));
            Assert.That(store.Get(EqualizerSettings.Shared)!.Bands[0], Is.EqualTo(5.5m));
            Assert.That(store.Get(EqualizerSettings.Wired), Is.EqualTo(EqualizerCurve.Of(EqualizerPreset.BassBoost)), "the own curve is untouched");
        });
    }

    [AvaloniaTest]
    public async Task AFailedWriteIsTakenBackAndTheOwnerIsTold()
    {
        var store = new HeldStore();
        var status = new EqualizerStatus();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var messages = new PocketMusic.DesignSystem.SnackbarQueue(clock, new DesignBehaviorTests.Timeout());
        await store.SetAsync(EqualizerSettings.Enabled, true);
        var model = new EqualizerViewModel(store, status, messages: messages, clock: clock);
        store.Fails = true;
        await model.SetSharedAsync(true);
        Dispatcher.UIThread.RunJobs();
        Assert.Multiple(() =>
        {
            Assert.That(model.IsShared, Is.False, "the screen shows what the next start restores");
            Assert.That(store.Get(EqualizerSettings.Shared), Is.Null);
            Assert.That(messages.Current?.Text, Is.EqualTo("Не удалось выполнить действие"));
        });

        await model.ChoosePresetAsync(EqualizerPreset.Voice);
        Assert.That(store.Get(EqualizerSettings.Speaker), Is.EqualTo(EqualizerCurve.Flat));
    }

    [AvaloniaTest]
    public void ADraggedSliderIsSavedAtMostEvery50MillisecondsAndAtOnceWhenLetGo()
    {
        var store = new TestSettingsStore();
        var status = new EqualizerStatus();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        store.SetAsync(EqualizerSettings.Enabled, true).GetAwaiter().GetResult();
        var writes = new List<decimal>();
        store.Changed += key =>
        {
            if (key == EqualizerSettings.Speaker.Name)
                writes.Add(store.Get(EqualizerSettings.Speaker).Bands[3]);
        };
        var model = new EqualizerViewModel(store, status, clock: clock);
        for (var step = 1; step <= 20; step++)
            model.DragBand(3, step * 0.5m);
        Assert.Multiple(() =>
        {
            Assert.That(writes, Is.EqualTo(new[] { 0.5m }), "the first position is heard at once, the rest waits");
            Assert.That(model.Curve.Bands[3], Is.EqualTo(10m), "the screen follows the finger");
        });

        clock.Advance(TimeSpan.FromMilliseconds(EqualizerTuning.DragSaveIntervalMs));
        Dispatcher.UIThread.RunJobs();
        Assert.That(writes, Is.EqualTo(new[] { 0.5m, 10m }), "the last position within 50 ms");

        model.DragBand(3, 11);
        model.DragBand(3, 11.5m);
        model.EndDrag();
        Assert.That(writes.Last(), Is.EqualTo(11.5m), "let go: saved at once");
        clock.Advance(TimeSpan.FromSeconds(1));
        Dispatcher.UIThread.RunJobs();
        Assert.That(writes, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    [TestCase("Dark")]
    [TestCase("Light")]
    public void TheTextOfASegmentTakesTheColorOfItsButton(string theme)
    {
        var store = new TestSettingsStore();
        store.SetAsync(EqualizerSettings.Enabled, true).GetAwaiter().GetResult();
        var status = new EqualizerStatus();
        status.ReportOutput(OutputKind.Bluetooth);
        var view = new EqualizerView(new EqualizerViewModel(store, status));
        // The theme of the app, as on the phone: the accent of the app follows it.
        var app = Avalonia.Application.Current!;
        var before = app.RequestedThemeVariant;
        app.RequestedThemeVariant = theme == "Dark" ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
        Dispatcher.UIThread.RunJobs();
        var window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            foreach (var name in new[] { "EqualizerSegmentBluetooth", "EqualizerSegmentSpeaker" })
            {
                var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
                var texts = button.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
                Assert.That(texts, Is.Not.Empty);
                foreach (var text in texts)
                {
                    Assert.That(text.Foreground, Is.EqualTo(button.Foreground), $"{name}: «{text.Text}»");
                    // The selected segment lies on the accent of the theme of the window.
                    if (name == "EqualizerSegmentBluetooth" && text.Foreground is Avalonia.Media.ISolidColorBrush fore
                        && button.TryFindResource("Accent", button.ActualThemeVariant, out var accent) && accent is Avalonia.Media.ISolidColorBrush back)
                        Assert.That(Rgb(fore.Color).Contrast(Rgb(back.Color)), Is.GreaterThanOrEqualTo(4.5), $"«{text.Text}» in {theme}");
                }
            }
        }
        finally
        {
            window.Close();
            app.RequestedThemeVariant = before;
            Dispatcher.UIThread.RunJobs();
        }

        static Core.Presentation.Color.Rgb Rgb(Avalonia.Media.Color color) => Core.Presentation.Color.Rgb.FromBytes(color.R, color.G, color.B);
    }
}
