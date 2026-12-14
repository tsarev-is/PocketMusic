using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Analysis;

/// <summary>
/// The local measurements for a pair of copies.
/// </summary>
/// <param name="Current">
/// Measurements of the installed file.
/// </param>
/// <param name="Candidate">
/// Measurements of the staged candidate.
/// </param>
/// <param name="Alignment">
/// The measured audio alignment.
/// </param>
public sealed record ComparedCopies(AudioMeasurements Current, AudioMeasurements Candidate, CopyAlignment Alignment);

/// <summary>
/// Decodes two complete files and computes local measurements. The checkpoint may stop work at a thermal boundary.
/// </summary>
public interface ICopyAudioAnalyzer
{
    /// <summary>
    /// Compares the complete audio from both files.
    /// </summary>
    ComparedCopies Compare(string current, string candidate, Action checkpoint, CancellationToken token);
    /// <summary>
    /// Compares only the opening audio available in both files.
    /// </summary>
    ComparedCopies? CompareOpening(string current, string candidate, Action checkpoint, CancellationToken token) => null;
}

/// <summary>
/// The verification outcome and the measurements used to produce it.
/// </summary>
/// <param name="Verification">
/// The local verification verdict.
/// </param>
/// <param name="Measurements">
/// Measurements, when both copies decoded.
/// </param>
public sealed record CopyVerificationResult(CopyVerification Verification, ComparedCopies? Measurements);

/// <summary>
/// Verifies staged copies locally using source and tag evidence supplied by the caller.
/// </summary>
public sealed class CopyVerifier(ICopyAudioAnalyzer analyzer, IAnalysisConditions device, TimeProvider time,
    ILogger<CopyVerifier> logger)
{
    private readonly SemaphoreSlim _worker = new(1, 1);

    /// <summary>
    /// The rules that judge a measured pair; the app always has the shipped ones with their calibration.
    /// </summary>
    internal Func<ComparedCopies, CopyIdentity, CopyIdentity, bool, CopyVerification> Judge { get; init; } = CopyVerdict.Verdict;

    /// <summary>
    /// Compares two files locally and evaluates their identity evidence.
    /// </summary>
    /// <param name="currentPath">
    /// The file of the library.
    /// </param>
    /// <param name="candidatePath">
    /// The copy.
    /// </param>
    /// <param name="current">
    /// What is known of the file.
    /// </param>
    /// <param name="candidate">
    /// What is known of the copy.
    /// </param>
    /// <param name="youtubeCounterpart">
    /// Whether YouTube links the two as a clip and its album track.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="chosen">
    /// Whether the owner chose this copy: the same sound is enough then, unless something speaks against it.
    /// </param>
    /// <returns>
    /// The decision with the measurements.
    /// </returns>
    public async Task<CopyVerificationResult> VerifyAsync(string currentPath, string candidatePath,
        CopyIdentity current, CopyIdentity candidate, bool youtubeCounterpart = false,
        CancellationToken token = default, bool chosen = false)
    {
        await _worker.WaitAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                try
                {
                    var pair = await Task.Run(() =>
                    {
                        Checkpoint();
                        return analyzer.Compare(currentPath, candidatePath, Checkpoint, token);
                    }, token).ConfigureAwait(false);
                    var verdict = Judge(pair, current, candidate, youtubeCounterpart);
                    return new(chosen && verdict.Decision == CopyDecision.NeedsReview
                        ? CopyVerdict.Verdict(pair, current, candidate, youtubeCounterpart, CopyCalibration.Shipped, chosen) : verdict, pair);
                }
                catch (CoolingRequired)
                {
                    while (device.Hot)
                        await Task.Delay(AnalysisWork.ThermalRetry, time, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                    or AnalysisEnvironmentException or InvalidDataException or InvalidOperationException)
                {
                    logger.LogWarning("Copy verification is unavailable ({ErrorType}).", ex.GetType().Name);
                    return new(new(CopyDecision.NeedsReview, CopyReason.Unavailable), null);
                }
            }
        }
        finally
        {
            _worker.Release();
        }

        void Checkpoint()
        {
            token.ThrowIfCancellationRequested();
            if (device.Hot) throw new CoolingRequired();
        }
    }

    internal async Task<OpeningComparison> CompareOpeningAsync(string currentPath, string candidatePath, CancellationToken token)
    {
        if (device.Hot || !await _worker.WaitAsync(0, token).ConfigureAwait(false))
            return OpeningComparison.Inconclusive;
        try
        {
            var pair = await Task.Run(() => analyzer.CompareOpening(currentPath, candidatePath, () =>
            {
                token.ThrowIfCancellationRequested();
                if (device.Hot) throw new CoolingRequired();
            }, token), token).ConfigureAwait(false);
            if (pair is null || pair.Current.DurationMs < 39000 || pair.Candidate.DurationMs < 39000
                || pair.Current.LoudnessLufs is not > -40 || pair.Candidate.LoudnessLufs is not > -40)
                return OpeningComparison.Inconclusive;
            return pair.Alignment switch
            {
                { WindowsAgree: true, Coverage: >= 0.90 } => OpeningComparison.Matches,
                { StartShift: null, MiddleShift: null, EndShift: null } => OpeningComparison.ClearlyDifferent,
                _ => OpeningComparison.Inconclusive,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or AnalysisEnvironmentException or InvalidDataException or InvalidOperationException or CoolingRequired)
        {
            return OpeningComparison.Inconclusive;
        }
        finally
        {
            _worker.Release();
        }
    }

    private sealed class CoolingRequired : Exception;
}

/// <summary>
/// The result of comparing only the opening audio.
/// </summary>
public enum OpeningComparison
{
    /// <summary>
    /// The opening does not support a conclusion.
    /// </summary>
    Inconclusive,
    /// <summary>
    /// The openings are consistent.
    /// </summary>
    Matches,
    /// <summary>
    /// The openings differ enough to cancel the download.
    /// </summary>
    ClearlyDifferent,
}

/// <summary>
/// Optional early download checkpoint. Completion always runs the ordinary full verification.
/// </summary>
public sealed class CopyDownloadOpeningCheck(bool enabled = false)
{
    /// <summary>
    /// Checks the opening if enabled and cancels the download on a clear mismatch.
    /// </summary>
    public Task CheckAsync(CopyVerifier verifier, string currentPath, string partialPath, CancellationTokenSource download) =>
        CheckAsync(token => verifier.CompareOpeningAsync(currentPath, partialPath, token), download);

    internal async Task CheckAsync(Func<CancellationToken, Task<OpeningComparison>> compare, CancellationTokenSource download)
    {
        if (enabled && await compare(download.Token).ConfigureAwait(false) == OpeningComparison.ClearlyDifferent)
            await download.CancelAsync().ConfigureAwait(false);
    }
}
