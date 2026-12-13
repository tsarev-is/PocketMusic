using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// The stages of the start of a track outside the collection, in the order they come.
/// </summary>
public enum NetworkStartStage
{
    /// <summary>
    /// The owner pressed «Играть», or the track became the current one while nothing sounds.
    /// </summary>
    Press,

    /// <summary>
    /// The player asked for the address of the stream.
    /// </summary>
    Ask,

    /// <summary>
    /// The request got the turn of its source.
    /// </summary>
    Turn,

    /// <summary>
    /// The extraction began: a request left, or the extractor got its command.
    /// </summary>
    Extract,

    /// <summary>
    /// The address is here.
    /// </summary>
    Address,

    /// <summary>
    /// The first bytes of the stream came.
    /// </summary>
    Bytes,

    /// <summary>
    /// The track sounds.
    /// </summary>
    Sound,
}

/// <summary>
/// One measured start: the offsets of the stages from the press, the way the address was found and how it ended.
/// </summary>
/// <param name="Offsets">
/// Milliseconds from the press to each stage that came.
/// </param>
/// <param name="Source">
/// «fast», «yt-dlp», «known» (the address was in memory) or «cache» (the track needed no address).
/// </param>
/// <param name="Outcome">
/// «sound», «failed» (the track was passed over) or «left» (the owner paused, cancelled or started something else first).
/// </param>
public sealed record NetworkStart(IReadOnlyDictionary<NetworkStartStage, long> Offsets, string Source, string Outcome)
{
    /// <summary>
    /// Whether the track began to sound.
    /// </summary>
    public bool Sounded => Outcome == NetworkStartTimeline.Sounded;

    /// <summary>
    /// Whether the track was passed over without a sound: a miss of the time to the sound.
    /// </summary>
    public bool Missed => Outcome == NetworkStartTimeline.Failed;

    /// <summary>
    /// The length of one stage: from the stage before it that came to this one; <see langword="null"/> when the stage did not come.
    /// </summary>
    /// <param name="stage">
    /// The stage.
    /// </param>
    /// <returns>
    /// The milliseconds.
    /// </returns>
    public long? Duration(NetworkStartStage stage)
    {
        if (stage == NetworkStartStage.Press || !Offsets.TryGetValue(stage, out var at))
            return null;
        var before = 0L;
        for (var earlier = stage - 1; earlier > NetworkStartStage.Press; earlier--)
        {
            if (Offsets.TryGetValue(earlier, out var previous))
            {
                before = previous;
                break;
            }
        }

        return Math.Max(0, at - before);
    }

    /// <summary>
    /// From the press to the last stage that came: to the sound when the track sounded.
    /// </summary>
    public long Total => Offsets.Count == 0 ? 0 : Offsets.Values.Max();
}

/// <summary>
/// Measures each start of a track outside the collection: from the press to the sound, by stages. Each start leaves one line
/// <c>PLAY-NET-START</c> in the diagnostic log with the lengths of the stages and the way the address was found: no ID, no address, no
/// name. The last starts stay in memory for <see cref="Report"/>. Marks come from any thread.
/// </summary>
public sealed class NetworkStartTimeline
{
    /// <summary>
    /// The code of the line.
    /// </summary>
    public const string Code = "PLAY-NET-START";

    /// <summary>
    /// The outcome of a start that sounded.
    /// </summary>
    public const string Sounded = "sound";

    /// <summary>
    /// The outcome of a start that was passed over without a sound.
    /// </summary>
    public const string Failed = "failed";

    /// <summary>
    /// The outcome of a start the owner left before a sound.
    /// </summary>
    public const string Left = "left";

    /// <summary>
    /// How many starts the report takes.
    /// </summary>
    public const int Kept = 50;

    /// <summary>
    /// The stages a line names, in its order.
    /// </summary>
    internal static readonly IReadOnlyList<(string Name, NetworkStartStage Stage)> Stages =
    [
        ("ask", NetworkStartStage.Ask), ("queue", NetworkStartStage.Turn), ("launch", NetworkStartStage.Extract), ("extract", NetworkStartStage.Address),
        ("bytes", NetworkStartStage.Bytes), ("sound", NetworkStartStage.Sound),
    ];

    // A stage that comes a little before the press (the player of another thread was quicker than the coordinator) belongs to the start.
    private static readonly TimeSpan Early = TimeSpan.FromSeconds(1);

