namespace PocketMusic.Core.Networking;

/// <summary>
/// What became of a connection to a host of the table.
/// </summary>
internal enum RouteOutcome
{
    /// <summary>
    /// A connection was made by the route.
    /// </summary>
    Routed,

    /// <summary>
    /// The route did not connect, or its server refused the host.
    /// </summary>
    Failed,

    /// <summary>
    /// The host was asked in the ordinary way after its route failed.
    /// </summary>
    Ordinary,
}

/// <summary>
/// Counts the connections of one network stack by route since the app started. It keeps numbers only: no hosts, addresses or paths.
/// </summary>
internal sealed class RouteCounters
{
    /// <summary>
    /// Starts a line in which the wrapper of yt-dlp tells of a connection: the family and the outcome follow.
    /// </summary>
    internal const string Line = "PMCONN\t";

    private static readonly int Outcomes = Enum.GetValues<RouteOutcome>().Length;

    private readonly int[] _counts = new int[Enum.GetValues<RouteFamily>().Length * Outcomes];

    /// <summary>
    /// The connections of the clients of the app.
    /// </summary>
    public static RouteCounters Http { get; } = new();

    /// <summary>
    /// The connections of yt-dlp.
    /// </summary>
    public static RouteCounters Extractor { get; } = new();

    /// <summary>
    /// Counts one connection.
    /// </summary>
    /// <param name="family">
    /// The service of its host.
    /// </param>
    /// <param name="outcome">
    /// What became of it.
    /// </param>
    public void Add(RouteFamily family, RouteOutcome outcome) => Interlocked.Increment(ref _counts[(int)family * Outcomes + (int)outcome]);

    /// <summary>
    /// The numbers of a family, in the order of <see cref="RouteOutcome" />.
    /// </summary>
    /// <param name="family">
    /// The service.
    /// </param>
    /// <returns>
    /// A copy of the numbers.
    /// </returns>
    public int[] Read(RouteFamily family) => _counts.AsSpan((int)family * Outcomes, Outcomes).ToArray();

    /// <summary>
    /// Counts a connection the wrapper of yt-dlp told of.
    /// </summary>
    /// <param name="line">
    /// A line of its output.
    /// </param>
    /// <returns>
    /// Whether the line was such a report, which is not a part of the output of yt-dlp.
    /// </returns>
    public bool TryTake(string line)
    {
        if (!line.StartsWith(Line, StringComparison.Ordinal))
            return false;
        var parts = line.Split('\t');
        if (parts.Length == 3 && Enum.TryParse<RouteFamily>(parts[1], out var family) && Enum.IsDefined(family) &&
            Enum.TryParse<RouteOutcome>(parts[2], out var outcome) && Enum.IsDefined(outcome))
        {
            Add(family, outcome);
        }

        return true;
    }
}
