using PocketMusic.Core.Recommendations.Evaluation;

namespace PocketMusic.Recommendations;

/// <summary>
/// Finds the rows that stood on the screen without a break for <see cref="ExposureLog.VisibleFor"/>. Each is given once.
/// </summary>
internal sealed class VisibleRows(TimeProvider clock)
{
    private readonly Dictionary<long, long> _since = [];
    private readonly HashSet<long> _done = [];

    /// <summary>
    /// Whether a row on the screen has not stood long enough yet.
    /// </summary>
    internal bool IsWaiting => _since.Count > 0;

    /// <summary>
    /// Forgets the time so far: something covered the rows, or the page is gone. A row that returns starts its second anew.
    /// </summary>
    internal void Interrupt() => _since.Clear();

    internal void Reset()
    {
        Interrupt();
        _done.Clear();
    }

    /// <summary>
    /// Takes the rows that are on the screen now.
    /// </summary>
    /// <param name="rows">
    /// The tracks of the rows.
    /// </param>
    /// <returns>
    /// The rows that have been there long enough.
    /// </returns>
    internal IReadOnlyCollection<long> Observe(IReadOnlyCollection<long> rows)
    {
        foreach (var gone in _since.Keys.Except(rows).ToArray())
        {
            _since.Remove(gone);
        }

        var shown = new List<long>();
        foreach (var row in rows.Where(row => !_done.Contains(row)))
        {
            if (!_since.TryGetValue(row, out var since))
            {
                _since[row] = clock.GetTimestamp();
            }
            else if (clock.GetElapsedTime(since) >= ExposureLog.VisibleFor)
            {
                _since.Remove(row);
                _done.Add(row);
                shown.Add(row);
            }
        }

        return shown;
    }
}