    // A start passed over without a sound, in the percentiles of the time to the sound.
    private const long Miss = long.MaxValue;

    private readonly TimeProvider _clock;
    private readonly ILogger<NetworkStartTimeline> _logger;
    private readonly Lock _lock = new();
    private readonly Queue<NetworkStart> _recent = new();
    private readonly Dictionary<string, Dictionary<NetworkStartStage, long>> _early = new(StringComparer.Ordinal);
    private Open? _open;

    /// <summary>
    /// Creates the measurement.
    /// </summary>
    /// <param name="clock">
    /// The clock of the stages.
    /// </param>
    /// <param name="logger">
    /// The diagnostic log.
    /// </param>
    public NetworkStartTimeline(TimeProvider clock, ILogger<NetworkStartTimeline> logger) => (_clock, _logger) = (clock, logger);

    /// <summary>
    /// The last starts, the oldest first.
    /// </summary>
    public IReadOnlyList<NetworkStart> Recent
    {
        get
        {
            lock (_lock)
            {
                return [.. _recent];
            }
        }
    }

    /// <summary>
    /// Begins a new start of a track and ends the one before it, which the owner left.
    /// </summary>
    /// <param name="id">
    /// The stable ID of the track, or the reference of a preview; it is never written.
    /// </param>
    /// <param name="waited">
    /// How long ago the command of the owner came: the start is measured from it.
    /// </param>
    public void Press(string id, TimeSpan waited = default)
    {
        NetworkStart? ended;
        lock (_lock)
        {
            var now = _clock.GetTimestamp();
            var at = now - (long)(Math.Max(0, waited.TotalSeconds) * _clock.TimestampFrequency);
            ended = _open is { } left ? End(left, Left) : null;
            _open = new Open(id, at);
            if (_early.Remove(id, out var marks))
            {
                // A stage that comes a little before the press belongs to the start: the player of another thread was quicker.
                foreach (var (early, mark) in marks.Where(m => m.Value >= at || _clock.GetElapsedTime(m.Value, at) <= Early))
                    _open.Marks[early] = Math.Max(mark, at);
            }

            _early.Clear();
        }

        Write(ended);
    }

    /// <summary>
    /// Notes a stage of a track. A press begins a new start (<see cref="Press"/>); other stages count only for the track that was pressed,
    /// each once.
    /// </summary>
    /// <param name="id">
    /// The stable ID of the track, or the reference of a preview; it is never written.
    /// </param>
    /// <param name="stage">
    /// The stage.
    /// </param>
    public void Mark(string id, NetworkStartStage stage)
    {
        if (stage == NetworkStartStage.Press)
        {
            Press(id);
            return;
        }

        NetworkStart? finished = null;
        lock (_lock)
        {
            var now = _clock.GetTimestamp();
            if (_open is { } open && open.Id == id)
            {
                open.Marks.TryAdd(stage, now);
                if (stage == NetworkStartStage.Sound)
                {
                    finished = End(open, Sounded);
                    _open = null;
                }
            }
            else
            {
                if (_early.Count > 8)
                    _early.Clear();
                if (!_early.TryGetValue(id, out var marks))
                    _early[id] = marks = [];
                marks.TryAdd(stage, now);
            }
        }

        Write(finished);
    }

    /// <summary>
    /// Notes how the address of the track that starts was found.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <param name="source">
    /// «fast», «yt-dlp», «known» or «cache».
    /// </param>
    public void From(string id, string source)
    {
        lock (_lock)
        {
            if (_open is { } open && open.Id == id)
                open.Source ??= source;
        }
    }

    /// <summary>
    /// The track that starts was passed over without a sound.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    public void Fail(string id) => Close(id, Failed);

    /// <summary>
    /// The owner left the start of a track before it sounded: a pause, a cancelled preview, or something else plays now. A later press of
    /// the same track is a start of its own.
    /// </summary>
    /// <param name="id">
    /// The stable ID, or the reference of a preview.
    /// </param>
    public void Abandon(string id) => Close(id, Left);

    /// <summary>
    /// The p50 and p95 of each stage over the last starts, one line per stage, for the debug command.
    /// </summary>
    /// <returns>
    /// The lines.
    /// </returns>
    public IReadOnlyList<string> Report() => Report(Recent);

