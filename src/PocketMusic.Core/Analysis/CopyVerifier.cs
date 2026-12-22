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
/// What a comparison measures. It is chosen before the files are decoded: the whole track takes about five times the memory of the alignment.
/// </summary>
public enum CopyComparison
{
    /// <summary>
    /// How the fingerprints align: enough for a copy the owner chose.
    /// </summary>
    Alignment,

    /// <summary>
    /// Also how the sound agrees over the whole track: needed for a copy nobody chose.
    /// </summary>
    WholeTrack,
}

/// <summary>
/// One decoded copy with what a later comparison of it needs, so that the file is not decoded again.
/// </summary>
/// <param name="measurements">
/// The measurements of the file.
/// </param>
/// <param name="stream">
/// The finished stream, or <see langword="null"/> where there is none to compare (a fake of the tests).
/// </param>
/// <param name="comparison">
/// What the stream was decoded for.
/// </param>
public sealed class DecodedCopy(AudioMeasurements measurements, IDisposable? stream, CopyComparison comparison) : IDisposable
{
    /// <summary>
    /// The measurements of the file.
    /// </summary>
    public AudioMeasurements Measurements { get; } = measurements;

    internal CopyComparison Comparison { get; } = comparison;

    internal NativeAnalyzer? Stream { get; } = stream as NativeAnalyzer;

    /// <summary>
    /// About how much native memory the stream holds.
    /// </summary>
    internal long Bytes => Stream is { OverBudget: true } ? 0
        : Measurements.DurationMs * (Comparison == CopyComparison.WholeTrack ? 38 : 8);

    /// <inheritdoc />
    public void Dispose() => stream?.Dispose();
}

/// <summary>
/// A file is longer than a comparison may take: nothing is said of the pair.
/// </summary>
public sealed class CopyTooLongException() : Exception("The file is too long to compare.");

/// <summary>
/// Decodes two complete files and computes local measurements. The checkpoint may stop work at a thermal boundary.
/// </summary>
public interface ICopyAudioAnalyzer
{
    /// <summary>
    /// Compares the complete audio from both files.
    /// </summary>
    /// <param name="current">
    /// The file of the library.
    /// </param>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    /// <param name="comparison">
    /// What to measure.
    /// </param>
    /// <param name="decoded">
    /// The copy as <see cref="Decode"/> left it, or <see langword="null"/> to decode it here. The caller disposes it.
    /// </param>
    /// <param name="checkpoint">
    /// Called all through the work, also inside the comparison of the decoded files; it may throw to stop.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The measurements.
    /// </returns>
    /// <exception cref="CopyTooLongException">
    /// One of the files is longer than a comparison may take.
    /// </exception>
    ComparedCopies Compare(string current, string candidate, CopyComparison comparison, DecodedCopy? decoded, Action checkpoint, CancellationToken token);

    /// <summary>
    /// Decodes a copy once for its measurements and a later <see cref="Compare"/>.
    /// </summary>
    /// <param name="path">
    /// The copy.
    /// </param>
    /// <param name="comparison">
    /// What the comparison will measure.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The decoded copy, or <see langword="null"/> when this analyzer keeps nothing between the two.
    /// </returns>
    DecodedCopy? Decode(string path, CopyComparison comparison, CancellationToken token) => null;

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

    // The copies decoded for their quality whose comparison is still to come, the oldest first.
    private const long MostKeptBytes = 48L * 1024 * 1024;
    private readonly List<(string Sha, DecodedCopy Copy)> _kept = [];

    /// <summary>
    /// The rules that judge a measured pair, or <see langword="null"/> for the shipped ones, as in the app.
    /// </summary>
    internal Func<ComparedCopies, CopyIdentity, CopyIdentity, bool, CopyVerification>? Judge { get; init; }

    /// <summary>
    /// The evidence that may confirm a copy nobody chose: for the verdict, and once more when such a copy takes the file.
    /// </summary>
    internal CopyCalibration Calibration { get; init; } = CopyCalibration.Shipped;

