using System.Diagnostics;

namespace PocketMusic.Shell;

// Metadata arriving at startup may change the query results. Keep the relative positions already displayed.
internal sealed class RecentAlbumOrder
{
    private long firstShown;
    private long[] shown = [];
    private static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(5);

    internal List<T> Arrange<T>(IEnumerable<T> rows, Func<T, long> id)
    {
        var items = rows.ToList();
        if (firstShown != 0 && Stopwatch.GetElapsedTime(firstShown) < StartupWindow)
        {
            var positions = shown.Select((key, index) => (key, index)).ToDictionary(x => x.key, x => x.index);
            items = items.OrderBy(row => positions.GetValueOrDefault(id(row), int.MaxValue)).ToList();
        }
        if (firstShown == 0 && items.Count > 0) firstShown = Stopwatch.GetTimestamp();
        shown = items.Select(id).ToArray();
        return items;
    }
}
