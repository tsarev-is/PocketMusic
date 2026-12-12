using System.Globalization;
using System.IO.Compression;
using PocketMusic.Core.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Imports;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Imports;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;
using PocketMusic.Views;
using static PocketMusic.Tests.Imports.AccountTransferTests;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// The account transfer, the database problem screen and «Что приложение отправляло» in English and Russian at font scale 200 %.
/// </summary>
public sealed class ImportsLanguageTests
{
    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task AccountTransferIntroAndPreviewSpeakTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        var culture = Culture(language);
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var model = new AccountTransferViewModel(service, new Picker(), new LocalFileSystem(), new TestLog().For<AccountTransferViewModel>());
        var window = DesignTestApp.Show(new AccountTransferView(model, new AccountTransferRef(), new Navigator()), font: new DesignControlTests.Font(2));
        try
        {
            await model.LoadPastAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.That(Texts(window), Is.SupersetOf(new[]
            {
                Resource("Transfer.Transfer", culture), Resource("Transfer.Spotify", culture), Resource("Transfer.Vk", culture),
                Resource("Transfer.TakeoutGaps", culture),
            }));

            var plan = await service.PlanAsync(Export([new("Road", [Track("First"), Track("Second")])]));
            model.ShowPlan(plan);
            Dispatcher.UIThread.RunJobs();
            var summary = ShellHarness.Find<TextBlock>(window, "TransferSummary")!;
            Assert.That(summary.Text, Does.StartWith("1 " + Nouns(language)));
            Assert.That(Texts(window), Does.Contain(Resource("Transfer.Playlists", culture)));
            var apply = ShellHarness.Find<Button>(window, "TransferApply")!;
            Assert.That(AutomationProperties.GetName(apply), Does.StartWith(Resource("Transfer.Apply", culture).Replace("({0})", "(")));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AnOpenVkArchiveErrorFollowsTheLanguageWithoutReadingTheFileAgain()
    {
        await using var library = await HistoryLibrary.Create();
        var model = new AccountTransferViewModel(Service(library), new Picker(), new LocalFileSystem(), new TestLog().For<AccountTransferViewModel>());
        var target = new AccountTransferRef(Source: "vk");
        model.Initialize(target);
        var path = Path.Combine(library.Root, "wrong.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var entry = new StreamWriter(zip.CreateEntry("wrong.txt").Open()))
            entry.WriteLine("wrong archive");

        var previous = UiLanguage.Of(CultureInfo.CurrentUICulture.Name) ?? UiLanguage.Russian;
        UiLanguage.Apply(UiLanguage.English);
        var window = DesignTestApp.Show(new AccountTransferView(model, target, new Navigator()));
        try
        {
            await model.ReadAsync(new HistoryFileChoice("wrong.zip", path));
            File.Delete(path);
            Assert.That(model.Phase, Is.EqualTo(AccountTransferPhase.Error));
            Assert.That(Texts(window), Does.Contain("Doesn't look like a VK data archive"));
            UiLanguage.Apply(UiLanguage.Russian);
            Assert.That(Texts(window), Does.Contain("Не похоже на архив данных VK"));
            UiLanguage.Apply(UiLanguage.English);
            Assert.That(Texts(window), Does.Contain("Doesn't look like a VK data archive"));
        }
        finally
        {
            window.Close();
            UiLanguage.Apply(previous);
        }
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public void DatabaseProblemSpeaksTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        var culture = Culture(language);
        var status = new FakeCollectionStatus { Status = CollectionStatus.MigrationFailed };
        var problem = new FakeProblem { Problem = new MigrationResult(MigrationStatus.Failed, 1, 2, Error: "no such table") };
        var model = new DatabaseProblemViewModel(status, problem, new FakeDiagnostics(), new TestSettingsStore());
        var window = DesignTestApp.Show(new DatabaseProblemView { DataContext = model }, font: new DesignControlTests.Font(2));
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.That(Texts(window), Does.Contain(Resource("DataSafety.MigrationFailedTitle", culture)));
            Assert.That(window.GetVisualDescendants().OfType<Button>().Select(button => button.Content as string),
                Does.Contain(Resource("DataSafety.ExportDiagnostics", culture)));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task OutboundLogSpeaksTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        var culture = Culture(language);
        await using var library = await TempLibrary.CreateAsync();
        var journal = new OutboundJournal(library.Writer, library.Time);
        await journal.SucceedAsync(await journal.BeginAsync(new OutboundIntent(OutboundOperation.SoulseekWishlist), OutboundProvider.Soulseek, false, default));
        await journal.SucceedAsync(await journal.BeginAsync(new OutboundIntent(OutboundOperation.PodcastFeed), OutboundProvider.YandexMusic, false, default));
        var model = new OutboundLogViewModel(journal, library.Time, library.Log.For<OutboundLogViewModel>());
        var window = DesignTestApp.Show(new OutboundLogView { DataContext = model }, font: new DesignControlTests.Font(2));
        try
        {
            Dispatcher.UIThread.RunJobs();
            if (model.RefreshCommand.ExecutionTask is { } loading)
                await loading;
            // The refresh of Loaded runs in the context of the headless dispatcher, which keeps the culture it started with.
            await model.RefreshCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            var texts = Texts(window);
            Assert.That(texts, Is.SupersetOf(new[] { Resource("Outbound.SoulseekWishlist", culture), Resource("Outbound.PodcastFeed", culture) }));
            Assert.That(model.Rows.Select(row => row.Detail), Has.Some.StartWith(Resource("Outbound.YandexMusic", culture)));
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void EnglishTextsDifferFromTheRussianOnes()
    {
        foreach (var key in new[] { "Transfer.Transfer", "Transfer.Playlists", "DataSafety.MigrationFailedTitle", "Outbound.SoulseekWishlist", "Import.SheetTitle" })
            Assert.That(Resource(key, TestLanguage.English), Is.Not.EqualTo(Resource(key, TestLanguage.Russian)), key);
    }

    private static CultureInfo Culture(string language) => language == "ru" ? TestLanguage.Russian : TestLanguage.English;

    private static string Resource(string key, CultureInfo culture) =>
        Strings.ResourceManager.GetString(key, culture) ?? throw new InvalidOperationException(key);

    private static string Nouns(string language) => language == "ru" ? "плейлист" : "playlist";

    private static List<string> Texts(Window window) =>
        window.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "").ToList();

    private sealed class Picker : IHistoryFilePicker
    {
        public Task<HistoryFileChoice?> PickAsync() => Task.FromResult<HistoryFileChoice?>(null);
    }

    private sealed class Navigator : INavigator
    {
        public bool CanOpen(NavRef target) => true;

        public bool Open(NavRef target) => true;
    }
}
