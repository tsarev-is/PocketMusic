using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Sources.SoundCloud;

/// <summary>
/// The state of SoundCloud for the row of «Настройки > Источники».
/// </summary>
public enum SoundCloudStatus
{
    /// <summary>
    /// Nothing was asked in the last day.
    /// </summary>
    Unknown,

    /// <summary>
    /// «Работает».
    /// </summary>
    Working,

    /// <summary>
    /// «Недоступен из текущей сети».
    /// </summary>
    Blocked,

    /// <summary>
    /// «Не отвечает».
    /// </summary>
    NoAnswer,

    /// <summary>
    /// «Ошибка ответа».
    /// </summary>
    Broken,
}

/// <summary>
/// The state of SoundCloud from its last operation.
/// </summary>
/// <param name="Status">
/// The state.
/// </param>
/// <param name="LastAttempt">
/// When the last operation ended, or <see langword="null"/> when there was none in the last day.
/// </param>
/// <param name="Total">
/// Operations in the last day.
/// </param>
/// <param name="Ok">
/// Successful operations in the last day.
/// </param>
public sealed record SoundCloudState(SoundCloudStatus Status, DateTimeOffset? LastAttempt, int Total, int Ok)
{
    /// <summary>
    /// No operation yet.
    /// </summary>
    public static SoundCloudState None { get; } = new(SoundCloudStatus.Unknown, null, 0, 0);
}

/// <summary>
/// Records the outcomes of the requests to SoundCloud (the shared table <c>source_health</c>, source <c>soundcloud</c>) and tells the state
/// of the source.
/// </summary>
/// <param name="writer">
/// The library database.
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
public sealed class SoundCloudHealth(LibraryDbWriter writer, TimeProvider clock)
{
    private const string Source = "soundcloud";

    /// <summary>
    /// Records a success, or the class of an error.
    /// </summary>
    /// <param name="error">
    /// The error, or <see langword="null"/> for a success (an answer «not found» is a success of the source).
    /// </param>
    /// <returns>
    /// A task that completes when the outcome is written.
    /// </returns>
    public async Task RecordAsync(SoundCloudError? error)
    {
        if (error is SoundCloudError.Disabled or SoundCloudError.WifiRequired)
            return;
        var now = clock.GetUtcNow();
        await writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM source_health WHERE time < @cut", ("@cut", now.AddDays(-1).ToUnixTimeMilliseconds()));
            c.Execute("INSERT INTO source_health(source,time,outcome) VALUES(@source,@time,@outcome)",
                ("@source", Source), ("@time", now.ToUnixTimeMilliseconds()), ("@outcome", error is null or SoundCloudError.NotFound ? "ok" : error.ToString()));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells the state from the last outcome of the last day.
    /// </summary>
    /// <returns>
    /// The state.
    /// </returns>
    public async Task<SoundCloudState> ReadAsync()
    {
        await writer.Ready.ConfigureAwait(false);
        var rows = await writer.Database.ReadAsync(c => c.Query(
            "SELECT outcome, time FROM source_health WHERE source=@source AND time>=@cut ORDER BY time DESC, rowid DESC",
            r => (Outcome: r.GetString(0), Time: r.GetInt64(1)), ("@source", Source), ("@cut", clock.GetUtcNow().AddDays(-1).ToUnixTimeMilliseconds())))
            .ConfigureAwait(false);
        if (rows.Count == 0)
            return SoundCloudState.None;
        var status = rows[0].Outcome switch
        {
            "ok" => SoundCloudStatus.Working,
            nameof(SoundCloudError.Blocked) => SoundCloudStatus.Blocked,
            nameof(SoundCloudError.NoAnswer) => SoundCloudStatus.NoAnswer,
            _ => SoundCloudStatus.Broken,
        };
        return new SoundCloudState(status, DateTimeOffset.FromUnixTimeMilliseconds(rows[0].Time), rows.Count, rows.Count(r => r.Outcome == "ok"));
    }
}
