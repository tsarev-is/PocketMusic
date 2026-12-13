using System.Diagnostics;
using Avalonia.Input;

namespace PocketMusic.Library;

/// <summary>
/// Checks whether the Android host was asked to record inertia windows for SurfaceFlinger measurements.
/// </summary>
public sealed record LibraryScrollProbe(Func<bool> Enabled);

public sealed partial class LibraryScreen
{
    private int? inertiaGesture;
    private long measurementStart;
#if DEBUG
    private long previousTick, previousAllocation;
    private int previousCollections, preparedSlots;
    private (double Milliseconds, int Slots, long Bytes, int Collections) longestInterval;
#endif

    private void AttachScrollDiagnostics()
    {
        list.AddHandler(InputElement.ScrollGestureInertiaStartingEvent, (_, e) =>
        {
            measurementStart = actions.MeasureInertia ? Stopwatch.GetTimestamp() : 0;
            inertiaGesture = e.Id;
#if DEBUG
            longestInterval = default;
            BeginInterval(Stopwatch.GetTimestamp());
#endif
        }, handledEventsToo: true);
        list.AddHandler(InputElement.ScrollGestureEndedEvent, (_, e) =>
        {
            if (inertiaGesture != e.Id) return;
            inertiaGesture = null;
            if (measurementStart != 0)
                actions.LogInertiaWindow(measurementStart, Stopwatch.GetTimestamp());
#if DEBUG
            if (longestInterval.Milliseconds > 0)
                actions.LogInertia(longestInterval.Milliseconds, longestInterval.Slots, longestInterval.Bytes, longestInterval.Collections);
#endif
        }, handledEventsToo: true);
        list.DetachedFromVisualTree += (_, _) => inertiaGesture = null;
    }

#if DEBUG
    private void BeginInterval(long now)
    {
        previousTick = now;
        preparedSlots = 0;
        previousAllocation = GC.GetAllocatedBytesForCurrentThread();
        previousCollections = GC.CollectionCount(0);
    }

    private void RecordScrollInterval(long now)
    {
        if (inertiaGesture == null) return;
        var ms = Stopwatch.GetElapsedTime(previousTick, now).TotalMilliseconds;
        if (ms > longestInterval.Milliseconds)
            longestInterval = (ms, preparedSlots, GC.GetAllocatedBytesForCurrentThread() - previousAllocation,
                GC.CollectionCount(0) - previousCollections);
        BeginInterval(now);
    }
#endif
}
