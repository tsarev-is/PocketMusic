using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// A library with the generator of editions on a clock the test moves. It starts on Sunday, 1 March 2026, at noon.
/// </summary>
internal sealed class EditionRig : IAsyncDisposable
{
    private EditionRig(TasteRig taste)
    {
        Taste = taste;
        Store = new EditionStore(taste.Library.Writer, taste.Library.Time);
        Service = new EditionService(taste.Library.Writer, Store, taste.Affinities, taste.Graph, taste.Settings, taste.Library.Time, taste.Library.Log.For<EditionService>(), taste.Services,
            Model, taste.Facets, taste.Network, Switches, heavy: taste.Library.Heavy);
    }

    internal TasteRig Taste { get; }

    internal FakeSoundModel Model { get; } = new();

    internal BackgroundSwitches Switches { get; } = new(new MemorySettings());

    internal EditionStore Store { get; }

    internal EditionService Service { get; }

    internal LibraryDbWriter Writer => Taste.Library.Writer;

    internal static async Task<EditionRig> CreateAsync(ComparedWorker? worker = null)
    {
        var taste = await TasteRig.CreateAsync();
        taste.Library.Heavy = worker?.For(taste.Library);
        return new EditionRig(taste);
    }

    /// <summary>
    /// Moves the clock to a local moment, always forward.
    /// </summary>
    internal void At(int month, int day, int hour, int minute = 0)
    {
        var local = Taste.Library.Time.GetLocalNow();
        var next = new DateTimeOffset(2026, month, day, hour, minute, 0, local.Offset);
        Taste.Library.Time.Advance(next - local);
    }

    internal async Task<Edition?> MakeAsync(EditionList list, int slot = 0)
    {
        await Service.RunDueAsync(ahead: true);
        return await ShownAsync(list, slot);
    }

    internal async Task<Edition?> ShownAsync(EditionList list, int slot = 0) =>
        (await Store.StateAsync(list, slot)).IssueId is { } id ? await Store.OpenAsync(id) : null;

    internal static long[] Tracks(Edition? edition) => edition?.Rows.Where(r => r.TrackId is not null).Select(r => r.TrackId!.Value).ToArray() ?? [];

    /// <summary>
    /// Tracks of one artist, each heard so many times on different days.
    /// </summary>
    internal async Task<List<long>> ArtistAsync(string artist, int tracks, int listens = 0, string? style = null, int firstDaysAgo = 2)
    {
        var result = new List<long>();
        for (var i = 0; i < tracks; i++)
        {
            var track = await Taste.TrackAsync($"{artist} {i}", artist, style is null ? null : [style]);
            result.Add(track);
            for (var j = 0; j < listens; j++)
            {
                await Taste.ListenAsync(track, ago: TimeSpan.FromDays(firstDaysAgo + j));
            }
        }

        return result;
    }

    /// <summary>
    /// Enough listens of a track that is not in any list, to leave the first weeks behind.
    /// </summary>
    internal async Task WarmUpAsync(int count = EditionData.ColdStartListens)
    {
        var track = await Taste.TrackAsync("Разогрев", "Разогрев");
        await Writer.ExecuteAsync(c =>
        {
            var recording = c.Scalar<long>("SELECT recording_id FROM track WHERE id = @id", ("@id", track));
            for (var i = 0; i < count; i++)
            {
                c.Execute(
                    """
                    INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms, end_reason,
                        surface_type, initiated_by, route, last_checkpoint_at_utc, counted)
                    VALUES (@track, @recording, 'warm', @at, 0, @at + 200000, 200000, 200000, 200000, 'completed', 'tracks', 'user', 'speaker', @at + 200000, 1)
                    """,
                    ("@track", track), ("@recording", recording), ("@at", (Taste.Now - TimeSpan.FromDays(1)).ToUnixTimeMilliseconds() + i));
            }
        });
    }

    internal long Count(string sql, params (string, object?)[] parameters) => Taste.Library.Read(c => c.Scalar<long>(sql, parameters));

    /// <summary>
    /// Whether the test breaks a generation on purpose. Otherwise one that failed, which the service only logs, fails the test.
    /// </summary>
    internal bool MayFail { get; set; }

    public async ValueTask DisposeAsync()
    {
        var errors = Taste.Library.Log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error).Select(e => e.Message).ToArray();
        await Taste.DisposeAsync();
        if (!MayFail)
        {
            Assert.That(errors, Is.Empty);
        }
    }
}
