using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Worker;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Worker;

/// <summary>
/// The calculations of the worker process: it reads what the app has written and leaves its library alone, and nothing is lost with it. That
/// its answers are those of the app is checked by the tests of the editions and of the duplicates, which run with it too.
/// </summary>
public sealed class RemoteHeavyQueriesTests
{
    private TempLibrary _library = null!;

    [SetUp]
    public async Task SetUp() => _library = await TempLibrary.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _library.DisposeAsync();

    [TestCase(new int[0], 1, 0)]
    [TestCase(new[] { 1 }, 2, 0)]
    [TestCase(new[] { 1, 1 }, 2, 1)]
    public async Task ADeadWorkerCostsNothingButTime(int[] deaths, int starts, int here)
    {
        await CopiesAsync("Song");
        var worker = new WorkerProcess(deaths);
        using var client = Client(worker);

        var report = Queries(client).FindDuplicates(default);

        Assert.Multiple(() =>
        {
            Assert.That(Titles(report), Is.EqualTo(new[] { "Song" }));
            Assert.That(worker.Starts, Is.EqualTo(starts));
            Assert.That(CalculatedHere, Is.EqualTo(here));
        });
    }

    [Test]
    public async Task ItSeesWhatWasJustWritten_AndIsNotInTheWayOfTheLibrary()
    {
        var worker = new WorkerProcess();
        using var client = Client(worker);
        var queries = Queries(client);
        for (var i = 1; i <= 3; i++)
        {
            await CopiesAsync("Song " + i);
            Assert.That(new FileInfo(_library.Database.Path + "-wal").Length, Is.Positive, "the rows are in the log only");
            Assert.That(queries.FindDuplicates(default).Groups, Has.Count.EqualTo(i));

            // The idle worker is still there.
            Assert.That(client.IsRunning, Is.True);
            Assert.That(OpenFiles(worker.Ids[^1]).Where(file => file.StartsWith(_library.Database.Path, StringComparison.Ordinal)), Is.Empty);
            using (var connection = new SqliteConnection("Data Source=" + _library.Database.Path))
            {
                connection.Open();
                Assert.That(connection.Scalar<long>("PRAGMA wal_checkpoint(TRUNCATE)"), Is.Zero, "nobody holds the log");
            }

            Assert.That(new FileInfo(_library.Database.Path + "-wal").Length, Is.Zero);
        }

        Assert.That((worker.Starts, CalculatedHere), Is.EqualTo((1, 0)));
    }

    [Test]
    public async Task ItsConnectionReadsOnly_WithTheFunctionsOfTheApp()
    {
        await CopiesAsync("Song");
        var reading = LibraryDatabase.ForReading(_library.Database.Path);

        Assert.That(reading.Read(c => c.Scalar<string>("SELECT pm_norm('ЁЛКА')")), Is.EqualTo(_library.Read(c => c.Scalar<string>("SELECT pm_norm('ЁЛКА')"))));
        Assert.That(() => reading.Read(c => c.Execute("UPDATE track SET title = 'x'")), Throws.InstanceOf<SqliteException>());
        Assert.That(() => LibraryDatabase.ForReading(_library.Database.Path + "-none").Read(c => c.Scalar<long>("SELECT 1")),
            Throws.InstanceOf<SqliteException>(), "it makes no library");
        Assert.That(File.Exists(_library.Database.Path + "-none"), Is.False);
    }

    [Test]
    public async Task BeforeTheMigrationsItIsNotAsked()
    {
        await using var fresh = TempLibrary.CreateUnmigrated();
        var worker = new WorkerProcess();
        using var client = Client(worker);

        Assert.That(() => new RemoteHeavyQueries(client, fresh.Writer, _library.Log.For<RemoteHeavyQueries>()).FindDuplicates(default), Throws.Exception);
        Assert.That((worker.Starts, CalculatedHere), Is.EqualTo((0, 1)));
    }

