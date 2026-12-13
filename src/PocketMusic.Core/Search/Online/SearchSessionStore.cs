using PocketMusic.Core.Sources.Links;
using System.Text.Json;
using System.Text.Json.Serialization;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// The screen state of «Найти и скачать» that outlives the process.
/// </summary>
/// <param name="Query">
/// The text of the field.
/// </param>
/// <param name="Chip">
/// The selected chip.
/// </param>
/// <param name="Scroll">
/// The scroll offset.
/// </param>
/// <param name="Results">
/// The results shown, or <see langword="null"/>.
/// </param>
public sealed record SearchSession(string Query, string Chip, double Scroll, OnlineResults? Results, MusicLinkState? Music = null);

public enum MusicLinkStatus { Waiting, Reading, Ready, Failed, Offline, Fallback, Opened, NoAlbum }

public sealed record MusicLinkState(MusicLink Link, MusicLinkStatus Status, LinkQuery? Target = null);

internal sealed record MusicSession(MusicLinkState Music, OnlineResults? Results);

/// <summary>
/// Trim-safe JSON of the saved search screen.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(OnlineResults))]
[JsonSerializable(typeof(MusicSession))]
internal sealed partial class OnlineJson : JsonSerializerContext;

/// <summary>
/// Keeps the query, the chip, the scroll and the results of the network search in the library database (<c>search_session</c>), so
/// that opening the app shows them again without a request.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="time">
/// The clock.
/// </param>
public sealed class SearchSessionStore(LibraryDbWriter writer, TimeProvider time)
{
    private long _order;
    private long _saved;

    /// <summary>
    /// Reads the saved state.
    /// </summary>
    /// <param name="token">
    /// Cancels the read.
    /// </param>
    /// <returns>
    /// The state, or <see langword="null"/> when nothing was saved or it cannot be read.
    /// </returns>
    public async Task<SearchSession?> LoadAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        var row = await writer.Database.ReadAsync(
            c => c.Query("SELECT query, chip, scroll, results_json FROM search_session WHERE id = 1",
                r => (Query: r.GetString(0), Chip: r.GetString(1), Scroll: r.GetDouble(2), Json: r.IsDBNull(3) ? null : r.GetString(3))), token)
            .ConfigureAwait(false);
        if (row.Count == 0)
            return null;
        OnlineResults? results = null;
        MusicLinkState? music = null;
        if (row[0].Json is { } json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("music", out _))
                {
                    var saved = doc.RootElement.Deserialize(OnlineJson.Default.MusicSession)!;
                    music = saved.Music;
                    if (music.Status == MusicLinkStatus.Reading)
                        music = music with { Status = MusicLinkStatus.Waiting };
                    results = saved.Results?.Settled();
                }
                else
                    results = doc.RootElement.Deserialize(OnlineJson.Default.OnlineResults)?.Settled();
                // Results saved by an older version must still be shown; ones that cannot be filtered are dropped, not shown.
                if (results is not null)
                {
                    _ = ResultFilter.SourcesOf(results);
                    _ = ResultFilter.FormatsOf(results);
                }
            }
            catch (Exception e) when (e is JsonException or NullReferenceException or ArgumentException or InvalidOperationException)
            {
                results = null;
                music = null;
            }
        }

        return new SearchSession(row[0].Query, row[0].Chip, row[0].Scroll, results, music);
    }

    /// <summary>
    /// Saves the state.
    /// </summary>
    /// <param name="session">
    /// The state.
    /// </param>
    /// <returns>
    /// A task that completes when it is written.
    /// </returns>
    public async Task SaveAsync(SearchSession session)
    {
        // A thousand copies take a while to write down, and the interface thread asks for the save.
        var order = Interlocked.Increment(ref _order);
        var json = await Task.Run(() => session.Music is { } music
            ? JsonSerializer.Serialize(new MusicSession(music, session.Results), OnlineJson.Default.MusicSession)
            : session.Results is { } results ? JsonSerializer.Serialize(results, OnlineJson.Default.OnlineResults) : null).ConfigureAwait(false);
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var before = 0L;
        try
        {
            await writer.ExecuteAsync(c => Write(c)).ConfigureAwait(false);
        }
        catch
        {
            // Nothing was written: an earlier state that is still on its way may be.
            Interlocked.CompareExchange(ref _saved, before, order);
            throw;
        }

        void Write(Microsoft.Data.Sqlite.SqliteConnection c)
        {
            // A later state with fewer results may have been written down first.
            if (order < _saved)
                return;
            before = _saved;
            _saved = order;
            c.Execute(
                """
                INSERT INTO search_session (id, query, chip, scroll, results_json, updated_at) VALUES (1, @query, @chip, @scroll, @json, @now)
                ON CONFLICT (id) DO UPDATE SET query = @query, chip = @chip, scroll = @scroll, results_json = @json, updated_at = @now
                """,
                ("@query", session.Query), ("@chip", session.Chip), ("@scroll", session.Scroll), ("@json", json), ("@now", now));
        }
    }
}