    /// <summary>
    /// Decodes a copy for its quality and keeps what its comparison needs, within a bound of memory.
    /// </summary>
    /// <param name="path">
    /// The copy.
    /// </param>
    /// <param name="sha">
    /// The digest of its bytes, by which the comparison finds it.
    /// </param>
    /// <param name="chosen">
    /// Whether the owner chose the copy: its comparison needs less then.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The measurements, or <see langword="null"/> when the analyzer keeps nothing and the file is to be measured by itself.
    /// </returns>
    internal AudioMeasurements? Measure(string path, string sha, bool chosen, CancellationToken token)
    {
        if (analyzer.Decode(path, Needed(chosen), token) is not { } decoded)
            return null;
        Forget(sha);
        lock (_kept)
        {
            _kept.Add((sha, decoded));
            while (_kept.Sum(row => row.Copy.Bytes) > MostKeptBytes)
            {
                _kept[0].Copy.Dispose();
                _kept.RemoveAt(0);
            }
        }

        return decoded.Measurements;
    }

    /// <summary>
    /// Frees the decoded copies whose comparison did not come.
    /// </summary>
    /// <param name="sha">
    /// The digest of the copy, or <see langword="null"/> for all of them.
    /// </param>
    internal void Forget(string? sha = null)
    {
        lock (_kept)
        {
            foreach (var row in _kept.Where(row => sha is null || row.Sha == sha)) row.Copy.Dispose();
            _kept.RemoveAll(row => sha is null || row.Sha == sha);
        }
    }

    private DecodedCopy? Take(string? sha, CopyComparison comparison)
    {
        lock (_kept)
        {
            var index = _kept.FindIndex(row => row.Sha == sha);
            if (index < 0) return null;
            var copy = _kept[index].Copy;
            _kept.RemoveAt(index);
            if (copy.Comparison >= comparison) return copy;
            copy.Dispose();
            return null;
        }
    }

    private static CopyComparison Needed(bool chosen) => chosen ? CopyComparison.Alignment : CopyComparison.WholeTrack;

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
    /// <param name="candidateSha">
    /// The digest of the copy, when it may have been decoded by <see cref="Measure"/>.
    /// </param>
    /// <returns>
    /// The decision with the measurements.
    /// </returns>
    public async Task<CopyVerificationResult> VerifyAsync(string currentPath, string candidatePath,
        CopyIdentity current, CopyIdentity candidate, bool youtubeCounterpart = false,
        CancellationToken token = default, bool chosen = false, string? candidateSha = null)
    {
        await _worker.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var comparison = Needed(chosen);
            using var decoded = Take(candidateSha, comparison);
            while (true)
            {
                try
                {
                    var pair = await CompareAsync(comparison, decoded).ConfigureAwait(false);
                    var verdict = Judge?.Invoke(pair, current, candidate, youtubeCounterpart)
                        ?? CopyVerdict.Verdict(pair, current, candidate, youtubeCounterpart, Calibration);
                    // The fingerprint compares in steps of an eighth of a second: a recording cut between two steps loses its edges and some of
                    // its middle there. The whole track at its exact offset tells before the owner is asked.
                    var otherCut = chosen && verdict is { Decision: CopyDecision.DifferentRecording, Reason: CopyReason.Sound }
                        && pair.Alignment.WindowsAgree;
                    if (otherCut && pair.Alignment.Whole is null)
                        pair = await CompareAsync(CopyComparison.WholeTrack, null).ConfigureAwait(false);
                    return new(otherCut || chosen && verdict.Decision == CopyDecision.NeedsReview
                        ? CopyVerdict.Verdict(pair, current, candidate, youtubeCounterpart, Calibration, chosen) : verdict, pair);
                }
                catch (CopyTooLongException)
                {
                    return new(new(CopyDecision.NeedsReview, CopyReason.Inconclusive), null);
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

        Task<ComparedCopies> CompareAsync(CopyComparison kind, DecodedCopy? kept) => Task.Run(() =>
        {
            Checkpoint();
            return analyzer.Compare(currentPath, candidatePath, kind, kept, Checkpoint, token);
        }, token);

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
                { WindowsContradict: true } => OpeningComparison.ClearlyDifferent,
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