    [Test]
    public void ACancelledCalculationIsNotDoneHere()
    {
        var worker = new WorkerProcess();
        using var client = Client(worker);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        Assert.That(() => Queries(client).FindDuplicates(stop.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(() => Queries(client).MakeEditions(Request(EditionCatalog.Mix), stop.Token).ToList(), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(CalculatedHere, Is.Zero);
    }

    [Test]
    public void AnEditionAfterAnotherOfItsListIsAskedForWhenThatOneIsWritten()
    {
        // The second request is the one the worker dies of: by then the first two answers are here.
        var worker = new WorkerProcess(2);
        using var client = Client(worker);
        using var made = Queries(client).MakeEditions(Request(EditionCatalog.RightNow, EditionCatalog.Mix, EditionCatalog.RightNow), default).GetEnumerator();

        Assert.That((made.MoveNext(), made.MoveNext(), worker.Starts), Is.EqualTo((true, true, 1)));
        Assert.That((made.MoveNext(), worker.Starts, CalculatedHere), Is.EqualTo((true, 2, 0)));
        Assert.That(made.MoveNext(), Is.False);
    }

    [TestCase("sv-SE", "Zebra", "\u00C4ngel")]
    [TestCase("de-DE", "\u00C4ngel", "Zebra")]
    public async Task TheCopiesComeInTheOrderOfTheInterfaceLanguage(string culture, string first, string second)
    {
        await CopiesAsync("Zebra");
        await CopiesAsync("\u00C4ngel");
        var (before, beforeUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        using var client = Client(new WorkerProcess());
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.That(Titles(Queries(client).FindDuplicates(default)), Is.EqualTo(new[] { first, second }));
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (before, beforeUi);
        }

        Assert.That(CalculatedHere, Is.Zero);
    }

    // A property the serializer leaves out would be missing without a word.
    [Test]
    public void NothingIsLeftOutOnTheWay()
    {
        var seen = new HashSet<Type>();
        Check(HeavyJson.Default, typeof(IReadOnlyList<EditionDraft>[]));
        Check(HeavyJson.Default, typeof(DuplicateReport));
        Check(WorkerJson.Default, typeof(EditionRequest));
        Assert.That(seen, Does.Contain(typeof(DraftRow)).And.Contain(typeof(DuplicateCopy)).And.Contain(typeof(RecommendationPreferences)));

        void Check(JsonSerializerContext json, Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            var info = seen.Add(type) ? json.GetTypeInfo(type) : null;
            if (info?.ElementType is { } element)
            {
                Check(json, element);
            }

            if (info?.Kind != JsonTypeInfoKind.Object)
            {
                return;
            }

            var sent = info.Properties.Where(property => property.Get is not null).Select(property => property.Name).ToArray();
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                Assert.That(sent, Does.Contain(field.Name.Split('<', '>') is [_, var property, _] ? property : field.Name), type.Name);
                Check(json, field.FieldType);
            }
        }
    }

    [Test]
    public async Task ARestoreWaitsForTheWorkerToEnd_AndNoneStartsUntilItIsOver()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        await fixture.Service.RunNowAsync();
        var library = fixture.Data.Library;
        var worker = new WorkerProcess();
        using var client = Client(worker);
        var queries = new RemoteHeavyQueries(client, library.Writer, _library.Log.For<RemoteHeavyQueries>());
        queries.FindDuplicates(default);
        var steps = 0;
        var rig = RestoreRig.For(fixture, new ActingCrashPoint(CrashSteps.RestoreStateWritten, () =>
        {
            steps++;
            Assert.That(Directory.Exists("/proc/" + worker.Ids[0]), Is.False);
            Assert.That(client.Ask(WorkerMessage.Duplicates, new WorkerRequest(library.Database.Path, Culture: "en"), _ => "an answer"), Is.Null);
            Assert.That((client.IsRunning, worker.Starts), Is.EqualTo((false, 1)));
        }), last: client);

        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));

        Assert.That(queries.FindDuplicates(default).Groups, Is.Empty);
        Assert.That((steps, worker.Starts, CalculatedHere), Is.EqualTo((1, 2, 0)));
    }

    [Test]
    public async Task AWorkerThatDoesNotEndStopsTheRestore()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        await fixture.Service.RunNowAsync();
        using var client = Client(new Immortal());
        var rig = RestoreRig.For(fixture, last: client);
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE release SET title = 'After the backup'"));

        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false), Is.EqualTo(RestoreStatus.Failed));

        Assert.That(fixture.Data.Library.Count("SELECT count(*) FROM release WHERE title = 'After the backup'"), Is.Positive);
    }

    private int CalculatedHere => _library.Log.Entries.Count(entry => entry.Message.EndsWith("calculated without the worker.", StringComparison.Ordinal));

    private WorkerClient Client(IWorkerLauncher launcher) => new(launcher, _library.Log, TimeProvider.System);

    private RemoteHeavyQueries Queries(WorkerClient client) => new(client, _library.Writer, _library.Log.For<RemoteHeavyQueries>());

    private async Task CopiesAsync(string title)
    {
        for (var i = 1; i <= 2; i++)
        {
            var (_, file) = await _library.TrackAsync(title, album: "Album " + i);
            await _library.AnalysedAsync(file, fingerprint: HealthSupport.Fingerprint(title.GetHashCode(StringComparison.Ordinal)));
        }
    }

    private static string[] Titles(DuplicateReport report) => [.. report.Groups.Select(group => group.Copies[0].Title)];

    private static EditionRequest Request(params EditionList[] lists)
    {
        var now = TempLibrary.Start;
        return new EditionRequest(now.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds(), TimeSpan.Zero, RecommendationPreferences.Default, false, false, false, false,
            [.. lists.Select(list => new AskedEdition(list.Generator, now.DateTime))]);
    }

    private static IEnumerable<string> OpenFiles(int process) =>
        Directory.EnumerateFileSystemEntries($"/proc/{process}/fd").Select(entry => new FileInfo(entry).LinkTarget ?? string.Empty);

    private sealed class Immortal : IWorkerLauncher
    {
        public Stream? Start() => null;

        public void Stop()
        {
        }

        public bool WaitForEnd(TimeSpan limit) => false;
    }
}
