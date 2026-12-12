using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Core.Upgrades;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Upgrades;

/// <summary>
/// The tables of the upgrades over a database of the version before, their place in the backup, and the two operations in the registry and the journal.
/// </summary>
public sealed class UpgradeDataTests
{
    private static readonly string[] Tables =
    [
        "upgrade_state", "upgrade_budget", "upgrade_mark", "upgrade_mark_search", "upgrade_mark_find", "upgrade_pilot", "upgrade_pilot_track",
        "upgrade_pilot_candidate", "upgrade_pilot_route", "download_latency",
    ];

    [Test]
    public async Task ADatabaseBeforeThemGetsTheTables_WithEveryConsentOff()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 38)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("""
            UPDATE operation_grant SET enabled = 0, grant_epoch = 4 WHERE operation = 'CoverFromSources';
            INSERT INTO download_job (id, kind, target_ref, source, title, state, created_at, updated_at) VALUES (1, 'track', 'a', 'YouTubeMusic', 'A', 'queued', 1, 1);
            """);

        await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(connection.Query("SELECT operation, grant_epoch, enabled FROM operation_grant ORDER BY operation", r => (r.GetString(0), r.GetInt64(1), r.GetInt64(2))),
                Is.EqualTo(new[] { ("CoverFromSources", 4L, 0L), ("QualityUpgrade", 0L, 0L), ("SoulseekWishlist", 0L, 0L), ("WishlistRecheck", 0L, 0L) }));
            Assert.That(TableClasses.ListTables(connection), Is.SupersetOf(Tables));
            Assert.That(Tables.Sum(table => connection.Scalar<long>("SELECT count(*) FROM " + table)), Is.Zero, "no mark, no list and no budget of its own");
            Assert.That(connection.Query("SELECT state, grant_epoch IS NULL FROM download_job", r => (r.GetString(0), r.GetBoolean(1))),
                Is.EqualTo(new[] { ("queued", true) }), "the queue stays");
        });
    }

    [Test]
    public async Task TheMarksAndTheStatesGoToTheBackup_TheMeasurementsOfThePhoneDoNot()
    {
        await using var library = await TempLibrary.CreateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(library.Read(TableClasses.FindUnclassified), Is.Empty);
            foreach (var table in Tables)
                Assert.That(TableClasses.Classify(table), Is.EqualTo(table is "upgrade_state" or "upgrade_mark" ? TableClass.Open : TableClass.Excluded), table);
        });
    }

    [Test]
    public void AnUpgradeReachesOnlyTheSearchAndTheExtractorOfYouTubeMusic()
    {
        const OutboundOperation op = OutboundOperation.QualityUpgrade;
        Assert.Multiple(() =>
        {
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://music.youtube.com/youtubei/v1/search"), HttpMethod.Post, false),
                Is.EqualTo(OutboundProvider.YouTubeMusic));
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://music.youtube.com/youtubei/v1/browse"), HttpMethod.Post, false), Is.Null);
            Assert.That(OutboundRegistry.HttpProvider(op, new("https://musicbrainz.org/ws/2/recording"), HttpMethod.Get, false), Is.Null);
            foreach (var provider in Enum.GetValues<OutboundProvider>())
            {
                Assert.That(OutboundRegistry.AllowsProcess(op, provider), Is.EqualTo(provider == OutboundProvider.YouTubeMusic), provider.ToString());
                Assert.That(OutboundRegistry.AllowsProcess(OutboundOperation.SoulseekWishlist, provider), Is.False, provider.ToString());
            }
        });
    }

    // «Улучшение копий» and «Список желаний Soulseek» as the owner reads them. The scenario of the change asks for the search phrase; the rule of
    // the journal forbids to store what was asked, and the rule wins: the entry tells the operation, the service, the time and the outcome.
    [Test]
    public async Task TheRealSearchOfAnUpgradeIsInTheJournal_WithoutItsText()
    {
        await using var rig = await MetadataRig.CreateAsync();
        rig.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("{}") });
        var search = Search(rig);
        await rig.Services.QualityUpgrades.SetAsync(true);
        var intent = (await rig.Services.QualityUpgrades.StartAsync(false, default, tariffFree: true))!;

        try
        {
            await new YouTubeUpgradeSearch(search).FindAsync("Кино Кукушка", intent, CancellationToken.None);
        }
        catch (SourceSearchException)
        {
            // The answer of the test has no rows; the requests went out.
        }

        Assert.That(rig.Network.Requests, Is.Not.Empty);
        var entries = await rig.Journal.ReadAsync();
        Assert.That(entries.Select(e => (e.Operation, e.Provider)).Distinct(),
            Is.EqualTo(new (OutboundOperation?, OutboundProvider?)[] { (OutboundOperation.QualityUpgrade, OutboundProvider.YouTubeMusic) }));
        var stored = rig.Library.Read(c => c.Query("SELECT * FROM outbound_log", r => string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i)))));
        Assert.That(stored, Has.None.Contains("Кукушка").And.None.Contains("Кино"));
        var model = new OutboundLogViewModel(rig.Journal, rig.Library.Time, rig.Library.Log.For<OutboundLogViewModel>());
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.That(model.Rows.Skip(1).Select(row => row.Text), Has.All.Contains("Улучшение копий"));

        await rig.Services.QualityUpgrades.SetAsync(false);
        var sent = rig.Network.Requests.Count;
        Assert.CatchAsync(() => new YouTubeUpgradeSearch(search).FindAsync("Кино Кукушка", intent, CancellationToken.None));
        Assert.That(rig.Network.Requests, Has.Count.EqualTo(sent), "nothing goes out under a withdrawn number");
    }

    [Test]
    public async Task A429OfTheSearchKeepsTheWaitOfTheSource()
    {
        await using var rig = await MetadataRig.CreateAsync();
        rig.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search", _ =>
        {
            var answer = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            answer.Headers.RetryAfter = new(TimeSpan.FromHours(48));
            return answer;
        });
        await rig.Services.QualityUpgrades.SetAsync(true);
        var intent = (await rig.Services.QualityUpgrades.StartAsync(false, default, tariffFree: true))!;

        var error = Assert.ThrowsAsync<SourceSearchException>(() => new YouTubeUpgradeSearch(Search(rig)).FindAsync("Кино Кукушка", intent, CancellationToken.None));

        Assert.That(SourceRateLimitException.Find(error)?.RetryAfter, Is.EqualTo(TimeSpan.FromHours(48)));
    }

    [Test]
    public async Task TheWishlistOfSoulseekHasItsNameInTheJournal()
    {
        await using var library = await TempLibrary.CreateAsync();
        var journal = new OutboundJournal(library.Writer, library.Time);
        await journal.SucceedAsync(await journal.BeginAsync(new OutboundIntent(OutboundOperation.SoulseekWishlist), OutboundProvider.Soulseek, false, default));
        var model = new OutboundLogViewModel(journal, library.Time, library.Log.For<OutboundLogViewModel>());

        await model.RefreshCommand.ExecuteAsync(null);

        Assert.That(model.Rows.Skip(1).Single().Text, Does.Contain("Список желаний Soulseek"));
    }

    private static YouTubeMusicSearch Search(MetadataRig rig)
    {
        var boundary = new OutboundBoundary(rig.Journal, rig.Services, () => false, rig.Library.Log.For<OutboundBoundary>(), () => true);
        var client = new YouTubeMusicClient(new OutboundHttpClientFactory(boundary), new YouTubeHealth(rig.Library.Writer, rig.Library.Time), _ => rig.Network);
        return new YouTubeMusicSearch(client, null!, rig.Services, rig.Library.Log.For<YouTubeMusicSearch>());
    }
}