    /// <summary>
    /// Forgets the last starts, so that the next report takes only the starts after this.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _recent.Clear();
        }
    }

    /// <summary>
    /// The p50 and p95 of each stage over every start that reached it, and of the time to the sound over the starts that sounded or were
    /// passed over: one passed over is a miss («miss» when a percentile falls on it). Starts the owner left count for their stages only.
    /// </summary>
    /// <param name="starts">
    /// The starts.
    /// </param>
    /// <returns>
    /// One line per stage and one for the whole start.
    /// </returns>
    public static IReadOnlyList<string> Report(IReadOnlyList<NetworkStart> starts)
    {
        var sounded = starts.Where(s => s.Sounded).ToArray();
        var sources = sounded.GroupBy(s => s.Source).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key + "=" + g.Count().ToString(CultureInfo.InvariantCulture));
        var lines = new List<string>
        {
            string.Join(' ', [Code, "report", "starts=" + sounded.Length.ToString(CultureInfo.InvariantCulture),
                "failed=" + starts.Count(s => s.Missed).ToString(CultureInfo.InvariantCulture), "of=" + starts.Count.ToString(CultureInfo.InvariantCulture),
                .. sources]),
        };
        foreach (var (name, stage) in Stages)
            lines.Add(Line(name, [.. starts.Select(s => s.Duration(stage)).OfType<long>()]));
        lines.Add(Line("total", [.. starts.Where(s => s.Sounded || s.Missed).Select(s => s.Missed ? Miss : s.Total)]));
        return lines;

        static string Line(string name, IReadOnlyList<long> values) => values.Count == 0
            ? $"{Code} {name} n=0"
            : $"{Code} {name} p50={Value(Percentile(values, 50))} p95={Value(Percentile(values, 95))} n={values.Count.ToString(CultureInfo.InvariantCulture)}";

        static string Value(long ms) => ms == Miss ? "miss" : ms.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The nearest-rank percentile: the smallest value that at least <paramref name="percent"/> % of the values do not exceed.
    /// </summary>
    /// <param name="values">
    /// The values, in any order; at least one.
    /// </param>
    /// <param name="percent">
    /// From 0 to 100.
    /// </param>
    /// <returns>
    /// The value.
    /// </returns>
    public static long Percentile(IReadOnlyList<long> values, double percent)
    {
        ArgumentOutOfRangeException.ThrowIfZero(values.Count);
        var sorted = values.Order().ToArray();
        var rank = (int)Math.Ceiling(percent / 100 * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }

    /// <summary>
    /// The line of one start: the length of each stage in milliseconds («-» for one that did not come), the total, the way the address was
    /// found and the outcome.
    /// </summary>
    /// <param name="start">
    /// The start.
    /// </param>
    /// <returns>
    /// The line without the code.
    /// </returns>
    public static string Line(NetworkStart start)
    {
        var line = new StringBuilder();
        line.Append("source=").Append(start.Source).Append(" outcome=").Append(start.Outcome);
        foreach (var (name, stage) in Stages)
        {
            line.Append(' ').Append(name).Append('=');
            if (start.Duration(stage) is { } ms)
                line.Append(ms.ToString(CultureInfo.InvariantCulture));
            else
                line.Append('-');
        }

        return line.Append(" total=").Append(start.Total.ToString(CultureInfo.InvariantCulture)).ToString();
    }

    private void Close(string id, string outcome)
    {
        NetworkStart? ended = null;
        lock (_lock)
        {
            if (_open is { } open && open.Id == id)
            {
                ended = End(open, outcome);
                _open = null;
            }
        }

        Write(ended);
    }

    private NetworkStart End(Open open, string outcome)
    {
        var offsets = open.Marks.ToDictionary(m => m.Key, m => Math.Max(0, (long)_clock.GetElapsedTime(open.At, m.Value).TotalMilliseconds));
        // A track whose bytes were all here needed no address.
        var source = open.Source ?? (open.Marks.ContainsKey(NetworkStartStage.Ask) ? "unknown" : "cache");
        var start = new NetworkStart(offsets, source, outcome);
        _recent.Enqueue(start);
        while (_recent.Count > Kept)
            _recent.Dequeue();
        return start;
    }

    private void Write(NetworkStart? start)
    {
        if (start is not null)
            _logger.LogInformation("{Code} {Stages}", Code, Line(start));
    }

    private sealed class Open(string id, long at)
    {
        public string Id { get; } = id;

        public long At { get; } = at;

        public Dictionary<NetworkStartStage, long> Marks { get; } = [];

        public string? Source { get; set; }
    }
}
