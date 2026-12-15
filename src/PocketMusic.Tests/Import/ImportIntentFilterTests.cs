using System.Text.RegularExpressions;

namespace PocketMusic.Tests.Import;

/// <summary>
/// The intent filters of the activity (declared by attributes in <c>MainActivity.cs</c>, which the desktop tests cannot load).
/// </summary>
public sealed partial class ImportIntentFilterTests
{
    private string _source = null!;

    [SetUp]
    public void Read()
    {
        _source = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "MainActivity.cs"));
    }

    [Test]
    public void Activity_IsExportedAndSingleTask()
    {
        var activity = ActivityAttribute().Match(_source).Value;

        Assert.Multiple(() =>
        {
            Assert.That(activity, Does.Contain("Exported = true"));
            Assert.That(activity, Does.Contain("LaunchMode = LaunchMode.SingleTask"));
        });
    }

    [Test]
    public void Share_TakesAudioArchivesAndBinaryDocuments_ForOneFileAndForSeveral()
    {
        var filter = Filters().First(f => f.Contains("ActionSend,", StringComparison.Ordinal));

        Assert.Multiple(() =>
        {
            Assert.That(filter, Does.Contain("Intent.ActionSendMultiple"));
            foreach (var type in new[] { "audio/*", "application/ogg", "video/webm", "application/zip", "application/x-zip-compressed", "application/octet-stream" })
            {
                Assert.That(filter, Does.Contain($"\"{type}\""), type);
            }
        });
    }

    [Test]
    public void Open_TakesAudioAndArchives()
    {
        var filter = Filters().Single(f => f.Contains("ActionView", StringComparison.Ordinal) && f.Contains("DataMimeTypes", StringComparison.Ordinal));

        Assert.Multiple(() =>
        {
            Assert.That(filter, Does.Contain("\"audio/*\""));
            Assert.That(filter, Does.Contain("\"application/zip\""));
            Assert.That(filter, Does.Not.Contain("octet-stream"));
        });
    }

    [Test]
    public void WebLinksAreOfferedOnlyByExplicitOpenOrShare()
    {
        var launcher = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Shell", "AndroidSourceLinkLauncher.cs"));
        Assert.That(launcher, Does.Contain("intent.AddCategory(Intent.CategoryBrowsable)"));
        var web = Filters().Single(f => f.Contains("DataSchemes", StringComparison.Ordinal));
        Assert.That(web, Does.Contain("ActionView").And.Contain("\"http\"").And.Contain("\"https\"").And.Not.Contain("Browsable"));
        Assert.That(Filters().Single(f => f.Contains("\"text/plain\"", StringComparison.Ordinal)), Does.Contain("ActionSend"));
    }

    [Test]
    public void LinksOfTheAppAreTakenByTheirOwnSchemeOnly()
    {
        var own = Filters().Single(f => f.Contains("DataScheme = PocketMusic.Core.Sources.Soulseek.SoulseekLink.Scheme", StringComparison.Ordinal));
        Assert.That(own, Does.Contain("ActionView").And.Contain("CategoryBrowsable").And.Contain("DataHost = \"soulseek\""));
        // The page of a shared track on the site hands its link over; the app does not claim the links of the site without the owner.
        var site = Filters().Single(f => f.Contains("ShareLinks.Host", StringComparison.Ordinal));
        Assert.That(site, Does.Contain("ActionView").And.Contain("CategoryBrowsable").And.Contain("DataScheme = \"https\"")
            .And.Contain("DataPathPrefix = PocketMusic.Core.Sharing.ShareLinks.PathPrefix").And.Not.Contain("AutoVerify"));
        Assert.That((PocketMusic.Core.Sharing.ShareLinks.Host, PocketMusic.Core.Sharing.ShareLinks.PathPrefix), Is.EqualTo(("tsarev-is.github.io", "/PocketMusic/t")));
        Assert.That(_source, Does.Contain("offer: true"), "an opened link shows its card and downloads nothing by itself");
        Assert.That(_source, Does.Contain("ShareLinks.IsSiteLink(intent.DataString)"), "no address of the site goes to the downloads, even a damaged one");
    }

    [Test]
    public void NewIntents_AreHandledInReleaseBuildsToo()
    {
        var onNewIntent = _source[_source.IndexOf("protected override void OnNewIntent", StringComparison.Ordinal)..];
        var beforeDebug = onNewIntent[..onNewIntent.IndexOf("#if DEBUG", StringComparison.Ordinal)];

        Assert.Multiple(() =>
        {
            Assert.That(beforeDebug, Does.Contain("ReceiveFiles(intent)"));
            Assert.That(_source, Does.Contain("ReceiveFiles(Intent)"), "the intent that started the activity");
        });
    }

    private IEnumerable<string> Filters()
    {
        return IntentFilterAttribute().Matches(_source).Select(m => m.Value);
    }

    [GeneratedRegex(@"\[IntentFilter\(.*?\)\]", RegexOptions.Singleline)]
    private static partial Regex IntentFilterAttribute();

    [GeneratedRegex(@"\[Activity\(.*?\)\]", RegexOptions.Singleline)]
    private static partial Regex ActivityAttribute();
}
