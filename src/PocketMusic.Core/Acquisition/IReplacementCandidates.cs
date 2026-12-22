namespace PocketMusic.Core.Acquisition;

/// <summary>
/// What a manual replacement candidate does before the copy check.
/// </summary>
public enum CandidateGate
{
    /// <summary>
    /// The candidate goes to the replacement journal and its copy check.
    /// </summary>
    Go,

    /// <summary>
    /// «Качество не подтвердилось»: the downloaded copy does not give the gain the source declared; it is refused without a question.
    /// </summary>
    NotConfirmed,

    /// <summary>
    /// The candidate is a track of an album replaced whole: its file waits in staging for the other tracks («Ждёт остальные треки альбома»).
    /// </summary>
    Held,

    /// <summary>
    /// The process ended while the downloaded copy was measured: the copy stays in staging, nothing is refused, and only «Повторить»
    /// measures it again.
    /// </summary>
    Interrupted,
}

/// <summary>
/// The part of «Найти копию лучше» the download of a manual replacement candidate asks: the check of the quality the
/// source declared, the hold of an album's tracks, and the refusal the copy check made.
/// </summary>
public interface IReplacementCandidates
{
    /// <summary>
    /// Decides about a downloaded candidate before it goes to the copy check.
    /// </summary>
    /// <param name="job">
    /// The candidate.
    /// </param>
    /// <param name="staged">
    /// Its file in staging.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// What happens to the candidate; <see cref="CandidateGate.Held"/> takes the staged file over.
    /// </returns>
    Task<CandidateGate> BeforeSwapAsync(DownloadJob job, string staged, CancellationToken token);

    /// <summary>
    /// The copy check refused the candidate as «другая запись».
    /// </summary>
    /// <param name="job">
    /// The candidate.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the refusal is remembered.
    /// </returns>
    Task RejectedAsync(DownloadJob job, CancellationToken token);

    /// <summary>
    /// A copy the owner pressed for did not take the place of the file.
    /// </summary>
    /// <param name="job">
    /// The candidate.
    /// </param>
    /// <param name="reason">
    /// Why: it waits for the owner's answer, is another recording, or its quality was not confirmed.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the owner is told.
    /// </returns>
    Task NotReplacedAsync(DownloadJob job, DownloadReason reason, CancellationToken token);

    /// <summary>
    /// Adds to the candidate of a downloaded file what its source showed, for the copy check: the title with its version labels, the
    /// recording it names, and whether YouTube Music links it to the clip the track is the sound of.
    /// </summary>
    /// <param name="job">
    /// The candidate.
    /// </param>
    /// <param name="candidate">
    /// The candidate of its staged file.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The candidate with the facts of its source.
    /// </returns>
    Task<DataSafety.Publishing.FileSwapCandidate> DescribeAsync(DownloadJob job, DataSafety.Publishing.FileSwapCandidate candidate, CancellationToken token);
}
