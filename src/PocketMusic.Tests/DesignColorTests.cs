using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;
using PocketMusic.DesignSystem;
using PocketMusic.Player;

namespace PocketMusic.Tests;

public sealed class DesignColorTests
{
    [Test]
    public void ContrastAndPerceptualSpaceMatchReferences()
    {
        Assert.That(Rgb.FromBytes(140, 147, 160).Contrast(Rgb.FromBytes(38, 42, 51)), Is.EqualTo(4.65).Within(.02));
        Assert.That(Rgb.FromBytes(111, 118, 130).Contrast(Rgb.FromBytes(28, 31, 38)), Is.EqualTo(3.60).Within(.03));
        foreach (var color in Samples(200))
        {
            var result = color.ToLab().Polar;
            var back = new Oklab(result.L, result.C * Math.Cos(result.H), result.C * Math.Sin(result.H)).ToRgb();
            Assert.That(new[] { Math.Abs(color.R - back.R), Math.Abs(color.G - back.G), Math.Abs(color.B - back.B) }.Max(), Is.LessThan(1d / 255));
        }
    }

    private static IEnumerable<Rgb> Samples(int count)
    {
        Random random = new(303);
        for (int i = 0; i < count; i++) yield return new(random.NextDouble(), random.NextDouble(), random.NextDouble());
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AccentRespectsCoverageHueChromaAndContrast(bool dark)
    {
        var red = Rgb.FromBytes(255, 0, 0);
        var gray = new Swatch(Rgb.FromBytes(128, 128, 128), 1);
        var palette = new ArtworkPalette(new(default, .049), new(red, .05), gray);
        var resolved = AccentResolver.Resolve(palette, dark);
        Assert.That(resolved.ToLab().Polar.H, Is.EqualTo(red.ToLab().Polar.H).Within(Math.PI / 36));
        Assert.That(resolved.ToLab().Polar.C, Is.LessThanOrEqualTo(.14001));
        Assert.That(resolved.Contrast(AccentResolver.Label(dark)), Is.GreaterThanOrEqualTo(4.5));
        foreach (var empty in new ArtworkPalette?[] { null, new(), new(gray) })
            Assert.That(AccentResolver.Resolve(empty, dark), Is.EqualTo(AccentResolver.Default(dark)));
        Assert.That(AccentResolver.Resolve(palette, dark, false), Is.EqualTo(AccentResolver.Default(dark)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void EveryTransitionIncludingInterruptionsPreservesContrast(bool dark)
    {
        var animator = new AccentAnimator(AccentResolver.Default(dark));
        var now = TimeSpan.Zero;
        foreach (var raw in Samples(205))
        {
            var target = AccentResolver.Resolve(new(new(raw, 1)), dark);
            var first = animator.At(now);
            animator.Retarget(now, target, dark);
            Assert.That(animator.At(now), Is.EqualTo(first));
            for (int i = 0; i <= 64; i++)
                Assert.That(animator.At(now + TimeSpan.FromMilliseconds(400 * i / 64d)).Contrast(AccentResolver.Label(dark)),
                    Is.GreaterThanOrEqualTo(4.5));
            Assert.That(animator.At(now + TimeSpan.FromMilliseconds(400)).Packed, Is.EqualTo(target.Packed));
            now += TimeSpan.FromMilliseconds(150);
        }
    }

    [Test]
    public void ArtworkScrimProtectsBrightTextZonesAndHashIsStable()
    {
        foreach (var color in new[] { Rgb.FromBytes(255, 255, 255), Rgb.FromBytes(255, 255, 0), default })
            foreach (var minimum in new[] { .4, .7 })
            {
                var alpha = ArtworkScrim.Opacity(Enumerable.Repeat(color, 96), minimum);
                Assert.That(color.Mix(default, alpha).Contrast(new(1, 1, 1)), Is.GreaterThanOrEqualTo(4.5));
                if (color == default) Assert.That(alpha, Is.EqualTo(minimum));
            }
        Assert.That(ArtworkScrim.AlbumColor("Kid A").Packed, Is.EqualTo(0x833e2c));
        Assert.That(ArtworkScrim.AlbumColor("Kid A").Packed, Is.EqualTo(ArtworkScrim.AlbumColor("ＫＩＤ A").Packed));
    }

    [AvaloniaTest]
    public void BothThemesRenderAndEveryForegroundWorksOnEverySurface()
    {
        foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            var label = new TextBlock { Text = "Ёё" };
            var window = DesignTestApp.Show(label, theme);
            try
            {
                Assert.That(window.CaptureRenderedFrame(), Is.Not.Null);
                Rgb Read(string key)
                {
                    Assert.That(label.TryFindResource(key, theme, out var value), Is.True, key);
                    var color = ((ISolidColorBrush)value!).Color;
                    return Rgb.FromBytes(color.R, color.G, color.B);
                }
                foreach (var background in new[] { "Bg.Base", "Surface1", "Surface2", "Surface3" })
                    foreach (var role in new[] { "Text.Primary", "Text.Secondary", "Text.Tertiary", "State.Error", "State.Warning", "State.Success", "Accent.Default" })
                        Assert.That(Read(role).Contrast(Read(background)), Is.GreaterThanOrEqualTo(4.5), $"{theme}/{role}/{background}");
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaTest]
    public async Task NewThemeServiceRestoresSavedChoice()
    {
        await using var library = await TempLibrary.CreateAsync();
        var settings = new SettingsStore(library.Writer, library.Time, library.Log.For<SettingsStore>());
        var first = new ThemeService(new Application(), settings);
        await first.ApplyAsync(Appearance.Light);

        var reloaded = new SettingsStore(library.Writer, library.Time, library.Log.For<SettingsStore>());
        reloaded.Reload();
        var next = new Application();
        var restored = new ThemeService(next, reloaded);
        Assert.That((restored.Choice, next.RequestedThemeVariant), Is.EqualTo((Appearance.Light, ThemeVariant.Light)));
        await restored.ApplyAsync(Appearance.Dark);
        Assert.That(next.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Dark));
        await restored.ApplyAsync(Appearance.System);
        Assert.That(next.RequestedThemeVariant, Is.EqualTo(ThemeVariant.Default));
        Assert.That(library.Count("SELECT count(*) FROM app_setting"), Is.Zero);
    }

    private sealed class PaletteStub : IArtworkPalette
    {
        public Task<ArtworkPalette> ReadAsync(string id, Func<Stream> open, CancellationToken token) =>
            Task.FromResult(new ArtworkPalette(new Swatch(new(1, 0, 0), 1)));
    }

    [AvaloniaTest]
    public async Task PlayingCoverAccentReturnsToThemeDefaultWithoutStoppingPlayback()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Catalogue.WithArtwork = true;
        var application = new Application();
        var clock = new FakeTimeProvider();
        var settings = new SettingsStore(shell.Library.Writer, clock, shell.Library.Log.For<SettingsStore>());
        var theme = new ThemeService(application, settings, clock: clock);
        await theme.ApplyAsync(Appearance.Dark);
        PlaybackArtworkAccent.Observe(shell.Session, theme.Global, new PaletteStub(), _ => Stream.Null, NullLogger.Instance);
        shell.StartAlbum();
        ShellHarness.PumpUntil(() => shell.Session.Cover is not null);
        Assert.That(shell.Session.Cover, Is.Not.Null);
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Dispatcher.UIThread.RunJobs();

        var brush = (ISolidColorBrush)application.Resources["Accent"]!;
        var palette = new ArtworkPalette(new Swatch(new(1, 0, 0), 1));
        Assert.That(brush.Color.ToUInt32(), Is.EqualTo(0xff000000 | AccentResolver.Resolve(palette, true).Packed));
        await theme.ApplyAsync(Appearance.Light);
        Assert.That(brush.Color.ToUInt32(), Is.EqualTo(0xff000000 | AccentResolver.Resolve(palette, false).Packed));
        await theme.SetArtworkEnabledAsync(false);
        Assert.That(brush.Color.ToUInt32(), Is.EqualTo(0xff000000 | AccentResolver.Default(false).Packed));
        Assert.That(shell.Session.IsPlaying, Is.True);
    }

    [AvaloniaTest]
    public async Task ScreenAndAppAccentsFollowThemeAndPreferenceInPlace()
    {
        var app = (App)Application.Current!;
        var inside = new Border();
        var outside = new Border();
        var screen = new Border { Child = inside };
        var window = DesignTestApp.Show(new StackPanel { Children = { screen, outside } });
        var service = app.Theme;
        ISolidColorBrush Brush(Control c, string key) => (ISolidColorBrush)c.FindResource(c.ActualThemeVariant, key)!;
        try
        {
            await service.ApplyAsync(Appearance.Dark);
            Assert.That(Brush(outside, "Bg.Base").Color, Is.EqualTo(Color.Parse("#0B0C0F")));
            using var local = service.ForScreen(screen);
            await local.LoadAsync("red", () => Stream.Null, new PaletteStub());
            ((FakeTimeProvider)App.Services!.GetRequiredService<TimeProvider>()).Advance(TimeSpan.FromMilliseconds(400));
            Dispatcher.UIThread.RunJobs();
            var target = AccentResolver.Resolve(new ArtworkPalette(new Swatch(new(1, 0, 0), 1)), true);
            Assert.That(Brush(inside, "Accent").Color.ToUInt32(), Is.EqualTo(0xff000000 | target.Packed));
            Assert.That(Brush(inside, "Accent").Color, Is.Not.EqualTo(Brush(outside, "Accent").Color));
            await service.SetArtworkEnabledAsync(false);
            Assert.That(Brush(inside, "Accent").Color, Is.EqualTo(Brush(outside, "Accent.Default").Color));
            await service.ApplyAsync(Appearance.Light);
            Assert.That(Brush(outside, "Bg.Base").Color, Is.EqualTo(Colors.White));
            Assert.That(Brush(outside, "Accent").Color, Is.EqualTo(Brush(outside, "Accent.Default").Color));
        }
        finally { await service.SetArtworkEnabledAsync(true); await service.ApplyAsync(Appearance.System); window.Close(); }
    }
}
