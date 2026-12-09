using System.Globalization;
using PocketMusic.Core.Recommendations.Signals;

namespace PocketMusic.Core.Playback.Journal;

/// <summary>
/// Formats journal events and resume points for the Debug-only <c>dump-journal</c> command (<c>PM_JOURNAL</c>).
/// </summary>
public static class JournalDumpFormatter
{
    /// <summary>
    /// Returns the Russian specification label for <paramref name="reason"/>.
    /// </summary>
    /// <param name="reason">
    /// Signal ignore reason, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// Russian label, or <c>none</c>.
    /// </returns>
    public static string DescribeSignalIgnore(SignalIgnoreReason? reason) => reason switch
    {
        null => "none",
        SignalIgnoreReason.FocusLoss => "focus_loss (звонок или другое приложение)",
        SignalIgnoreReason.OutputDisconnected => "output_disconnected (отключение устройства вывода)",
        SignalIgnoreReason.LongPause => "long_pause (долгая пауза)",
        SignalIgnoreReason.ProcessKilled => "process_killed (процесс завершён)",
        SignalIgnoreReason.RouteChangeSkip => "route_change_skip (смена устройства вывода)",
        _ => "none",
    };

    /// <summary>
    /// Formats up to 20 recent listening events and stored resume points as lines for <c>PM_JOURNAL</c>.
    /// </summary>
    /// <param name="events">
    /// Recent listening events.
    /// </param>
    /// <param name="resumePoints">
    /// Stored resume points.
    /// </param>
    /// <returns>
    /// Formatted dump lines.
    /// </returns>
    public static IReadOnlyList<string> Format(
        IReadOnlyList<PlayEventRecord> events,
        IReadOnlyList<ResumePointRecord> resumePoints)
    {
        var lines = new List<string>(events.Count + resumePoints.Count + 1)
        {
            string.Create(CultureInfo.InvariantCulture, $"summary events={events.Count} resume_points={resumePoints.Count}"),
        };

        foreach (var e in events)
        {
            var reason = e.EndReason.ToCode() ?? "open";
            var surface = e.SurfaceId is null ? e.SurfaceType : $"{e.SurfaceType}:{e.SurfaceId}";
            var route = e.RouteName is null ? e.Route.ToCode() : $"{e.Route.ToCode()}({e.RouteName})";
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"event id={e.Id} track={e.TrackId} rec={e.RecordingId} session={e.SessionId} started={e.StartedAtUtc} tz={e.TzOffsetMin} ended={e.EndedAtUtc?.ToString(CultureInfo.InvariantCulture) ?? "null"} played_ms={e.PlayedMs} max_pos_ms={e.MaxPosMs} reason={reason} surface={surface} initiated_by={e.InitiatedBy} route={route} prev_track={e.PrevTrackId?.ToString(CultureInfo.InvariantCulture) ?? "null"} ignore={DescribeSignalIgnore(e.SignalIgnore)} counted={(e.Counted ? 1 : 0)}"));
        }

        foreach (var p in resumePoints)
        {
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"resume type={p.ObjectType.ToCode()} id={p.ObjectId} track={p.TrackId} index={p.SourceIndex} position_ms={p.PositionMs} finished={(p.Finished ? 1 : 0)} updated={p.UpdatedAtUtc} tracks={p.SourceTrackIds?.Count ?? 0}"));
        }

        return lines;
    }
}
