using PocketMusic.Core.Platform;

namespace PocketMusic.Desktop.Playback;

/// <summary>
/// Checks a downloaded file by playing its beginning and its end into nothing.
/// </summary>
/// <param name="clock">
/// The clock.
/// </param>
internal sealed class MpvVerifier(TimeProvider clock) : IMediaVerifier
{
    private const int ProbeMs = 2000;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <inheritdoc />
    public Task<MediaProbe> ProbeAsync(string path, CancellationToken cancellationToken) => Task.Run(() => ProbeFileAsync(path, cancellationToken), cancellationToken);

    private async Task<MediaProbe> ProbeFileAsync(string path, CancellationToken token)
    {
        using var core = new MpvCore(clock, "null", "check");
        // Without a device the output need not keep the time of the music.
        core.Set("ao-null-untimed", "yes");
        var loaded = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        core.Reported += report =>
        {
            if (report.Kind == MpvEventKind.Loaded)
                loaded.TrySetResult(null);
            else if (report.Kind is MpvEventKind.Finished)
                finished.TrySetResult(null);
            else if (report.Kind == MpvEventKind.Failed)
            {
                loaded.TrySetResult(report.Error ?? "open");
                finished.TrySetResult(report.Error ?? "decode");
            }
        };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Limit);
        long? duration = null;
        try
        {
            core.Set("pause", "no");
            var id = core.Load(path, new Dictionary<string, string>());
            if (await loaded.Task.WaitAsync(limit.Token).ConfigureAwait(false) is not null)
                return new(false, null, "open");
            while (duration is null && !finished.Task.IsCompleted)
            {
                duration = core.Place?.DurationMs;
                if (duration is null)
                    await Task.Delay(20, limit.Token).ConfigureAwait(false);
            }

            if (duration is > 2 * ProbeMs)
                core.Seek(id, duration.Value - ProbeMs);
            return await finished.Task.WaitAsync(limit.Token).ConfigureAwait(false) is null ? new(true, duration) : new(false, duration, "decode");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(false, duration, "decode");
        }
    }
}
