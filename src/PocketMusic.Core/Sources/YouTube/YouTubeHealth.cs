using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// Outcomes for both YouTube hosts over the last 24 hours.
/// </summary>
public sealed record SourceHealth(int Total, int Ok, int Broken, bool Blocked)
{
    /// <summary>
    /// Whether repeated extraction failures dominate the observation period.
    /// </summary>
    public bool ExtractionErrors => Broken >= 3 && Broken * 2 >= Total;
    /// <summary>
    /// Rounded percentage of successful operations in the observation period.
    /// </summary>
    public int SuccessPercent => Total == 0 ? 0 : (int)Math.Round(100.0 * Ok / Total);
}

/// <summary>
/// Records and summarizes YouTube operations on this device.
/// </summary>
public sealed class YouTubeHealth(LibraryDbWriter writer, TimeProvider clock)
{
    internal DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>
    /// Records a success or the classified error of one operation.
    /// </summary>
    public async Task RecordAsync(EngineError? error)
    {
        var now = clock.GetUtcNow();
        await writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM source_health WHERE time < @cut", ("@cut", now.AddDays(-1).ToUnixTimeMilliseconds()));
            c.Execute("INSERT INTO source_health(source,time,outcome) VALUES('youtube',@time,@outcome)",
                ("@time", now.ToUnixTimeMilliseconds()), ("@outcome", error?.ToString() ?? "ok"));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Summarizes outcomes within the rolling 24-hour window.
    /// </summary>
    public async Task<SourceHealth> ReadAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        var rows = await writer.Database.ReadAsync(c => c.Query(
            "SELECT outcome FROM source_health WHERE source='youtube' AND time>=@cut ORDER BY time DESC,rowid DESC",
            r => r.GetString(0), ("@cut", clock.GetUtcNow().AddDays(-1).ToUnixTimeMilliseconds()))).ConfigureAwait(false);
        return new(rows.Count, rows.Count(s => s == "ok"), rows.Count(s => s == nameof(EngineError.ExtractorBroken)),
            rows.FirstOrDefault() == nameof(EngineError.Blocked));
    }
}
