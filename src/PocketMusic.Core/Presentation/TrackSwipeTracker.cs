using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Presentation;

/// <summary>
/// The command a released track swipe asks for.
/// </summary>
public enum TrackSwipe
{
    /// <summary>
    /// The swipe did not pass the threshold, or it was not horizontal.
    /// </summary>
    None,

    /// <summary>
    /// A swipe to the left: the next track.
    /// </summary>
    Next,

    /// <summary>
    /// A swipe to the right: the previous track.
    /// </summary>
    Previous,
}

/// <summary>
/// Follows a horizontal swipe over the mini player title or the «Сейчас играет» cover: the direction is decided by the first
/// deliberate movement, a vertical gesture never switches the track, a swipe started in a system gesture zone is left to the system.
/// </summary>
/// <param name="threshold">
/// Share of the width a slow swipe must pass (0.3).
/// </param>
/// <param name="flingDpPerSecond">
/// Speed above which a short swipe still counts (a fling); <see langword="null"/> when only the distance counts.
/// </param>
/// <param name="miniPlayer">
/// Whether to use the mini player's shared direction lock.
/// </param>
public sealed class TrackSwipeTracker(double threshold = 0.3, double? flingDpPerSecond = null, bool miniPlayer = false)
{
    private enum Phase
    {
        Idle,
        Pending,
        Horizontal,
        Rejected,
    }

    private Phase phase;
    private double startX, startY, width;
    private double lastX;
    private TimeSpan lastTime, previousTime;
    private double previousX;

    /// <summary>
    /// Gets the horizontal displacement the content follows, in dp.
    /// </summary>
    public double Offset { get; private set; }

    /// <summary>
    /// Gets whether the gesture is locked to a horizontal swipe.
    /// </summary>
    public bool Horizontal => phase == Phase.Horizontal;

    /// <summary>
    /// Gets whether a pointer is being followed.
    /// </summary>
    public bool Active => phase is Phase.Pending or Phase.Horizontal;

    /// <summary>
    /// Starts following a pointer.
    /// </summary>
    /// <param name="x">
    /// Horizontal position relative to the swiped element, in dp.
    /// </param>
    /// <param name="y">
    /// Vertical position relative to the swiped element, in dp.
    /// </param>
    /// <param name="elementWidth">
    /// Width of the swiped element, in dp.
    /// </param>
    /// <param name="now">
    /// Time of the press.
    /// </param>
    /// <param name="excluded">
    /// System gesture zones; <paramref name="windowX"/> and <paramref name="windowY"/> are tested against them.
    /// </param>
    /// <param name="windowX">
    /// Horizontal position in the window, in dp.
    /// </param>
    /// <param name="windowY">
    /// Vertical position in the window, in dp.
    /// </param>
    public void Start(double x, double y, double elementWidth, TimeSpan now, IGestureExclusion? excluded = null, double? windowX = null,
        double? windowY = null)
    {
        Cancel();
        if (elementWidth <= 0 || excluded?.Contains(windowX ?? x, windowY ?? y) == true)
        {
            return;
        }

        startX = lastX = previousX = x;
        startY = y;
        width = elementWidth;
        lastTime = previousTime = now;
        phase = Phase.Pending;
    }

    /// <summary>
    /// Follows the pointer.
    /// </summary>
    /// <param name="x">
    /// Horizontal position relative to the swiped element, in dp.
    /// </param>
    /// <param name="y">
    /// Vertical position relative to the swiped element, in dp.
    /// </param>
    /// <param name="now">
    /// Time of the movement.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the gesture is a horizontal swipe and the element should follow the finger.
    /// </returns>
    public bool Move(double x, double y, TimeSpan now)
    {
        if (phase == Phase.Pending)
        {
            double dx = x - startX, dy = y - startY;
            var direction = miniPlayer ? SwipeDirectionLock.MiniPlayer(dx, dy) : SwipeDirectionLock.Decide(dx, dy);
            if (direction != SwipeDirection.Pending)
            {
                phase = direction == SwipeDirection.Horizontal ? Phase.Horizontal : Phase.Rejected;
            }
        }

        if (phase != Phase.Horizontal)
        {
            return false;
        }

        if (now > lastTime)
        {
            previousX = lastX;
            previousTime = lastTime;
        }

        lastX = x;
        lastTime = now;
        Offset = Math.Clamp(x - startX, -width, width);
        return true;
    }

    /// <summary>
    /// Ends the gesture on release.
    /// </summary>
    /// <param name="x">
    /// Horizontal position at release, in dp.
    /// </param>
    /// <param name="y">
    /// Vertical position at release, in dp.
    /// </param>
    /// <param name="now">
    /// Time of the release.
    /// </param>
    /// <returns>
    /// The command the swipe asks for; <see cref="TrackSwipe.None"/> returns the element to its place.
    /// </returns>
    public TrackSwipe Release(double x, double y, TimeSpan now)
    {
        // A release where the finger stopped keeps the speed of the last movement.
        if (Active && (phase == Phase.Pending || x != lastX))
        {
            Move(x, y, now);
        }

        var result = TrackSwipe.None;
        if (phase == Phase.Horizontal)
        {
            var passed = Math.Abs(Offset) >= threshold * width;
            var elapsed = (now - previousTime).TotalSeconds;
            var velocity = elapsed > 0 ? (lastX - previousX) / elapsed : 0;
            var flung = flingDpPerSecond is { } fling && Math.Abs(velocity) > fling && Math.Sign(velocity) == Math.Sign(Offset);
            if (Offset != 0 && (passed || flung))
            {
                result = Offset < 0 ? TrackSwipe.Next : TrackSwipe.Previous;
            }
        }

        Cancel();
        return result;
    }

    /// <summary>
    /// Drops the gesture without a command (lost pointer capture, a call, a system gesture).
    /// </summary>
    public void Cancel()
    {
        phase = Phase.Idle;
        Offset = 0;
    }
}
