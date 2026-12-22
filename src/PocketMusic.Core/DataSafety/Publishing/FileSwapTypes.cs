using PocketMusic.Core.Analysis;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// The source of a logical replacement. Import candidates remain available for the owner's decision.
/// </summary>
public enum FileSwapKind { Manual, Upgrade, Import, Repair }

/// <summary>
/// The version captured when a replacement candidate is selected.
/// </summary>
public sealed record FileSwapVersion(long FileId, string Sha256);

/// <summary>
/// A verified candidate in private staging. The journal owns the staged file once it accepts the request.
/// </summary>
public sealed record FileSwapCandidate(long TrackId, FileSwapVersion Expected, string StagingPath, bool NeedsReview = false)
{
    /// <summary>
    /// Trusted source facts for the installed copy.
    /// </summary>
    public CopyIdentity? CurrentIdentity { get; init; }
    /// <summary>
    /// Trusted source facts for the staged candidate.
    /// </summary>
    public CopyIdentity? CandidateIdentity { get; init; }
    /// <summary>
    /// Whether YouTube links the clip and album track.
    /// </summary>
    public bool YouTubeCounterpart { get; init; }

    /// <summary>
    /// What the copy check decided for this file of a saved review, when it compared it.
    /// </summary>
    public CopyCheck? Decision { get; init; }

    /// <summary>
    /// The download the staged file came from, when it is not the download of the whole request (a track of an album): the origin of the
    /// new file in «О треке».
    /// </summary>
    internal long? SourceJobId { get; init; }
}

/// <summary>
/// The decision of the copy check for one staged file of a replacement.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Position">
/// The number of the file in its group (1 for a single track).
/// </param>
/// <param name="Decision">
/// «та же версия», «нужна проверка» or «другая запись».
/// </param>
/// <param name="Reason">
/// Why.
/// </param>
public sealed record CopyCheck(long TrackId, int Position, CopyDecision Decision, CopyReason Reason);

/// <summary>
/// A request to replace one track or a group in the supplied album order.
/// </summary>
public sealed record FileSwapRequest(FileSwapKind Kind, IReadOnlyList<FileSwapCandidate> Candidates,
    string? Operation = null, long? GrantEpoch = null)
{
    internal long? DownloadJobId { get; init; }
    internal long? ExpectedMtime { get; init; }
    internal AudioMeasurements? RepairMeasurements { get; init; }

    /// <summary>
    /// Whether a candidate the check found to be another recording waits for the owner too, instead of leaving staging: nobody chose the
    /// copies of the nightly recheck, so the owner hears what came.
    /// </summary>
    internal bool ReviewsOtherRecording { get; init; }

    /// <summary>
    /// Whether the owner pressed for this very copy: one the check finds to be another recording waits for the owner's answer instead of
    /// going without a word.
    /// </summary>
    internal bool AsksAboutOtherRecording { get; init; }

    internal bool KeepsOtherRecording => ReviewsOtherRecording || AsksAboutOtherRecording;

    /// <summary>
    /// Whether the owner chose the copies by a press: one that sounds the same replaces the file without another question, and «Отменить»
    /// brings the file back.
    /// </summary>
    internal bool Chosen { get; init; }

    /// <summary>
    /// Whether the group goes on without the candidates it cannot take: another recording, a file that changed and, next to sure ones, a
    /// copy that needs a look. <see cref="FileSwapResult.Left"/> names them.
    /// </summary>
    internal bool LeavesOut { get; init; }
}

/// <summary>
/// A candidate a group went on without; its staged file still belongs to the caller.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Reason">
/// The code of the refusal, or <see langword="null"/> when the copy needs a look of the owner.
/// </param>
internal sealed record FileSwapLeft(long TrackId, string? Reason);

/// <summary>
/// A persisted outcome. Only the group ID is needed to undo a complete replacement.
/// </summary>
public sealed record FileSwapResult(long Id, string State, string? Reason = null, int? TrackPosition = null, bool AddedAsNew = false)
{
    /// <summary>
    /// Whether the primary file or files were switched successfully.
    /// </summary>
    public bool Switched => !AddedAsNew && State is ("switched" or "retired" or "done");

    /// <summary>
    /// Rule version used to assess the replacement, if it was compared.
    /// </summary>
    public int? VerifierVersion { get; init; }

    /// <summary>
    /// The candidates the group went on without.
    /// </summary>
    internal IReadOnlyList<FileSwapLeft> Left { get; init; } = [];
}

/// <summary>
/// A staged replacement awaiting the owner's decision.
/// </summary>
public sealed record FileSwapReview(long Id, FileSwapKind Kind, string Title, DateTimeOffset ExpiresAt,
    IReadOnlyList<FileSwapCandidate> Candidates, FileSwapResult Status)
{
    /// <summary>
    /// The download job whose candidate waits here, when the review came from a download («Ждёт проверки» in «Загрузки»).
    /// </summary>
    public long? DownloadJobId { get; init; }
}

/// <summary>
/// A previous copy with bytes in the trash directory.
/// </summary>
public sealed record TrashedFileCopy(long Id, long GroupId, long TrackId, string Title, string Artist, long Size,
    DateTimeOffset TrashedAt, bool Damaged, bool Album, FileSwapResult? TrackUndo, FileSwapResult? AlbumUndo);
