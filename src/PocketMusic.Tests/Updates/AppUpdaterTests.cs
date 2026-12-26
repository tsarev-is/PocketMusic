using System.Net;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Updates;
using PocketMusic.DesignSystem;
using PocketMusic.Home;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Updates;

/// <summary>
/// The update of the app from its releases on GitHub: what is asked, what is accepted and what stays on the phone.
/// </summary>
[Category("Smoke")]
public sealed class AppUpdaterTests
{
    private static readonly byte[] Package = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7))];

    private TempLibrary _library = null!;
    private OutboundJournal _journal = null!;
    private ExternalServices _services = null!;
    private MemorySettings _settings = null!;
    private GitHub _gitHub = null!;
    private HttpClient _http = null!;
    private FakeNetwork _network = null!;
    private string _folder = null!;
    private bool _wifi;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _services = new ExternalServices(_settings = new MemorySettings(), _library.Writer);
        _journal = new OutboundJournal(_library.Writer, _library.Time);
        _gitHub = new GitHub();
        _wifi = true;
        _http = new OutboundHttpClientFactory(new OutboundBoundary(_journal, _services, () => _wifi, _library.Log.For<OutboundBoundary>()))
            .CreateClient(_gitHub);
        _network = new FakeNetwork();
        _folder = Path.Combine(Path.GetTempPath(), "pm-updates-" + Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public async Task TearDown()
    {
        _http.Dispose();
        _gitHub.Dispose();
        await _library.DisposeAsync();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private AppUpdater Updater(string installed = "0.8.0", AppUpdateSource? source = null) =>
        new(_http, _folder, installed, _network, _services, _settings, _library.Time, _library.Log.For<AppUpdater>(), source);

    private string[] Files() => Directory.Exists(_folder) ? [.. Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)!)] : [];

    [Test]
    public async Task ACheckOffersTheNewVersionAndADownloadMakesItReady()
    {
        var updater = Updater();
        Assert.That(updater.State, Is.EqualTo(AppUpdateState.Unknown));

        await updater.CheckAsync();
        Assert.That((updater.State, updater.Version, updater.Size), Is.EqualTo((AppUpdateState.Available, "0.9.0", (long)Package.Length)));
        Assert.That(_gitHub.Requests, Is.EqualTo(new[] { "https://api.github.com/repos/tsarev-is/PocketMusic/releases/latest" }), "nothing is downloaded yet");

        await updater.DownloadAsync();
        Assert.That(updater.State, Is.EqualTo(AppUpdateState.Ready));
        Assert.That(await File.ReadAllBytesAsync(updater.Package!), Is.EqualTo(Package));
        Assert.That(Files(), Is.EqualTo(new[] { "PocketMusic-0.9.0.apk" }), "no part is left");
        var entries = await _journal.ReadAsync();
        Assert.That(entries.Select(e => (e.Operation, e.Provider, e.Ok)), Is.All.EqualTo(((OutboundOperation?)OutboundOperation.AppUpdate, (OutboundProvider?)OutboundProvider.GitHub, true)));
    }

    [TestCase("0.9.0")]
    [TestCase("0.10.0")]
    [TestCase("1.0.0")]
    public async Task TheSameOrANewerInstalledVersionIsCurrent(string installed)
    {
        var updater = Updater(installed);
        await updater.CheckAsync();
        Assert.That((updater.State, updater.Version), Is.EqualTo((AppUpdateState.Current, (string?)null)));
    }

    [Test]
    public async Task VersionsAreComparedAsNumbers()
    {
        _gitHub.Version = "0.10.0";
        var updater = Updater("0.9.0");
        await updater.CheckAsync();
        Assert.That((updater.State, updater.Version), Is.EqualTo((AppUpdateState.Available, "0.10.0")));
    }

    [Test]
    public async Task APackageWithAnotherHashIsDeleted()
    {
        _gitHub.Digest = new string('0', 64);
        var updater = Updater();
        await updater.CheckAsync();
        await updater.DownloadAsync();
        Assert.That((updater.State, updater.Package), Is.EqualTo((AppUpdateState.Failed, (string?)null)));
        Assert.That(Files(), Is.Empty);
    }

    [TestCase("wrong address")]
    [TestCase("no digest")]
    [TestCase("no package")]
    [TestCase("no version")]
    public async Task AReleaseDescribedInAnotherWayIsRefusedWithoutADownload(string change)
    {
        _gitHub.Change = change;
        var updater = Updater();
        await updater.CheckAsync();
        await updater.DownloadAsync();
        Assert.That(updater.State, Is.EqualTo(AppUpdateState.Failed));
        Assert.That(_gitHub.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AMissingReleaseAndAMissingNetworkAreToldApart()
    {
        _gitHub.Status = HttpStatusCode.NotFound;
        var updater = Updater();
        await updater.CheckAsync();
        Assert.That(updater.State, Is.EqualTo(AppUpdateState.NotFound));

        _network.IsConnected = false;
        await updater.CheckAsync();
        Assert.That(updater.State, Is.EqualTo(AppUpdateState.NoNetwork));
        Assert.That(_gitHub.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ADownloadedPackageIsReadyAfterARestartAndGoesAfterTheInstallation()
    {
        var first = Updater();
        await first.CheckAsync();
        await first.DownloadAsync();

        var restarted = Updater();
        Assert.That((restarted.State, restarted.Version), Is.EqualTo((AppUpdateState.Ready, "0.9.0")));
        _network.IsConnected = false;
        await restarted.CheckAsync();
        Assert.That(restarted.State, Is.EqualTo(AppUpdateState.Ready), "a failed check does not take the package away");

        var installed = Updater("0.9.0");
        Assert.That((installed.State, installed.Package), Is.EqualTo((AppUpdateState.Unknown, (string?)null)));
        Assert.That(Files(), Is.Empty);
    }

    [Test]
    public async Task TheDailyWorkDownloadsOnceOverWiFiAndFollowsItsSwitch()
    {
        var updater = Updater();
        updater.Automatic = false;
        Assert.That(await updater.RunAutomaticallyAsync(default), Is.False);
        Assert.That(_gitHub.Requests, Is.Empty);

        updater.Automatic = true;
        _wifi = false;
        Assert.That(await updater.RunAutomaticallyAsync(default), Is.False);
        Assert.That(_gitHub.Requests, Is.Empty, "never over mobile data");

        _wifi = true;
        Assert.That(await updater.RunAutomaticallyAsync(default), Is.True);
        Assert.That(updater.State, Is.EqualTo(AppUpdateState.Ready));
        Assert.That(await updater.RunAutomaticallyAsync(default), Is.False, "the owner has heard of this version");
        Assert.That(_gitHub.Requests.Count(r => r.EndsWith(".apk", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public async Task ALaterReleaseReplacesADownloadedOneThatWasNotInstalled()
    {
        var updater = Updater("0.4.0");
        Assert.That(await updater.RunAutomaticallyAsync(default), Is.True);
        var earlier = updater.Package!;

        _gitHub.Version = "0.14.0";
        var seen = new List<AppUpdateState>();
        updater.Changed += () => seen.Add(updater.State);
        await updater.CheckAtOpeningAsync();
        Assert.That(seen, Is.EqualTo(new[] { AppUpdateState.Available }), "the downloaded one can be installed until a later one is found");
        Assert.That((updater.Version, updater.IsOffered), Is.EqualTo(("0.14.0", true)));
        Assert.That(earlier, Does.Exist, "its installation may be open");

        Assert.That(await updater.RunAutomaticallyAsync(default), Is.True, "the owner hears of the later version too");
        Assert.That((updater.State, Path.GetFileName(updater.Package)), Is.EqualTo((AppUpdateState.Ready, "PocketMusic-0.14.0.apk")));
        Assert.That(Files(), Is.EqualTo(new[] { "PocketMusic-0.14.0.apk" }));
    }

    [Test]
    public async Task AVersionFoundEarlierIsSkippedWhenALaterOneIsOut()
    {
        var updater = Updater();
        await updater.CheckAsync();
        _gitHub.Version = "0.10.0";
        await updater.DownloadAsync();
        Assert.That((updater.State, updater.Version), Is.EqualTo((AppUpdateState.Ready, "0.10.0")));
        Assert.That(_gitHub.Requests, Has.None.Contain("0.9.0"));

        updater = Updater("0.10.0");
        _gitHub.Version = "0.11.0";
        await updater.CheckAsync();
        _gitHub.Version = "0.12.0";
        await updater.CheckAtOpeningAsync();
        Assert.That((updater.State, updater.Version), Is.EqualTo((AppUpdateState.Available, "0.12.0")));
    }

    [Test]
    public async Task ADownloadedVersionStaysWhenTheLaterOneCannotBeDownloaded()
    {
        var updater = Updater();
        await updater.RunAutomaticallyAsync(default);
        _gitHub.Version = "0.10.0";
        _gitHub.Digest = new string('0', 64);
        Assert.That(await updater.RunAutomaticallyAsync(default), Is.False);
        Assert.That(updater.State, Is.EqualTo(AppUpdateState.Failed));

        var restarted = Updater();
        Assert.That((restarted.State, restarted.Version), Is.EqualTo((AppUpdateState.Ready, "0.9.0")));
    }

    [TestCase("https://api.github.com/repos/tsarev-is/PocketMusic/releases/latest", true)]
    [TestCase("https://github.com/tsarev-is/PocketMusic/releases/download/v0.9.0/PocketMusic-0.9.0.apk", true)]
    [TestCase("https://api.github.com/repos/tsarev-is/PocketMusic/releases/latest?phone=1", false)]
    [TestCase("https://api.github.com/repos/other/PocketMusic/releases/latest", false)]
    [TestCase("https://github.com/other/PocketMusic/releases/download/v0.9.0/PocketMusic-0.9.0.apk", false)]
    [TestCase("https://github.com/tsarev-is/PocketMusic/releases/download/v0.9.0/PocketMusic-0.9.1.apk", false)]
    [TestCase("https://github.com/tsarev-is/PocketMusic/releases/download/v0.9.0/PocketMusic-0.2.0-x86_64.AppImage", true)]
    [TestCase("https://github.com/tsarev-is/PocketMusic/releases/download/v0.9.0/PocketMusic-0.2.0-x64-Setup.exe", true)]
    [TestCase("https://github.com/tsarev-is/PocketMusic/releases/download/desktop-v0.2.0/PocketMusic-0.2.0-x86_64.AppImage", true)]
    [TestCase("https://github.com/tsarev-is/PocketMusic/releases/download/desktop-v0.2.0/PocketMusic-0.2.1-x86_64.AppImage", false)]
    [TestCase("https://github.com/tsarev-is/PocketMusic/releases/download/desktop-latest/PocketMusic-x86_64.AppImage", false)]
    [TestCase("https://release-assets.githubusercontent.com/file", false)]
    public void OnlyTheReleasesOfTheAppCanBeAsked(string address, bool allowed) =>
        Assert.That(OutboundRegistry.HttpProvider(OutboundOperation.AppUpdate, new Uri(address), HttpMethod.Get, redirect: false),
            Is.EqualTo(allowed ? OutboundProvider.GitHub : (OutboundProvider?)null));

    [Test]
    public async Task TheRowChecksDownloadsAndInstalls()
    {
        using var messages = new SnackbarQueue(_library.Time, new DesignBehaviorTests.Timeout());
        var installer = new FakeInstaller();
        var model = new AppUpdateViewModel(Updater(), installer, messages);
        Assert.That((model.Status, model.Action), Is.EqualTo(("Ещё не проверялось", "Проверить")));
        await model.RunAsync();
        Assert.That(model.Status, Does.StartWith("Доступна версия 0.9.0"));
        Assert.That(model.Action, Is.EqualTo("Скачать"));
        await model.RunAsync();
        Assert.That((model.Status, model.Action), Is.EqualTo(("Версия 0.9.0 скачана", "Установить")));
        await model.RunAsync();
        Assert.That(installer.Package, Does.EndWith("PocketMusic-0.9.0.apk"));
    }

    [AvaloniaTest]
    public async Task TheRowsOfTheSettingsFollowTheUpdate()
    {
        using var messages = new SnackbarQueue(_library.Time, new DesignBehaviorTests.Timeout());
        var updater = Updater();
        await using var shell = ShellHarness.Create();
        using var settings = new SettingsViewFixture(shell.Navigator, updates: new AppUpdateViewModel(updater, new FakeInstaller(), messages));
        using var services = SettingsViewTests.Register(shell, settings, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var page = SettingsViewTests.Open<AboutSettingsView>(shell, "Дополнительно", "О приложении");
        var row = SettingsViewTests.Row(page, "Обновление приложения");
        Assert.That(row.Value, Is.EqualTo("Ещё не проверялось"));

        var button = (Button)row.FocusTarget;
        button.BringIntoView();
        shell.Pump();
        shell.Click(button);
        ShellHarness.PumpUntil(() => row.Value!.StartsWith("Доступна версия 0.9.0", StringComparison.Ordinal));

        var automatic = SettingsViewTests.Row(page, "Скачивать обновления автоматически");
        Assert.That(automatic.IsOn, Is.True);
        button = (Button)automatic.FocusTarget;
        button.BringIntoView();
        shell.Pump();
        shell.Click(button);
        ShellHarness.PumpUntil(() => !automatic.IsOn);
        Assert.That(updater.Automatic, Is.False);
    }

    [Test]
    public async Task OpeningTheAppAsksAtMostOnceAnHourAndDownloadsNothing()
    {
        var updater = Updater();
        _network.IsUnmetered = false;
        await updater.CheckAtOpeningAsync();
        Assert.That(_gitHub.Requests, Is.Empty, "never over mobile data");

        _network.IsUnmetered = true;
        _gitHub.Status = HttpStatusCode.NotFound;
        await updater.CheckAtOpeningAsync();
        Assert.That(updater.State, Is.EqualTo(AppUpdateState.Unknown), "a failure nobody asked about is not shown");

        _gitHub.Status = HttpStatusCode.OK;
        await updater.CheckAtOpeningAsync();
        Assert.That((updater.State, updater.IsOffered), Is.EqualTo((AppUpdateState.Available, true)));
        Assert.That(Files(), Is.Empty);

        var restarted = Updater();
        await restarted.CheckAtOpeningAsync();
        Assert.That((restarted.State, restarted.IsOffered), Is.EqualTo((AppUpdateState.Available, true)), "offered again after a restart");

        await Updater(installed: "0.9.0").CheckAtOpeningAsync();
        var asked = _gitHub.Requests.Count;
        restarted = Updater();
        await restarted.CheckAtOpeningAsync();
        Assert.That(_gitHub.Requests, Has.Count.EqualTo(asked), "nothing newer was there a moment ago");
        _library.Time.Advance(AppUpdater.OpeningInterval);
        restarted.Automatic = false;
        await restarted.CheckAtOpeningAsync();
        Assert.That(_gitHub.Requests, Has.Count.EqualTo(asked), "the switch is off");
        restarted.Automatic = true;
        await restarted.CheckAtOpeningAsync();
        Assert.That(restarted.State, Is.EqualTo(AppUpdateState.Available));
    }

    [AvaloniaTest]
    public async Task HomeOffersTheNewVersionUntilItIsPutOff()
    {
        using var messages = new SnackbarQueue(_library.Time, new DesignBehaviorTests.Timeout());
        var updater = Updater();
        var installer = new FakeInstaller();
        using var home = new HomeViewModel(new FakeHomeSource(), new ShellNavigator(new PageRegistry()), updates: new AppUpdateViewModel(updater, installer, messages));
        var window = DesignTestApp.Show(new HomeView(home));
        try
        {
            var card = ShellHarness.Find<Border>(window, "UpdateCard")!;
            Assert.That(card.IsVisible, Is.False, "nothing is offered before a version is found");
            await updater.CheckAsync();
            ShellHarness.PumpUntil(() => card.IsVisible);
            Assert.That(Texts(), Does.Contain("Доступна версия 0.9.0").And.Contain("Скачать").And.Contain("Позже"));

            Press("UpdateAction");
            ShellHarness.PumpUntil(() => Texts().Contains("Установить"));
            Press("UpdateAction");
            Assert.That(installer.Package, Does.EndWith("PocketMusic-0.9.0.apk"));

            Press("UpdateLater");
            ShellHarness.PumpUntil(() => !card.IsVisible);
            Assert.That(Updater().IsOffered, Is.False, "the answer outlives a restart");
            _gitHub.Version = "0.10.0";
            await updater.CheckAsync();
            ShellHarness.PumpUntil(() => card.IsVisible);

            string[] Texts() => [.. card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "")];
            void Press(string name) => ShellHarness.Find<Button>(card, name)!.RaiseEvent(new(Button.ClickEvent));
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class FakeInstaller : IAppInstaller
    {
        public string? Package { get; private set; }

        public bool Install(string package)
        {
            Package = package;
            return true;
        }
    }

    [Test]
    public async Task AComputer_TakesTheNewestPackageOfItsOwn_FromAReleaseWithThePhoneAndFromOneWithout()
    {
        // The phone alone, the computer alone, both together; the last one holds the newest package of the computer under the version of the phone.
        string Alone(string version) => Release("desktop-v" + version, version);
        string Release(string tag, string? version, string more = "") => $$"""
            {"tag_name":"{{tag}}"{{more}},"assets":[{{string.Join(",", (version is null ? [tag[1..] + ".apk"] : new[] { "9.9.9.apk", version + "-x86_64.AppImage", version + "-x64-Setup.exe" })
                .Select(name => $$"""
                {"name":"PocketMusic-{{name}}","size":{{Package.Length}},"digest":"sha256:{{_gitHub.Digest}}",
                 "browser_download_url":"https://github.com/tsarev-is/PocketMusic/releases/download/{{tag}}/PocketMusic-{{name}}"}
                """))}}]}
            """;
        var latest = """{"tag_name":"desktop-latest","assets":[{"name":"PocketMusic-x86_64.AppImage"},{"name":"PocketMusic-Setup-x64.exe"}]}""";
        _gitHub.List = $"[{latest},{Release("v9.9.10", null)},{Release("desktop-v0.40.0", "0.40.0", ",\"prerelease\":true")},{Release("v9.9.9", "0.10.0")},{Alone("0.9.0")},{Alone("0.3.0")}]";
        foreach (var source in new[] { AppUpdateSource.Linux, AppUpdateSource.Windows })
        {
            _gitHub.Requests.Clear();
            var updater = Updater("0.2.0", source);

            await updater.CheckAsync();
            await updater.DownloadAsync();

            Assert.That((updater.State, updater.Version, Path.GetFileName(updater.Package)),
                Is.EqualTo((AppUpdateState.Ready, "0.10.0", "PocketMusic-0.10.0" + source.Extension)));
            Assert.That(_gitHub.Requests, Does.Contain("https://github.com/tsarev-is/PocketMusic/releases/download/v9.9.9/PocketMusic-0.10.0" + source.Ending));
            updater = Updater("0.10.0", source);
            await updater.CheckAsync();
            Assert.That(updater.State, Is.EqualTo(AppUpdateState.Current));
        }

        _gitHub.List = $"[{Alone("0.11.0")},{Release("v9.9.9", "0.10.0")}]";
        var alone = Updater("0.10.0", AppUpdateSource.Linux);
        await alone.CheckAsync();
        await alone.DownloadAsync();
        Assert.That((alone.State, alone.Version), Is.EqualTo((AppUpdateState.Ready, "0.11.0")));

        // The phone has so many releases that the one of the computer stands in the next part of the list.
        _gitHub.List = $"[{string.Join(",", Enumerable.Repeat(Release("v9.9.9", null), 100))}]";
        _gitHub.NextList = $"[{Alone("0.12.0")}]";
        var far = Updater("0.11.0", AppUpdateSource.Linux);
        await far.CheckAsync();
        Assert.That(far.Version, Is.EqualTo("0.12.0"));

        _gitHub.List = $"[{latest},{Release("v9.9.9", null)}]";
        var none = Updater("0.12.0", AppUpdateSource.Linux);
        await none.CheckAsync();
        Assert.That(none.State, Is.EqualTo(AppUpdateState.NotFound));
    }

    [Test]
    public async Task ThePhone_TakesItsPackageFromAReleaseWithTheComputer()
    {
        _gitHub.More = """{"name":"PocketMusic-0.10.0-x86_64.AppImage"},{"name":"PocketMusic-0.10.0-x64-Setup.exe"},""";
        var updater = Updater();
        await updater.CheckAsync();
        await updater.DownloadAsync();
        Assert.That((updater.State, updater.Version), Is.EqualTo((AppUpdateState.Ready, "0.9.0")));
    }

    [Test]
    public async Task OnAComputer_APackageDamagedAfterTheDownload_IsNotInstalled()
    {
        _gitHub.List = $$"""
            [{"tag_name":"desktop-v0.3.0","assets":[{"name":"PocketMusic-0.3.0-x86_64.AppImage","size":{{Package.Length}},"digest":"sha256:{{_gitHub.Digest}}",
              "browser_download_url":"https://github.com/tsarev-is/PocketMusic/releases/download/desktop-v0.3.0/PocketMusic-0.3.0-x86_64.AppImage"}]}]
            """;
        var updater = Updater("0.2.0", AppUpdateSource.Linux);
        await updater.CheckAsync();
        await updater.DownloadAsync();
        var package = updater.Package!;
        Assert.That(await updater.TakePackageAsync(), Is.EqualTo(package));

        await File.WriteAllTextAsync(package, "half of it");

        // Also after a restart, when only the name of the file is known.
        var later = Updater("0.2.0", AppUpdateSource.Linux);
        Assert.That(later.State, Is.EqualTo(AppUpdateState.Ready));
        Assert.That(await later.TakePackageAsync(), Is.Null);
        Assert.That((File.Exists(package), later.State), Is.EqualTo((false, AppUpdateState.Unknown)));
    }

    private sealed class GitHub : HttpMessageHandler
    {
        public string NextList { get; set; } = "[]";
        public string More { get; set; } = "";
        public List<string> Requests { get; } = [];
        public string Version { get; set; } = "0.9.0";
        public string Digest { get; set; } = Convert.ToHexStringLower(SHA256.HashData(Package));
        public string? Change { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string List { get; set; } = "[]";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!;
            Requests.Add(address.AbsoluteUri);
            if (address.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://release-assets.githubusercontent.com/file");
                return Task.FromResult(redirect);
            }
            if (address.Host == "release-assets.githubusercontent.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) });

            if (address.Query.Length > 0)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(address.Query.Contains("&page=") ? NextList : List) });

            var owner = Change == "wrong address" ? "other" : "tsarev-is";
            var name = Change == "no package" ? "notes.txt" : $"PocketMusic-{Version}.apk";
            var digest = Change == "no digest" ? "null" : $"\"sha256:{Digest}\"";
            var tag = Change == "no version" ? "nightly" : "v" + Version;
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent($$"""
                    {"tag_name":"{{tag}}","assets":[{{More}}{"name":"{{name}}","size":{{Package.Length}},"digest":{{digest}},
                     "browser_download_url":"https://github.com/{{owner}}/PocketMusic/releases/download/{{tag}}/{{name}}"}]}
                    """),
            });
        }
    }
}
