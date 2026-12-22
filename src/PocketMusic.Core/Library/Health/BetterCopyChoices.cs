using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Library.Health;

/// <summary>
/// A copy a source offers for «Найти копию лучше».
/// </summary>
/// <param name="Ref">
/// What tells the candidate (for the refusals).
/// </param>
/// <param name="Source">
/// The label of the source («Soulseek», «YouTube Music»).
/// </param>
/// <param name="Quality">
/// What the source declares about the quality.
/// </param>
/// <param name="Version">
/// The version of the recording the source names («live», «remix»), or <see langword="null"/> when it names none.
/// </param>
public sealed record CopyCandidate(CandidateRef Ref, string Source, QualityFacts Quality, string? Version = null)
{
    /// <summary>
    /// The tracks of an album the copy has, «12/12», or <see langword="null"/> for the copy of one track.
    /// </summary>
    public string? Coverage { get; init; }

    /// <summary>
    /// Whether the copy of an album lacks more than a track or two: only the tracks it has are replaced.
    /// </summary>
    public bool IsPartial { get; init; }

    /// <summary>
    /// The size of what would be downloaded, when the source tells it.
    /// </summary>
    public long? SizeBytes { get; init; }

    /// <summary>
    /// The slot, the queue and the speed of the peer who has the copy.
    /// </summary>
    public Sources.PeerState? Peer { get; init; }

    /// <summary>
    /// The MusicBrainz recording the source names for the copy, passed to the copy check as a fact of the source.
    /// </summary>
    public string? RecordingMbid { get; init; }

    /// <summary>
    /// The title of the copy as the source shows it, with the version it names («(Remastered 2011)»), for the copy check.
    /// </summary>
    public string? SourceTitle { get; init; }

    /// <summary>
    /// The album of the copy as the source shows it, for the copy check.
    /// </summary>
    public string? SourceAlbum { get; init; }

    /// <summary>
    /// The place of the track on the verified edition of its album, when the copy is a track of an album whose MusicBrainz release the
    /// library knows; the copy check takes it as «то же издание» only when the copy's own tags name the same release and place.
    /// </summary>
    public EditionPlace? Edition { get; init; }
}

/// <summary>
/// A track's place on a verified edition.
/// </summary>
/// <param name="ReleaseMbid">
/// The MusicBrainz release of the edition.
/// </param>
/// <param name="Disc">
/// The disc, counting from 1.
/// </param>
/// <param name="Track">
/// The number on the disc.
/// </param>
/// <param name="Title">
/// The title in the edition's tracklist.
/// </param>
/// <param name="DurationMs">
/// The duration in the edition's tracklist, when it tells it.
/// </param>
public sealed record EditionPlace(string ReleaseMbid, int Disc, int Track, string Title, long? DurationMs);

/// <summary>
/// One row of the sheet.
/// </summary>
/// <param name="Candidate">
/// The copy.
/// </param>
/// <param name="Decision">
/// «Решение о замене» for the pair «candidate / current file».
/// </param>
public sealed record CopyChoice(CopyCandidate Candidate, ReplacementDecision Decision)
{
    /// <summary>
    /// Whether the row carries «лучше, но ниже цели».
    /// </summary>
    public bool BelowTarget => Decision is { Outcome: ReplacementOutcome.ManualOnly } decision && decision.Reason == Replacement.BelowTarget;

    /// <summary>
    /// Who refused the copy, for a row of «Отклонённые (N)».
    /// </summary>
    public RejectionReason? Refused { get; init; }
}

/// <summary>
/// What the sheet «Найти копию лучше» says above its rows.
/// </summary>
public enum BetterCopyState
{
    /// <summary>
    /// Copies with a gain, a fix of the source or «только вручную» are offered.
    /// </summary>
    Offered,

    /// <summary>
    /// «Эта копия уже звучит хорошо»: the other copies are folded under «Показать другие копии», without «лучше».
    /// </summary>
    AlreadyGood,

    /// <summary>
    /// «Лучшей копии не найдено» with «В желаемое».
    /// </summary>
    NoneBetter,
}

