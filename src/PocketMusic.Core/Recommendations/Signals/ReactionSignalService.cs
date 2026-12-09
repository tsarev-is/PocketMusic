namespace PocketMusic.Core.Recommendations.Signals;

/// <summary>
/// Writes and removes owner taste reactions in <c>feedback</c> without computing recommendation weights (M1 raw signals).
/// Removing a ♥ deletes the <c>like</c> reaction rather than recording a <c>dislike</c>; undoing restores the original timestamp.
/// </summary>
public sealed class ReactionSignalService
{
    private readonly FeedbackRepository _repository;
    private readonly TimeProvider _clock;

    /// <summary>
    /// Creates the signal service over <see cref="FeedbackRepository"/>.
    /// </summary>
    /// <param name="repository">
    /// Persistence repository for <c>feedback</c>.
    /// </param>
    /// <param name="clock">
    /// Clock used to stamp new reactions.
    /// </param>
    public ReactionSignalService(FeedbackRepository repository, TimeProvider clock)
    {
        _repository = repository;
        _clock = clock;
    }

    internal long NowUtcMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    internal static string NormalizeSurface(string? surface) => string.IsNullOrWhiteSpace(surface) ? "unknown" : surface;

    /// <summary>
    /// Records a <see cref="FeedbackKind.Like"/> reaction on <paramref name="targetType"/>/<paramref name="targetId"/>
    /// if not already present, preserving the existing timestamp when already liked.
    /// </summary>
    /// <param name="targetType">
    /// Entity kind (<c>recording</c> or <c>release_group</c> in M1).
    /// </param>
    /// <param name="targetId">
    /// Entity ID.
    /// </param>
    /// <param name="surface">
    /// UI surface where ♥ was placed.
    /// </param>
    /// <param name="contextTrackId">
    /// Track ID on which ♥ was placed when <paramref name="targetType"/> is <see cref="FeedbackTargetType.Recording"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// The stored reaction and whether it was newly created.
    /// </returns>
    public Task<(FeedbackRecord Record, bool Added)> AddLikeAsync(
        FeedbackTargetType targetType,
        long targetId,
        string surface,
        long? contextTrackId = null,
        CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        return _repository.AddIfMissingAsync(
            targetType,
            targetId,
            FeedbackKind.Like,
            now,
            string.IsNullOrWhiteSpace(surface) ? "unknown" : surface,
            contextTrackId,
            cancellationToken);
    }

    /// <summary>
    /// Removes a <see cref="FeedbackKind.Like"/> reaction without recording a <see cref="FeedbackKind.Dislike"/>.
    /// </summary>
    /// <param name="targetType">
    /// Entity kind.
    /// </param>
    /// <param name="targetId">
    /// Entity ID.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// The removed reaction snapshot for undo, or <see langword="null"/> if none existed.
    /// </returns>
    public Task<FeedbackRecord?> RemoveLikeAsync(
        FeedbackTargetType targetType,
        long targetId,
        CancellationToken cancellationToken = default)
    {
        return _repository.RemoveAsync(targetType, targetId, FeedbackKind.Like, cancellationToken);
    }

    /// <summary>
    /// Restores a previously removed reaction with its original primary key and <c>created_at_utc</c> timestamp.
    /// </summary>
    /// <param name="removed">
    /// Snapshot returned by <see cref="RemoveLikeAsync"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Cancels while waiting for the writer.
    /// </param>
    /// <returns>
    /// <see langword="true"/> if restored; otherwise <see langword="false"/>.
    /// </returns>
    public Task<bool> RestoreLikeAsync(FeedbackRecord removed, CancellationToken cancellationToken = default)
    {
        return _repository.RestoreAsync(removed, cancellationToken);
    }
}
