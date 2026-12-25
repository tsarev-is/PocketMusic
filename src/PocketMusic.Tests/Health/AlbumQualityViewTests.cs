using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using PocketMusic.Upgrades;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The check of the albums on the screen: the question and the section «Есть копии лучше» in «Загрузки».
/// </summary>
public sealed class AlbumQualityViewTests
{
    [AvaloniaTest]
    [TestCase(1.0, "ru", false)]
    [TestCase(2.0, "ru", true)]
    [TestCase(2.0, "en", false)]
    public async Task TheBetterCopiesWaitInDownloadsWithTheirTwoAnswers(double scale, string language, bool light)
    {
        using var _ = TestLanguage.Use(language);
        await using var scene = await Scene.CreateAsync(on: true, scale: scale, theme: light ? ThemeVariant.Light : ThemeVariant.Dark);
        var first = await scene.Rig.AlbumAsync("Группа крови", "mp3", 138);
        var second = await scene.Rig.AlbumAsync("Звезда по имени Солнце и другие песни, которые вошли в это длинное издание");
        await Task.Run(() => scene.Rig.RunAsync());
        ShellHarness.PumpUntil(() => scene.Model.AttentionCount == 2);
        Assert.That(scene.Model.AttentionCount, Is.EqualTo(2), "counted on the button of the downloads");

        scene.Open();

        Assert.Multiple(() =>
        {
            Assert.That(scene.Texts, Does.Contain(AlbumQualityTexts.Found).And.Contain("Группа крови").And.Contain("Кино")
                .And.Contain(language == "ru" ? "MP3 320 · Soulseek вместо MP3 138" : "MP3 320 · Soulseek instead of MP3 138"));
            Assert.That(scene.Shell.Get<Control>("DownloadsEmpty").IsVisible, Is.False);
            foreach (var name in new[] { "OfferReplace." + first, "OfferRefuse." + first, "OfferReplace." + second, "OfferRefuse." + second })
            {
                var bounds = scene.Shell.BoundsInWindow(scene.Shell.Get<Button>(name));
                Assert.That((bounds.Height >= 48, bounds.Left >= 0, bounds.Right <= scene.Shell.Window.Width), Is.EqualTo((true, true, true)), name);
            }
        });
        Assert.That(AutomationProperties.GetName(scene.Shell.Get<Button>("OfferReplace." + first)), Is.EqualTo(FileSwapTexts.Replace + ": Группа крови"));

        scene.Shell.Click("OfferReplace." + first);
        Assert.That(scene.Files.Found, Is.EqualTo(new[] { first }), "the sheet «Найти копию лучше» of the album");

        var kept = scene.Shell.Get<Control>("AlbumOffer." + second);
        scene.Shell.Click("OfferRefuse." + first);
        ShellHarness.PumpUntil(() => scene.Model.AttentionCount == 1 && scene.Shell.Find<Control>("AlbumOffer." + first) is null);
        Assert.That(scene.Shell.Get<Control>("AlbumOffer." + second), Is.SameAs(kept));
        scene.Shell.Click("OfferRefuse." + second);
        ShellHarness.PumpUntil(() => scene.Model.AttentionCount == 0 && !scene.Texts.Contains(AlbumQualityTexts.Found));
        Assert.That(scene.Texts, Does.Not.Contain(AlbumQualityTexts.Found));
    }

