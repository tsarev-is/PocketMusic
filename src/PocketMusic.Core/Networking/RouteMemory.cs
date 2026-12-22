using System.Collections.Concurrent;

namespace PocketMusic.Core.Networking;

/// <summary>
/// The hosts whose route failed. For ten minutes they are asked in the ordinary way, so that a slow failure is waited for once.
/// </summary>
/// <param name="clock">
/// Measures the time that has passed.
/// </param>
internal sealed class RouteMemory(TimeProvider clock)
{
    private static readonly TimeSpan Span = TimeSpan.FromMinutes(10);

    // Callers give a request up after three seconds at the earliest (the direct address of a track).
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(2.5);

    private readonly ConcurrentDictionary<string, long> _failures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The memory of all the clients of the app.
    /// </summary>
    public static RouteMemory Http { get; } = new(TimeProvider.System);

    /// <summary>
    /// The moment an attempt begins, for <see cref="IsStalled" />.
    /// </summary>
    /// <returns>
    /// The mark of the moment.
    /// </returns>
    public long Begin() => clock.GetTimestamp();

    /// <summary>
    /// Whether an attempt that was given up had gone without an answer long enough to count as failed. Many callers give up sooner than a
    /// connection does: without this a way that only hangs would never be left.
    /// </summary>
    /// <param name="began">
    /// The mark of <see cref="Begin" />.
    /// </param>
    /// <returns>
    /// <see langword="false" /> for an attempt somebody cancelled soon.
    /// </returns>
    public bool IsStalled(long began) => clock.GetElapsedTime(began) >= Stall;

    /// <summary>
    /// The last failure of the route of a host.
    /// </summary>
    /// <param name="host">
    /// The real host.
    /// </param>
    /// <returns>
    /// The mark of the failure for <see cref="Forget" />, or <see langword="null" /> when the route may be tried.
    /// </returns>
    public long? Find(string host)
    {
        var name = Name(host);
        if (!_failures.TryGetValue(name, out var mark))
            return null;
        if (clock.GetElapsedTime(mark) < Span)
            return mark;
        Forget(host, mark);
        return null;
    }

    /// <summary>
    /// Remembers that the route of a host has failed now.
    /// </summary>
    /// <param name="host">
    /// The real host.
    /// </param>
    public void Remember(string host) => _failures[Name(host)] = clock.GetTimestamp();

    /// <summary>
    /// Lets the route be tried again, because the ordinary way failed too.
    /// </summary>
    /// <param name="host">
    /// The real host.
    /// </param>
    /// <param name="mark">
    /// The failure that led to the ordinary way; a later one stays remembered.
    /// </param>
    public void Forget(string host, long mark) => _failures.TryRemove(new KeyValuePair<string, long>(Name(host), mark));

    private static string Name(string host) => host.TrimEnd('.');
}
