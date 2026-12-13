namespace PocketMusic.Core.Presentation;

/// <summary>
/// Measures downward velocity over the last 100 milliseconds of a pointer gesture.
/// </summary>
public sealed class DownwardFling
{
    private const int WindowMs = 100;
    private const int MinimumSampleMs = 8;
    private const double MinVelocity = 650;
    private readonly LinkedList<(ulong Time, double Y)> _samples = new();
    private (ulong Time, double Y) _last;

    /// <summary>
    /// Starts measuring a gesture at its first position.
    /// </summary>
    public void Start(ulong timestamp, double y)
    {
        _samples.Clear();
        _last = (timestamp, y);
    }

    /// <summary>
    /// Records a pointer position and the input event's timestamp in milliseconds.
    /// </summary>
    public void Add(ulong timestamp, double y)
    {
        if (timestamp < _last.Time)
            return;
        if (timestamp == _last.Time)
        {
            _last.Y = y;
            return;
        }

        _samples.AddLast(_last);
        _last = (timestamp, y);
        var cutoff = Cutoff;
        while (_samples.First?.Next is { Value.Time: var time } && time <= cutoff)
            _samples.RemoveFirst();
    }

    /// <summary>
    /// Indicates whether the latest samples describe a downward fling.
    /// </summary>
    public bool IsFling => Velocity >= MinVelocity;

    /// <summary>
    /// Signed velocity in dp per second, positive downward.
    /// </summary>
    public double Velocity
    {
        get
        {
            if (_samples.First is not { } first) return 0;
            var start = first.Value;
            var cutoff = Cutoff;
            if (start.Time < cutoff)
            {
                var end = first.Next?.Value ?? _last;
                var fraction = (double)(cutoff - start.Time) / (end.Time - start.Time);
                start = (cutoff, start.Y + fraction * (end.Y - start.Y));
            }
            var milliseconds = _last.Time - start.Time;
            return milliseconds >= MinimumSampleMs ? (_last.Y - start.Y) * 1000 / milliseconds : 0;
        }
    }

    private ulong Cutoff => _last.Time > WindowMs ? _last.Time - WindowMs : 0;
}