    [AvaloniaTest]
    [TestCase(1.0)]
    [TestCase(2.0)]
    public async Task ACopyWhosePeerIsOfflineSaysSo_AndReplaceLooksForAnother_ATrackWaitsBesideTheAlbums(double scale)
    {
        await using var scene = await Scene.CreateAsync(on: true, scale: scale, reachable: false);
        var album = await scene.Rig.AlbumAsync("Группа крови");
        var track = await scene.Rig.LooseTrackAsync("Кукушка");
        scene.Rig.Answer = (facts, _) => Task.FromResult(AlbumQualityRig.FoundCopy(facts, "mp3", 320));
        scene.Rig.TrackAnswer = (facts, _) => Task.FromResult(AlbumQualityRig.ForTrack(facts, copies: [("Soulseek", "mp3", 320)]));
        await Task.Run(() => scene.Rig.RunAsync());
        ShellHarness.PumpUntil(() => scene.Model.AttentionCount == 2);
        scene.Open();
        Assert.That(scene.Shell.Find<Control>("TrackOffer." + track), Is.Not.Null, "a single track waits beside the albums");

        scene.Shell.Click("OfferReplace." + album);
        ShellHarness.PumpUntil(() => scene.Shell.Find<Control>("OfferUnavailable." + album) is { IsEffectivelyVisible: true });
        scene.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(scene.Texts, Does.Contain(AlbumQualityTexts.Unavailable));
            Assert.That(scene.Files.Found, Is.EqualTo(new[] { album }), "the sheet «Найти копию лучше» of the album looks for another copy");
            var replace = scene.Shell.Get<Button>("OfferReplace." + album);
            var bounds = scene.Shell.BoundsInWindow(replace);
            Assert.That((bounds.Height >= 48, bounds.Left >= 0, bounds.Right <= scene.Shell.Window.Width), Is.EqualTo((true, true, true)));
            Assert.That((replace.IsEnabled, replace.Content), Is.EqualTo((true, (object)FileSwapTexts.Replace)));
        });
        scene.Shell.Click("OfferReplace." + album);
        ShellHarness.PumpUntil(() => scene.Files.Found.Count == 2);
        Assert.That(scene.Files.Found, Is.EqualTo(new[] { album, album }), "a copy known to be out of reach leads on too");
    }

    [AvaloniaTest]
    [TestCase(1.0)]
    [TestCase(2.0)]
    public async Task WhatWasReplacedAutomaticallyIsListed_AndRestorePreviousBringsItBack(double scale)
    {
        await using var scene = await Scene.CreateAsync(on: true, scale: scale, automatic: true);
        var album = await scene.Rig.AlbumAsync("Группа крови");
        scene.Rig.Answer = (facts, _) => Task.FromResult(AlbumQualityRig.FoundCopy(facts, "mp3", 320));
        await Task.Run(() => scene.Rig.RunAsync());
        await scene.Rig.HashAsync();
        await scene.Rig.Services.QualityReplacement.SetAsync(true);
        await Task.Run(() => scene.Quality.Replacements!.RunAsync(default));
        var swap = await scene.Rig.SwappedAsync(album);
        var id = scene.Rig.Library.Read(c => PocketMusic.Core.Library.Data.Sql.Scalar<long>(c, "SELECT id FROM quality_replacement"));
        await scene.Model.RefreshAsync();
        scene.Open();

        Assert.Multiple(() =>
        {
            Assert.That(scene.Shell.Find<Control>("AutoReplaced." + id), Is.Not.Null);
            Assert.That(scene.Texts, Does.Contain(AlbumQualityTexts.Replaced).And.Contain("MP3 320 · Soulseek вместо MP3 128"));
            Assert.That(scene.Model.AttentionCount, Is.Zero, "nothing waits for the owner");
            var bounds = scene.Shell.BoundsInWindow(scene.Shell.Get<Button>("ReplacedRestore." + id));
            Assert.That((bounds.Height >= 48, bounds.Left >= 0, bounds.Right <= scene.Shell.Window.Width), Is.EqualTo((true, true, true)));
        });

        scene.Shell.Click("ReplacedRestore." + id);
        ShellHarness.PumpUntil(() => scene.Shell.Find<Control>("AutoReplaced." + id) is null);
        Assert.That(scene.Undone, Is.EqualTo(new[] { swap }));
    }

    [AvaloniaTest]
    public async Task AClosedPageOfDownloadsListensToNoReplacementsAnyMore()
    {
        await using var scene = await Scene.CreateAsync(on: true, automatic: true);
        var replacements = scene.Quality.Replacements!;
        Assert.That(Listens(), Is.True);
        scene.Model.Dispose();
        Assert.That(Listens(), Is.False);

        bool Listens() => typeof(QualityReplacements).GetField(nameof(QualityReplacements.Changed), BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(replacements) is Action changed && changed.GetInvocationList().Any(listener => listener.Target == scene.Model);
    }

    [AvaloniaTest]
    [TestCase(1.0)]
    [TestCase(2.0)]
    public async Task DownloadsAskOnceWhetherToCheck_AndTheSheetTellsWhatGoesOut(double scale)
    {
        await using var scene = await Scene.CreateAsync(on: false, scale: scale);
        scene.Open();
        Assert.That(scene.Prompt, Is.False, "no downloaded album, no question");

        await scene.Rig.AlbumAsync("Альбом");
        await scene.Quality.RefreshAsync();
        ShellHarness.PumpUntil(() => scene.Prompt);
        scene.Settle();
        foreach (var name in new[] { "AlbumQualityTurnOn", "AlbumQualityLater" })
        {
            var bounds = scene.Shell.BoundsInWindow(scene.Shell.Get<Button>(name));
            Assert.That((bounds.Height >= 48, bounds.Left >= 0, bounds.Right <= scene.Shell.Window.Width), Is.EqualTo((true, true, true)), name);
        }

        scene.Shell.Click("AlbumQualityTurnOn");
        scene.Settle();
        var sheet = scene.Shell.Get<Control>("AlbumQualitySheet").GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? "").ToList();
        Assert.That(sheet, Does.Contain(AlbumQualityTexts.Sends).And.Contain(AlbumQualityTexts.When).And.Contain(AlbumQualityTexts.Result).And.Contain(AlbumQualityTexts.Never)
            .And.Contain("YouTube Music: используется").And.Contain("Bandcamp: используется").And.Contain("Soulseek: вход не выполнен, не используется")
            .And.Contain("MusicBrainz: используется"));
        Assert.That(scene.Rig.Services.AlbumQuality.Enabled, Is.False);
        var accept = scene.Shell.BoundsInWindow(scene.Shell.Get<Button>("AlbumQualityAccept"));
        Assert.That((accept.Height >= 48, accept.Right <= scene.Shell.Window.Width, accept.Bottom <= scene.Shell.Window.Height), Is.EqualTo((true, true, true)));

        scene.Shell.Click("AlbumQualityNotNow");
        scene.Settle();
        Assert.That((scene.Rig.Services.AlbumQuality.Enabled, scene.Prompt), Is.EqualTo((false, true)), "closing the sheet answers nothing");
        scene.Shell.Click("AlbumQualityTurnOn");
        scene.Settle();
        scene.Shell.Click("AlbumQualityAccept");
        ShellHarness.PumpUntil(() => scene.Rig.Services.AlbumQuality.Enabled && !scene.Prompt);
        Assert.That((scene.Rig.Services.AlbumQuality.Enabled, scene.Prompt), Is.EqualTo((true, false)));
    }

    [AvaloniaTest]
    public async Task NotNowHidesTheQuestionForGood()
    {
        await using var scene = await Scene.CreateAsync(on: false);
        await scene.Rig.AlbumAsync("Альбом");
        scene.Open();
        ShellHarness.PumpUntil(() => scene.Prompt);
        scene.Settle();

        scene.Shell.Click("AlbumQualityLater");
        await scene.Quality.RefreshAsync();
        scene.Settle();

        Assert.That((scene.Prompt, scene.Rig.Services.AlbumQuality.Enabled), Is.EqualTo((false, false)));
    }

    private sealed class AlbumFiles : IAlbumFileActions
    {
        public List<long> Found { get; } = [];

        public void FindBetterCopy(long releaseId) => Found.Add(releaseId);

        public void Complete(long releaseId)
        {
        }

        public void EditTags(long releaseId)
        {
        }
    }

    private sealed class Scene : IAsyncDisposable
    {
        private readonly IServiceProvider? _previous = App.Services;

        public required AlbumQualityRig Rig { get; init; }

        public required ShellHarness Shell { get; init; }

        public required DownloadsViewModel Model { get; init; }

        public required AlbumQualityViewModel Quality { get; init; }

        public AlbumFiles Files { get; } = new();

        public bool Prompt => Shell.Find<Control>("AlbumQualityPrompt") is { IsEffectivelyVisible: true };

        public IReadOnlyList<string> Texts => Shell.Window.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "").ToList();

        /// <summary>
        /// The groups «Вернуть прежнюю» brought back.
        /// </summary>
        public List<long> Undone { get; init; } = [];

        public static async Task<Scene> CreateAsync(bool on, double scale = 1, ThemeVariant? theme = null, bool? reachable = null, bool automatic = false)
        {
            var rig = await AlbumQualityRig.CreateAsync(on);
            var undone = new List<long>();
            var quality = new AlbumQualityViewModel(rig.Services, rig.Offers, new MemorySettings(), NullLogger<AlbumQualityViewModel>.Instance,
                quality: rig.Quality, replacement: reachable is { } peer ? rig.Replacement(peer) : null,
                replacements: automatic ? rig.Automatic(undone: undone) : null);
            DownloadsViewModel? model = null;
            var shell = ShellHarness.Create(fontScale: scale, theme: theme, configureRoots: (h, _) => h.AddDownloads(model = new DownloadsViewModel(rig.H.Coordinator, h.Navigator,
                h.Settings, rig.Library.Storage, announcer: h.Announcer, time: rig.Time, covers: h.TrackInfo, libraryEvents: rig.Library.Events, albumQuality: quality)));
            var scene = new Scene { Rig = rig, Shell = shell, Model = model!, Quality = quality, Undone = undone };
            App.Services = new Layered(new ServiceCollection().AddSingleton<IAlbumFileActions>(scene.Files).BuildServiceProvider(), scene._previous);
            return scene;
        }

        public void Open()
        {
            Shell.OpenDownloads();
            Settle();
        }

        public void Settle()
        {
            Shell.View.FinishTransitions();
            Shell.Pump();
            ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
        }

        public async ValueTask DisposeAsync()
        {
            App.Services = _previous;
            Model.Dispose();
            await Shell.DisposeAsync();
            await Rig.DisposeAsync();
        }
    }

    private sealed class Layered(IServiceProvider own, IServiceProvider? fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => own.GetService(serviceType) ?? fallback?.GetService(serviceType);
    }
}
