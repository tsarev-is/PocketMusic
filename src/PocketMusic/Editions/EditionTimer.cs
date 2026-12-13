using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.ViewModels;

namespace PocketMusic.Editions;

/// <summary>
/// Tells an open page that an edition has come out or that the day has changed. Looks at the clock every minute while the page is on the
/// screen: a long wait would stand still together with the processor while the phone sleeps.
/// </summary>
/// <param name="clock">
/// The clock with the time zone of the phone.
/// </param>
/// <param name="changed">
/// Runs on the UI thread.
/// </param>
internal sealed class EditionTimer(TimeProvider clock, Action changed)
{
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(1);

    private ITimer? _timer;
    private DateTimeOffset _next;

    internal void Start()
    {
        Stop();
        _next = EditionSchedule.NextChange(clock.GetUtcNow(), clock.LocalTimeZone);
        _timer = clock.CreateTimer(_ => UiThread.Post(Look), null, Step, Step);
    }

    internal void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private void Look()
    {
        var now = clock.GetUtcNow();
        if (_timer is null || now < _next)
        {
            return;
        }

        _next = EditionSchedule.NextChange(now, clock.LocalTimeZone);
        changed();
    }
}
