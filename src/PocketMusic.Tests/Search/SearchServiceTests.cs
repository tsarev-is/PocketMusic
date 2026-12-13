using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Search;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.LibraryUi;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The search service: numbered requests, the state of an empty collection, the performance log and the parity with list filters.
/// </summary>
[Category("Smoke")]
public sealed class SearchServiceTests
{
    private TempLibrary _lib = null!;

    [SetUp]
    public async Task Create() => _lib = await TempLibrary.CreateAsync();

    [TearDown]
    public async Task Dispose() => await _lib.DisposeAsync();

    [Test]
    public async Task TwentyQuickQueries_OnlyTheLastIsTheLatest()
    {
        await GoldenCollection.LoadAsync(_lib);
        var text = "radiohead";
        var tasks = Enumerable.Range(1, 20).Select(i => _lib.Search.QueryAsync(text[..Math.Min(i, text.Length)], SearchChip.All)).ToList();
        var results = await Task.WhenAll(tasks);

        var latest = results.Where(r => _lib.Search.IsLatest(r.Sequence)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(results.Select(r => r.Sequence), Is.Unique);
            Assert.That(latest, Has.Count.EqualTo(1));
            Assert.That(latest[0].Query, Is.EqualTo(text));
            Assert.That(latest[0].Artists.Select(a => a.Name), Does.Contain("Radiohead"));
        });
    }

    [Test]
    public async Task EmptyCollection_IsReportedAsEmptyAndNotAsFoundNothing()
    {
        var r = await _lib.Search.QueryAsync("anything", SearchChip.All);
        Assert.Multiple(() =>
        {
            Assert.That(r.IsEmpty, Is.True);
            Assert.That(r.CollectionEmpty, Is.True);
        });
    }

    [Test]
    public async Task NonEmptyCollection_IsNotReportedAsEmpty()
    {
        await GoldenCollection.LoadAsync(_lib);
        Assert.That((await _lib.Search.QueryAsync("qwzx", SearchChip.All)).CollectionEmpty, Is.False);
    }

    [Test]
    public async Task EveryQuery_WritesItsTimeToThePerformanceLog()
    {
        await GoldenCollection.LoadAsync(_lib);
        await _lib.Search.QueryAsync("земфира", SearchChip.All);

        Assert.That(_lib.Log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message),
            Has.Some.Matches<string>(m => m.StartsWith("PM_PERF search ", StringComparison.Ordinal) && m.Contains("chars=7", StringComparison.Ordinal)));
    }

    [Test]
    public async Task ListFilterAndSearchTab_FindTheSame()
    {
        await GoldenCollection.LoadAsync(_lib);
        var catalogue = new LibraryCatalogue(_lib.Database);
        foreach (var query in new[] { "земфира", "zemfira", "rbyj", "ьгыу", "radiohed", "head", "звёзды", "dreaming", "help", "muse", "ra", "к", "город - сад", "ok computer", "qwzx", "ляпис трубецкой", "метал" })
        {
            var tracks = (await catalogue.List(new(Section.Tracks, new(ListSort.Name), query)).IdsAsync()).OrderBy(x => x).ToList();
            var albums = (await catalogue.List(new(Section.Albums, new(ListSort.Name), query)).IdsAsync()).OrderBy(x => x).ToList();
            var artists = (await catalogue.List(new(Section.Artists, new(ListSort.Name), query)).IdsAsync()).OrderBy(x => x).ToList();
            var playlists = (await catalogue.List(new(Section.Playlists, new(ListSort.Name), query)).IdsAsync()).OrderBy(x => x).ToList();

            Assert.Multiple(async () =>
            {
                Assert.That((await _lib.Search.QueryAsync(query, SearchChip.Tracks)).Tracks.Select(t => t.Id).OrderBy(x => x), Is.EqualTo(tracks), "tracks: " + query);
                Assert.That((await _lib.Search.QueryAsync(query, SearchChip.Albums)).Albums.Select(t => t.Id).OrderBy(x => x), Is.EqualTo(albums), "albums: " + query);
                Assert.That((await _lib.Search.QueryAsync(query, SearchChip.Artists)).Artists.Select(t => t.Id).OrderBy(x => x), Is.EqualTo(artists), "artists: " + query);
                Assert.That((await _lib.Search.QueryAsync(query, SearchChip.Playlists)).Playlists.Select(t => t.Id).OrderBy(x => x), Is.EqualTo(playlists), "playlists: " + query);
            });
        }
    }

    [Test]
    public async Task ListFilter_FindsFoldersByTheSameIndex()
    {
        await GoldenCollection.LoadAsync(_lib);
        var catalogue = new LibraryCatalogue(_lib.Database);
        var folders = await catalogue.List(new(Section.Folders, new(ListSort.Name), "radiohed", Folder: _lib.LibraryRoot)).GetPageAsync(0);
        Assert.That(folders.Select(f => f.Title), Is.EqualTo(new[] { "Radiohead" }));
    }

    [Test, Category("Perf"), Explicit("Measure the search budget on an idle host.")]
    public Task TwentyThousandTracks_P95IsWithinTheBudget() => MeasureAsync(lyrics: false);

    [Test, Category("Perf"), Explicit("Measure the search budget with lyrics on an idle host.")]
    public Task TwentyThousandTracksWithLyrics_P95IsWithinTheBudget() => MeasureAsync(lyrics: true);

    private async Task MeasureAsync(bool lyrics)
    {
        await _lib.Writer.ExecuteAsync(c => SearchBenchmark.Seed(c, 20000));
        var queries = SearchBenchmark.Queries(20000).ToList();
        Assert.That(queries, Has.Count.EqualTo(200));
        double? namesOnly = null;
        if (lyrics)
        {
            // The same requests for a line before the library has any lyrics: what the sections of names cost them on their own.
            var before = new List<double>();
            foreach (var query in SearchBenchmark.LyricsQueries())
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await _lib.Search.QueryAsync(query, SearchChip.All);
                before.Add(watch.Elapsed.TotalMilliseconds);
            }

            before.Sort();
            namesOnly = before[(int)(before.Count * 0.95)];

            // Half of the tracks get thirty lines of lyrics; the measured set gains the queries that look for a line.
            await _lib.Writer.ExecuteAsync(c => SearchBenchmark.SeedLyrics(c, 20000));
            queries.AddRange(SearchBenchmark.LyricsQueries());
        }

        // Warm-up on queries that are not part of the measured set (SQLite caches, JIT); the 200 measured requests then run once each,
        // in order, with nothing taken out: slow first executions and the first typo lookup count.
        foreach (var warm in new[] { "warm", "up", "q", "ночь тест", "rbyj" })
        {
            await _lib.Search.QueryAsync(warm, SearchChip.All);
        }

        var times = new List<double>();
        var slow = new List<(string, double)>();
        foreach (var query in queries)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await _lib.Search.QueryAsync(query, SearchChip.All);
            var elapsed = watch.Elapsed.TotalMilliseconds;
            times.Add(elapsed);
            if (elapsed > 20)
            {
                slow.Add((query, elapsed));
            }
        }

        var unsorted = times.ToList();
        times.Sort();
        TestContext.Out.WriteLine($"p50 = {times[times.Count / 2]:F1} ms, p95 = {times[(int)(times.Count * 0.95)]:F1} ms, max = {times[^1]:F1} ms");
        foreach (var (query, ms) in slow)
        {
            TestContext.Out.WriteLine($"slow: «{query}» {ms:F1} ms");
        }

        Assert.That(times, Has.Count.EqualTo(queries.Count), "every request is kept");
        if (lyrics)
        {
            // The 200 ordinary requests must cost what they cost without lyrics. The forty requests for a line are the heaviest the
            // generator can make: two or three words that thousands of names and tens of thousands of lines hold.
            var ordinary = unsorted.Take(200).Order().ToList();
            var lines = unsorted.Skip(200).Order().ToList();
            TestContext.Out.WriteLine($"ordinary p95 = {ordinary[190]:F1} ms; lines of lyrics p50 = {lines[lines.Count / 2]:F1} ms, p95 = {lines[(int)(lines.Count * 0.95)]:F1} ms; " +
                $"the same requests without lyrics in the library p95 = {namesOnly:F1} ms");
            Assert.That(ordinary[190], Is.LessThanOrEqualTo(20), "the lyrics do not slow the ordinary requests down (p95 on a PC)");
            Assert.That(lines[(int)(lines.Count * 0.95)], Is.LessThanOrEqualTo(50), "a request for a line of a song (p95 on a PC)");
            return;
        }

        Assert.That(times[(int)(times.Count * 0.95)], Is.LessThanOrEqualTo(20), "p95 on a PC; the limit on a phone is 50 ms");
    }
}
