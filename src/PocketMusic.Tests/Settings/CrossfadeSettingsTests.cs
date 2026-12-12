using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using static PocketMusic.Tests.Settings.SettingsViewTests;

namespace PocketMusic.Tests.Settings;

/// <summary>
/// «Кроссфейд» and «Мягкая пауза и перемотка» in «Воспроизведение».
/// </summary>
public sealed class CrossfadeSettingsTests
{
    [Test]
    public void AfterAnUpdateTheCrossfadeIsOffAndSoftFadesAreOn()
    {
        var store = new TestSettingsStore();
        Assert.Multiple(() =>
        {
            Assert.That(store.Get(SettingsKeys.Crossfade), Is.Zero);
            Assert.That(store.Get(SettingsKeys.Smooth), Is.False);
            Assert.That(SettingsKeys.Normalize("playback.smooth", "off"), Is.Null);
            Assert.That(SettingsKeys.Normalize("playback.smooth", "on"), Is.EqualTo("on"));
            Assert.That(store.Get(SettingsKeys.SoftFades), Is.True);
            Assert.That(SettingsKeys.Crossfade.Parse("40"), Is.EqualTo(12), "longer than 12 s is 12 s");
            Assert.That(SettingsKeys.Crossfade.Parse("-3"), Is.Zero);
            Assert.That(SettingsKeys.Crossfade.Parse("шесть"), Is.Zero);
            Assert.That(SettingsKeys.Normalize("playback.crossfade.seconds", "0"), Is.Null, "the default is not stored");
            Assert.That(SettingsKeys.Normalize("playback.crossfade.seconds", "6"), Is.EqualTo("6"));
            Assert.That(SettingsKeys.Normalize("playback.softfades", "false"), Is.EqualTo("false"));
            Assert.That(SettingsKeys.Normalize("playback.softfades", "true"), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task TheLimitOfTheCachedStreamsIsChosenUnderTheCache()
    {
        var store = new TestSettingsStore();
        var cache = new NetworkTracks.FakeStreamCache();
        using var limit = new Core.NetworkTracks.NetworkCacheLimit(store, cache);
        using var fixture = new SettingsViewFixture(store: store, networkCache: limit);
        var host = new SheetHost { Page = new SettingsView(fixture.Model) };
        var window = DesignTestApp.Show(host);
        try
        {
            var row = host.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "NetworkCacheRow");
            Assert.That(AutomationProperties.GetName(row.FocusTarget), Does.StartWith("Кэш треков из сети, выбор, 500 МБ"));

            Click((Button)row.FocusTarget);
            var options = Visible<RadioButton>(host).ToArray();
            Assert.That(options.Select(AutomationProperties.GetName), Is.EqualTo(new[] { "250 МБ", "500 МБ", "1 ГБ", "2 ГБ" }));
            Click(options[0]);
            await limit.Pending;
            Dispatcher.UIThread.RunJobs();

            Assert.That((row.Value, cache.Limit), Is.EqualTo(("250 МБ", 250L * 1024 * 1024)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ChoosingSixSecondsShowsItInTheRowAndStoresIt()
    {
        using var fixture = new SettingsViewFixture();
        var view = new SettingsView(fixture.Model);
        var host = new SheetHost { Page = view };
        var window = DesignTestApp.Show(host);
        try
        {
            var row = Row(view, "Кроссфейд");
            Assert.Multiple(() =>
            {
                Assert.That(row.Value, Is.EqualTo("Выключен"));
                Assert.That(row.Description, Is.EqualTo("Альбомы по порядку играют без наплыва"));
                Assert.That(AutomationProperties.GetName(row.FocusTarget), Does.StartWith("Кроссфейд, выбор, Выключен"));
            });

            Click((Button)row.FocusTarget);
            Assert.That(host.IsOpen, Is.True);
            var options = Visible<RadioButton>(host).Select(AutomationProperties.GetName).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(options, Has.Count.EqualTo(13));
                Assert.That(options.First(), Is.EqualTo("Выключен"));
                Assert.That(options.Last(), Is.EqualTo("12 с"));
                Assert.That(VisibleText(host).Select(text => text.Text), Does.Contain("Альбомы по порядку играют без наплыва"),
                    "the sheet explains the albums");
                Assert.That(AutomationProperties.GetName(Visible<RadioButton>(host).Single(option => option.IsChecked == true)), Is.EqualTo("Выключен"));
            });

            Click(Visible<RadioButton>(host).Single(option => AutomationProperties.GetName(option) == "6 с"));
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(fixture.Store.Get(SettingsKeys.Crossfade), Is.EqualTo(6));
                Assert.That(Row(view, "Кроссфейд").Value, Is.EqualTo("6 с"), "the row shows the new value");
                Assert.That(host.IsOpen, Is.False);
            });
        }
        finally
        {
            window.Close();
            await fixture.Store.SetAsync(SettingsKeys.Crossfade, 0);
        }
    }

    [AvaloniaTest]
    public async Task SoftFadesSwitchOff()
    {
        using var fixture = new SettingsViewFixture();
        var view = new SettingsView(fixture.Model);
        var window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            var toggle = Row(view, "Мягкая пауза и перемотка");
            Assert.That(toggle.IsOn, Is.True, "on by default");
            Click((Button)toggle.FocusTarget);
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(fixture.Store.Get(SettingsKeys.SoftFades), Is.False);
                Assert.That(toggle.IsOn, Is.False);
                Assert.That(AutomationProperties.GetName(toggle.FocusTarget), Does.StartWith("Мягкая пауза и перемотка, переключатель, выключен"));
            });
        }
        finally
        {
            window.Close();
            await fixture.Store.SetAsync(SettingsKeys.SoftFades, true);
        }
    }

