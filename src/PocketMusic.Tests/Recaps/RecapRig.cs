using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.LibraryUi;

namespace PocketMusic.Tests.Recaps;

/// <summary>
/// A library with the recaps on a clock the test moves. Tracks with an odd number are by «Pearl Jam» (2), the others by «Земфира» (1); the
/// track N is on the album N. The clock starts on 1 March 2026 at noon.
/// </summary>
internal sealed class RecapRig : IAsyncDisposable
{
    private RecapRig(TempLibrary library)
    {
        Library = library;
        Store = new RecapStore(library.Writer, library.Time);
        Service = new RecapService(library.Writer, Store, library.Time, library.Log.For<RecapService>());
    }

    internal TempLibrary Library { get; }

    internal RecapStore Store { get; }

    internal RecapService Service { get; }

    internal static async Task<RecapRig> CreateAsync(int tracks = 12)
    {
        var library = await TempLibrary.CreateAsync();
        await UiCollection.Seed(library, tracks, tracks);
        return new RecapRig(library);
    }

    /// <summary>
    /// Moves the clock to a local moment, always forward.
    /// </summary>
    internal void At(string local)
    {
        var now = Library.Time.GetLocalNow();
        Library.Time.Advance(new DateTimeOffset(DateTime.Parse(local), now.Offset) - now);
    }

    internal Task PlayAsync(int track, string local, int times = 1, long played = 180_000, long duration = 240_000, string surface = "tracks", int offset = 0) =>
        Library.Writer.ExecuteAsync(c =>
        {
            for (var i = 0; i < times; i++)
            {
                Play(c, track, DateTime.Parse(local).AddMinutes(5 * i), played, duration, surface, offset);
            }
        });

    internal static void Play(SqliteConnection connection, int track, DateTime local, long played = 180_000, long duration = 240_000, string surface = "tracks", int offset = 0) => connection.Execute(
        """
        INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, surface_type, initiated_by, route,
            last_checkpoint_at_utc, counted, outcome)
        VALUES (@id, @id, 'session', @time, @offset, @time + @played, @duration, @played, @surface, 'user', 'speaker', @time, @counted, 'finished')
        """,
        ("@id", track), ("@time", new DateTimeOffset(local, TimeSpan.FromMinutes(offset)).ToUnixTimeMilliseconds()), ("@offset", offset), ("@duration", duration), ("@played", played),
        ("@surface", surface), ("@counted", surface != "import" && JournalCodes.IsCountedPlay(played, duration)));

    internal async Task<int> RunDueAsync()
    {
        var run = await Service.RunDueAsync();
        Assert.That(run.Remains, Is.False);
        return run.Made;
    }

    /// <summary>
    /// Whether the test breaks a recap on purpose. Otherwise a failure, which the service only logs, fails the test.
    /// </summary>
    internal bool MayFail { get; set; }

    internal Task RunAsync(string sql) => Library.Writer.ExecuteAsync(c => c.Execute(sql));

    internal RecapData Build(RecapPeriod period) => Library.Read(c => RecapBuilder.Build(c, period));

    internal RecapData Month(string day) => Build(RecapPeriod.Month(DateOnly.Parse(day)));

    internal async Task<Recap> OpenAsync(RecapKind kind) => (await Store.OpenAsync((await Store.ArchiveAsync()).First(r => r.Period.Kind == kind).Id))!;

    public async ValueTask DisposeAsync()
    {
        var errors = Library.Log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error).Select(e => e.Message).ToArray();
        await Library.DisposeAsync();
        if (!MayFail)
        {
            Assert.That(errors, Is.Empty);
        }
    }
}