/// <summary>
/// The rows of «Найти копию лучше»: the candidates are weighed by «Решение о замене»,
/// a candidate of another version of the recording is dropped, and a refused candidate is folded under
/// «Отклонённые (N)» and chosen only explicitly.
/// </summary>
/// <param name="State">
/// What the sheet says.
/// </param>
/// <param name="Offered">
/// The candidates with «выигрыш», «исправление источника» or «только вручную», the best first.
/// </param>
/// <param name="Others">
/// The other candidates of the same recording (folded).
/// </param>
/// <param name="Rejected">
/// The refused candidates (folded, «Вы отклонили»).
/// </param>
public sealed record BetterCopyChoices(BetterCopyState State, IReadOnlyList<CopyChoice> Offered, IReadOnlyList<CopyChoice> Others,
    IReadOnlyList<CopyChoice> Rejected)
{
    internal BetterCopyChoices With(IReadOnlyDictionary<string, RejectionReason> reasons) => Rejected.Count == 0 ? this : this with
    {
        Rejected = [.. Rejected.Select(choice => reasons.TryGetValue(choice.Candidate.Ref.Key, out var reason) ? choice with { Refused = reason } : choice)],
    };

    /// <summary>
    /// Weighs the candidates of one track.
    /// </summary>
    /// <param name="current">
    /// The quality of the current primary file.
    /// </param>
    /// <param name="currentVersion">
    /// The version of the recording of the track («original», «live»...), or <see langword="null"/> when unknown.
    /// </param>
    /// <param name="candidates">
    /// The candidates in the order the sources answered; that order is kept among the rows that do not reach the goal, so that a late
    /// answer moves no such row. The rows that reach it come first, the smallest first, as the check in the background chooses.
    /// </param>
    /// <param name="rejected">
    /// The keys of the refused candidates (<see cref="ReplacementRejections.RejectedAsync"/>).
    /// </param>
    /// <param name="goal">
    /// «Достаточное качество» of the owner.
    /// </param>
    /// <param name="durationMs">
    /// The length of the track or the album, which turns a bitrate into bytes next to a copy whose size is known.
    /// </param>
    /// <returns>
    /// The rows.
    /// </returns>
    public static BetterCopyChoices Choose(QualityFacts current, string? currentVersion, IEnumerable<CopyCandidate> candidates, IReadOnlySet<string> rejected,
        QualityGoal goal = QualityGoal.Standard, long? durationMs = null)
    {
        var same = candidates.Where(candidate => SameVersion(currentVersion, candidate.Version)).ToList();
        var weighed = same.Select(candidate => new CopyChoice(candidate, Replacement.Decide(current, candidate.Quality, goal))).ToList();
        var refused = weighed.Where(choice => rejected.Contains(choice.Candidate.Ref.Key)).ToList();
        var open = weighed.Where(choice => !rejected.Contains(choice.Candidate.Ref.Key)).ToList();
        // A song has dozens of equal copies in Soulseek: one of a source, quality and release is enough to choose from, the smallest of them. The
        // row stays where the first of them came.
        var offered = open.Where(choice => choice.Decision.Outcome is ReplacementOutcome.Gain or ReplacementOutcome.SourceFix or ReplacementOutcome.ManualOnly)
            .GroupBy(choice => (choice.Candidate.Source, choice.Candidate.Quality.Caption, choice.Candidate.Coverage, choice.Candidate.SourceAlbum))
            .Select(equal => equal.MinBy(choice => Bytes(choice.Candidate, durationMs))!).ToList();
        // A lossless copy takes several times the space: it is offered only while no lossy copy that has as many of the tracks reaches the goal.
        if (goal != QualityGoal.Lossless)
        {
            var lossy = offered.Where(choice => !choice.Candidate.Quality.Lossless && ReachesGoal(choice.Candidate, goal)).ToList();
            offered = offered.Where(choice => !choice.Candidate.Quality.Lossless
                || !lossy.Any(other => !other.Candidate.IsPartial || choice.Candidate.IsPartial)).ToList();
        }

        var others = open.Except(offered).ToList();
        // Of the copies that reach the goal (or fix the source) a whole one, then the smallest comes first; the order of the others stays.
        offered = [.. offered.Select((choice, index) => (Choice: choice, Index: index))
            .OrderByDescending(row => Preferred(row.Choice, goal))
            .ThenBy(row => Preferred(row.Choice, goal) && row.Choice.Candidate.IsPartial)
            .ThenBy(row => Preferred(row.Choice, goal) ? (int)row.Choice.Decision.Outcome * -1 : 0)
            .ThenBy(row => Preferred(row.Choice, goal) ? Bytes(row.Choice.Candidate, durationMs) : 0)
            .ThenBy(row => row.Index)
            .Select(row => row.Choice)];
        // Next to a file nothing lossy is better than, a FLAC only takes more space: it is not offered, but stays at hand.
        if (QualityTarget.Of(current, goal) == TargetState.Reached && !offered.Any(choice => choice.Decision.Automatic)
            && (offered.Count == 0 || QualityTarget.IsTop(current)))
        {
            return new BetterCopyChoices(BetterCopyState.AlreadyGood, [], [.. offered, .. others], refused);
        }

        return offered.Count == 0
            ? new BetterCopyChoices(BetterCopyState.NoneBetter, [], others, refused)
            : new BetterCopyChoices(BetterCopyState.Offered, offered, others, refused) { DurationMs = durationMs };
    }

    /// <summary>
    /// The length the rows were weighed for, when known.
    /// </summary>
    internal long? DurationMs { get; init; }

    /// <summary>
    /// The copy the check in the background keeps of the offered ones: whole, better than what the owner refused, one that reaches the goal
    /// before one that does not, and of those the smallest (an MP3 320 before a FLAC).
    /// </summary>
    /// <param name="refused">
    /// The quality the owner answered with «Не предлагать», or <see langword="null"/>.
    /// </param>
    /// <param name="goal">
    /// «Достаточное качество» of the owner.
    /// </param>
    /// <returns>
    /// The row, or <see langword="null"/> when no copy is worth an offer.
    /// </returns>
    public CopyChoice? Best(QualityFacts? refused, QualityGoal goal) => State != BetterCopyState.Offered ? null
        : Offered.Where(choice => !choice.Candidate.IsPartial
                && (refused is null || Replacement.Decide(refused, choice.Candidate.Quality, goal).Outcome > ReplacementOutcome.Tie))
            .OrderByDescending(choice => Preferred(choice, goal))
            .ThenByDescending(choice => choice.Decision.Outcome)
            .ThenBy(choice => Bytes(choice.Candidate, DurationMs))
            .FirstOrDefault();

    private static bool ReachesGoal(CopyCandidate candidate, QualityGoal goal) => QualityTarget.Of(candidate.Quality, goal) == TargetState.Reached;

    private static bool Preferred(CopyChoice choice, QualityGoal goal) =>
        ReachesGoal(choice.Candidate, goal) || choice.Decision.Outcome == ReplacementOutcome.SourceFix;

    // The length assumed when nothing tells it: only copies of one recording are compared, so it changes no order among estimates.
    private const long AssumedMs = 240_000;

    /// <summary>
    /// What a copy takes: the bytes its source tells, or else its bitrate over the length; a lossless copy without a size takes the most.
    /// </summary>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    /// <param name="durationMs">
    /// The length of the track or the album, when known.
    /// </param>
    /// <returns>
    /// The bytes, known or estimated.
    /// </returns>
    internal static double Bytes(CopyCandidate candidate, long? durationMs) => candidate.SizeBytes ?? candidate.Quality.SizeBytes ?? candidate.Quality switch
    {
        { Lossless: true } => double.MaxValue,
        { V0: true } => 245.0 * (durationMs ?? AssumedMs) / 8,
        { Kbps: { } kbps } => kbps * (durationMs ?? AssumedMs) / 8,
        _ => double.MaxValue / 2,
    };

    /// <summary>
    /// Whether a candidate can be the recording of the track: a live, a remix or another version of the song never is.
    /// </summary>
    /// <param name="current">
    /// The version of the track.
    /// </param>
    /// <param name="candidate">
    /// The version of the candidate.
    /// </param>
    /// <returns>
    /// <see langword="false"/> when the versions are known and differ.
    /// </returns>
    internal static bool SameVersion(string? current, string? candidate) =>
        current is null or "unknown" || candidate is null or "unknown" || string.Equals(current, candidate, StringComparison.OrdinalIgnoreCase);
}