    [AvaloniaTest]
    public async Task AtTheLargestFontTheRowsAreReadable()
    {
        using var fixture = new SettingsViewFixture();
        await fixture.Store.SetAsync(SettingsKeys.Crossfade, 12);
        var view = new SettingsView(fixture.Model);
        var window = DesignTestApp.Show(new SheetHost { Page = view }, font: new DesignControlTests.Font(2));
        try
        {
            foreach (var label in new[] { "Кроссфейд", "Плавные переходы", "Мягкая пауза и перемотка" })
            {
                var row = Row(view, label);
                row.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                var texts = row.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible && !string.IsNullOrEmpty(text.Text)).ToList();
                Assert.That(texts.Select(text => text.Text), Does.Contain(label));
                foreach (var text in texts)
                {
                    Assert.That(text.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False, $"«{text.Text}» is not cut");
                    Assert.That(text.Bounds.Width, Is.LessThanOrEqualTo(row.Bounds.Width + 0.5), $"«{text.Text}» fits the row");
                }

                Assert.That(row.Bounds.Height, Is.GreaterThanOrEqualTo(48));
            }

            Assert.That(Row(view, "Кроссфейд").Value, Is.EqualTo("12 с"));
            Assert.That(VisibleText(Row(view, "Кроссфейд")).Select(text => text.Text), Does.Contain("12 с"));
        }
        finally
        {
            window.Close();
            await fixture.Store.SetAsync(SettingsKeys.Crossfade, 0);
        }
    }

    [AvaloniaTest]
    public void SmoothIsAnIndependentWholeRowSwitch()
    {
        using var fixture = new SettingsViewFixture();
        var view = new SettingsView(fixture.Model);
        var window = DesignTestApp.Show(new SheetHost { Page = view });
        try
        {
            var row = Row(view, "Плавные переходы");
            Assert.That(row.IsOn, Is.False);
            Assert.That(row.Description, Is.EqualTo("Переход начинается, где трек затихает; длина зависит от темпа и тональности"));
            Assert.That(row.FocusTarget.Bounds.Size, Is.EqualTo(row.Bounds.Size));
            Click((Button)row.FocusTarget);
            Dispatcher.UIThread.RunJobs();
            Assert.That(row.IsOn, Is.True);
            Assert.That(fixture.Store.Get(SettingsKeys.Smooth), Is.True);
            Assert.That(fixture.Store.Get(SettingsKeys.Crossfade), Is.Zero);
            Assert.That(AutomationProperties.GetName(row.FocusTarget), Does.StartWith("Плавные переходы, переключатель, включён"));
            Click((Button)row.FocusTarget);
            Dispatcher.UIThread.RunJobs();
            Assert.That(fixture.Store.Get(SettingsKeys.Smooth), Is.False);
        }
        finally { window.Close(); }
    }
}
