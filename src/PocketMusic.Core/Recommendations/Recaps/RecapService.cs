using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Core.Recommendations.Recaps;

/// <summary>
/// The outcome of a run.
/// </summary>
/// <param name="Made">
/// How many recaps were written.
/// </param>
/// <param name="Remains">
/// Something due could not be made: the run has to be repeated soon.
/// </param>
public sealed record RecapRun(int Made, bool Remains);

/// <summary>
/// Makes the recaps that should be out: at six in the morning in the system job, and otherwise when the app comes to the front. Works on the
/// listening journal only, on a thread of the lowest priority, and never asks the network.
/// </summary>
/// <param name="writer">
/// The writer of the library.
/// </param>
/// <param name="store">
/// The recaps.
/// </param>
/// <param name="clock">
/// The clock with the time zone of the phone.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class RecapService(LibraryDbWriter writer, RecapStore store, TimeProvider clock, ILogger<RecapService> logger)
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    private const int Rounds = 3;

    /// <summary>
    /// Runs between the count of a recap and its writing, for tests.
    /// </summary>
    internal Func<Task>? BeforePublish { get; set; }

    /// <summary>
    /// Makes every recap that is missing by the schedule, the oldest first. Runs one after another: whoever comes second finds nothing to do.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the work; the recaps written so far stay.
    /// </param>
    /// <returns>
    /// What was written and whether something is still due.
    /// </returns>
    public async Task<RecapRun> RunDueAsync(CancellationToken cancellationToken = default)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (made, failed, done) = (0, false, false);
            for (var round = 0; round < Rounds && !done; round++)
            {
                // A restore may put another database in place at any moment: what was read from the old one is thrown away.
                var generation = writer.Generation;
                (done, failed) = (true, false);
                foreach (var period in await store.MissingAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var data = await BuildAsync(period, cancellationToken).ConfigureAwait(false);
                        if (BeforePublish is { } before)
                        {
                            await before().ConfigureAwait(false);
                        }

                        if (!await store.PublishAsync(period, data, generation, cancellationToken).ConfigureAwait(false))
                        {
                            done = false;
                            break;
                        }

                        made++;
                    }
                    catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
                    {
                        // One recap that cannot be made does not hold back the others; the job tries it again.
                        logger.LogError(exception, "The recap of a {Kind} could not be made.", RecapNames.Code(period.Kind));
                        failed = true;
                    }
                }
            }

            await store.RestorePlaylistsAsync(cancellationToken).ConfigureAwait(false);
            return new RecapRun(made, failed || !done);
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Counts this year until today without saving anything; the log tells how long it took.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The numbers.
    /// </returns>
    public async Task<RecapData> MeasureYearAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        return await BuildAsync(RecapPeriod.Year(today.Year, today), cancellationToken).ConfigureAwait(false);
    }

    private async Task<RecapData> BuildAsync(RecapPeriod period, CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        var data = await EditionService.QuietlyAsync(() => writer.Database.Read(c => RecapBuilder.Build(c, period, cancellationToken))).ConfigureAwait(false);
        logger.LogInformation("A recap of a {Kind} was counted in {Milliseconds:F0} ms.", RecapNames.Code(period.Kind), clock.GetElapsedTime(started).TotalMilliseconds);
        return data;
    }
}
