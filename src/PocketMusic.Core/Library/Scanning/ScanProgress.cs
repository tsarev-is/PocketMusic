namespace PocketMusic.Core.Library.Scanning;

/// <summary>
/// Phase of a scan.
/// </summary>
public enum ScanPhase
{
    /// <summary>
    /// No scan is running.
    /// </summary>
    Idle,

    /// <summary>
    /// Walking <c>Library/</c> and comparing it with the database.
    /// </summary>
    Checking,

    /// <summary>
    /// Reading tags of new and changed files; the only phase the status strip shows.
    /// </summary>
    Reading,

    /// <summary>
    /// Hashing files whose content hash is not known yet.
    /// </summary>
    Hashing,
}

/// <summary>
/// Progress of the running scan.
/// </summary>
/// <param name="Phase">
/// Current phase.
/// </param>
/// <param name="Processed">
/// Files done in the phase.
/// </param>
/// <param name="Discovered">
/// Files found for the phase so far.
/// </param>
/// <param name="IsFirstScan">
/// Whether the library was empty when the scan started.
/// </param>
public readonly record struct ScanProgressState(ScanPhase Phase, int Processed, int Discovered, bool IsFirstScan)
{
    /// <summary>
    /// No scan running.
    /// </summary>
    public static ScanProgressState Idle { get; } = new(ScanPhase.Idle, 0, 0, false);
}

/// <summary>
/// Why a scan did not run.
/// </summary>
public enum ScanSkipReason
{
    /// <summary>
    /// The scan ran.
    /// </summary>
    None,

    /// <summary>
    /// No "All files access".
    /// </summary>
    NoAccess,

    /// <summary>
    /// The shared storage is not mounted.
    /// </summary>
    NotMounted,

    /// <summary>
    /// The publication journal is not reconciled yet.
    /// </summary>
    ReconciliationPending,

    /// <summary>
    /// The first-run steps are not passed yet.
    /// </summary>
    FirstRunPending,

    /// <summary>
    /// <c>Library/</c> does not exist or cannot be listed.
    /// </summary>
    LibraryUnavailable,

    /// <summary>
    /// Access or storage went away during the scan; nothing was marked missing.
    /// </summary>
    Interrupted,
}

/// <summary>
/// Outcome of a scan.
/// </summary>
/// <param name="SkipReason">
/// Why the scan did not run, or <see cref="ScanSkipReason.None"/>.
/// </param>
/// <param name="AddedTracks">
/// New tracks.
/// </param>
/// <param name="UpdatedFiles">
/// Files whose tags were read again.
/// </param>
/// <param name="MissingFiles">
/// Files marked missing.
/// </param>
/// <param name="RejectedFiles">
/// Files skipped as unsupported or unreadable.
/// </param>
/// <param name="HadReading">
/// Whether the scan read tags (and so showed the status strip).
/// </param>
public sealed record ScanResult(
    ScanSkipReason SkipReason,
    int AddedTracks = 0,
    int UpdatedFiles = 0,
    int MissingFiles = 0,
    int RejectedFiles = 0,
    bool HadReading = false)
{
    /// <summary>
    /// Whether the scan ran.
    /// </summary>
    public bool Ran => SkipReason == ScanSkipReason.None;
}

/// <summary>
/// Progress of library scans for the interface.
/// </summary>
public interface IScanProgress
{
    /// <summary>
    /// The latest state.
    /// </summary>
    ScanProgressState Current { get; }

    /// <summary>
    /// Raised on a background thread when the state changes; at most four times a second within a phase,
    /// and always on a phase change.
    /// </summary>
    event EventHandler<ScanProgressState>? Changed;

    /// <summary>
    /// Raised on a background thread when a scan that ran is finished.
    /// </summary>
    event EventHandler<ScanResult>? Completed;
}

/// <summary>
/// The scanner's side of <see cref="IScanProgress"/>: limits how often <see cref="IScanProgress.Changed"/> fires.
/// </summary>
public sealed class ScanProgressReporter : IScanProgress
{
    /// <summary>
    /// Shortest time between two notifications within one phase.
    /// </summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(250);

    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private ScanProgressState _current = ScanProgressState.Idle;
    private ScanProgressState _published = ScanProgressState.Idle;
    private long _publishedAt;

    public ScanProgressReporter(TimeProvider time)
    {
        _time = time;
    }

    /// <inheritdoc />
    public event EventHandler<ScanProgressState>? Changed;

    /// <inheritdoc />
    public event EventHandler<ScanResult>? Completed;

    /// <inheritdoc />
    public ScanProgressState Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    /// <summary>
    /// Records a new state; notifies when the phase changed or enough time has passed.
    /// </summary>
    /// <param name="state">
    /// The new state.
    /// </param>
    public void Report(ScanProgressState state)
    {
        bool notify;
        lock (_lock)
        {
            _current = state;
            var now = _time.GetTimestamp();
            notify = state.Phase != _published.Phase
                || (state != _published && _time.GetElapsedTime(_publishedAt, now) >= MinInterval);
            if (notify)
            {
                _published = state;
                _publishedAt = now;
            }
        }

        if (notify)
        {
            Changed?.Invoke(this, state);
        }
    }

    /// <summary>
    /// Ends the scan: the state becomes idle and <see cref="IScanProgress.Completed"/> fires.
    /// </summary>
    /// <param name="result">
    /// Outcome of the scan.
    /// </param>
    public void Complete(ScanResult result)
    {
        Report(ScanProgressState.Idle);
        Completed?.Invoke(this, result);
    }
}
