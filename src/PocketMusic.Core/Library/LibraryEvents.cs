namespace PocketMusic.Core.Library;

/// <summary>
/// What happened to the tracks of a <see cref="LibraryChange"/>.
/// </summary>
public enum LibraryChangeKind
{
    /// <summary>
    /// New tracks, or files that were indexed or reappeared.
    /// </summary>
    Added,

    /// <summary>
    /// Tags or files of existing tracks changed.
    /// </summary>
    Updated,

    /// <summary>
    /// The tracks lost their last available file.
    /// </summary>
    Missing,

    /// <summary>
    /// The tracks (or their album) were hidden.
    /// </summary>
    Hidden,

    /// <summary>
    /// The tracks (or their album) were shown again.
    /// </summary>
    Unhidden,

    /// <summary>
    /// The tracks went to the trash; the queue drops them.
    /// </summary>
    Trashed,

    /// <summary>
    /// The tracks came back from the trash.
    /// </summary>
    Restored,

    /// <summary>
    /// The tracks were deleted for good.
    /// </summary>
    Deleted,
}

/// <summary>
/// A committed change of the library.
/// </summary>
/// <param name="TrackIds">
/// Tracks the change touches.
/// </param>
/// <param name="Kind">
/// What happened to them.
/// </param>
public sealed record LibraryChange(IReadOnlyList<long> TrackIds, LibraryChangeKind Kind)
{
    /// <summary>
    /// Gets the path whose bytes were replaced in place, so playback can reopen an already buffered copy.
    /// </summary>
    public string? ReplacedPath { get; init; }

    /// <summary>
    /// The primary path changed while existing native streams could remain usable.
    /// </summary>
    public bool PrimaryFilesChanged { get; init; }

    /// <summary>
    /// Other copies took the place of the files: a player that holds one of the previous files goes on with the new copy, a playing one
    /// at once only when the owner asked for the replacement.
    /// </summary>
    public bool CopiesReplaced { get; init; }

    /// <summary>
    /// The owner pressed for this change.
    /// </summary>
    public bool ByOwner { get; init; }

    /// <summary>
    /// The previous path of a repaired download, used to reopen a blocked queue entry.
    /// </summary>
    public string? RepairedPath { get; init; }
}

/// <summary>
/// Library change notifications, raised after the transaction commits (on a background thread).
/// </summary>
public sealed class LibraryEvents
{
    /// <summary>
    /// Analysis or verification changed for these tracks. The flag indicates a change to local measurement state and library analysis progress.
    /// </summary>
    public event Action<IReadOnlyList<long>, bool>? AnalysisChanged;

    /// <summary>
    /// The description of the sound of these tracks changed (the tempo, the mood, the styles). Raised after the commit.
    /// </summary>
    public event Action<IReadOnlyList<long>>? SoundChanged;

    internal void RaiseSound(IReadOnlyList<long> tracks)
    {
        if (tracks.Count > 0) SoundChanged?.Invoke(tracks);
    }

    internal void RaiseAnalysis(IReadOnlyList<long> tracks, bool measurements) => AnalysisChanged?.Invoke(tracks, measurements);

    /// <summary>
    /// The files the library does not take («Неподдерживаемые форматы») changed; raised after the commit, also when no track changed.
    /// </summary>
    public event Action? UnsupportedChanged;

    internal void RaiseUnsupported() => UnsupportedChanged?.Invoke();

    /// <summary>
    /// Raised after every committed change.
    /// </summary>
    public event EventHandler<LibraryChange>? Changed;

    /// <summary>
    /// Raises <see cref="Changed"/> unless the change is empty.
    /// </summary>
    /// <param name="change">
    /// The committed change.
    /// </param>
    public void Raise(LibraryChange change)
    {
        if (change.TrackIds.Count > 0)
        {
            Changed?.Invoke(this, change);
        }
    }
}
