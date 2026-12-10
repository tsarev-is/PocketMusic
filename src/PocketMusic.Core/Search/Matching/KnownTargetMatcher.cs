using PocketMusic.Core.Search.Online;

namespace PocketMusic.Core.Search.Matching;

/// <summary>
/// What stage 1 decided for a known target.
/// </summary>
public enum TargetOutcome
{
    /// <summary>
    /// One recording is sure enough and clear of the others: its best copy is taken without a question.
    /// </summary>
    Accept,

    /// <summary>
    /// The owner chooses among up to three options.
    /// </summary>
    Choose,

    /// <summary>
    /// Nothing fits, or only a wrong version was found: «Нет источника».
    /// </summary>
    None,
}

/// <summary>
/// An option of a choice.
/// </summary>
/// <param name="Copy">
/// The best copy of the recording.
/// </param>
/// <param name="Identity">
/// The confidence that it is the wanted recording.
/// </param>
/// <param name="Version">
/// The version it names: a remaster is not refused, it is marked.
/// </param>
/// <param name="DurationChecked">
/// Whether the duration took part.
/// </param>
public sealed record TargetOption(NormalizedCopy Copy, double Identity, RecordingVersion Version, bool DurationChecked);

/// <summary>
/// The decision of stage 1 for a known target.
/// </summary>
/// <param name="Outcome">
/// How it ended.
/// </param>
/// <param name="Options">
/// For <see cref="TargetOutcome.Accept"/> the accepted option; for <see cref="TargetOutcome.Choose"/> up to three, the best first.
/// </param>
public sealed record TargetDecision(TargetOutcome Outcome, IReadOnlyList<TargetOption> Options);

/// <summary>
/// Stage 1 for a download of a known target (a track of an album, an item of the wishlist): copies of one recording are one candidate,
/// the best candidate is accepted from 0.85 and a gap of 0.1 to the next recording, a wrong version is excluded.
/// </summary>
public static class KnownTargetMatcher
{
    /// <summary>
    /// The identity below which a candidate is not offered at all.
    /// </summary>
    public const double ChoiceFloor = 0.5;

    /// <summary>
    /// The options a choice shows.
    /// </summary>
    public const int MaxOptions = 3;

    /// <summary>
    /// Decides.
    /// </summary>
    /// <param name="target">
    /// What is wanted.
    /// </param>
    /// <param name="copies">
    /// The copies found.
    /// </param>
    /// <returns>
    /// The decision.
    /// </returns>
    public static TargetDecision Decide(MatchQuery target, IEnumerable<NormalizedCopy> copies)
    {
        var groups = new List<List<NormalizedCopy>>();
        foreach (var copy in copies)
        {
            var group = groups.FirstOrDefault(g => RecordingClusterer.SameRecording(g[0], copy));
            if (group is null)
                groups.Add([copy]);
            else
                group.Add(copy);
        }

        var representatives = groups
            .Select(g => g.OrderBy(c => CopyRanking.Of(c.Raw), CopyRanking.Instance).First())
            .Select(c => new MatchCandidate<NormalizedCopy>(c, c.Raw.Title, c.Artists, c.Raw.DurationMs))
            .ToList();
        var decision = RecordingMatcher.Decide(target, representatives);
        var options = decision.Ranked
            .Where(s => s.Identity >= ChoiceFloor)
            .Take(MaxOptions)
            .Select(s => new TargetOption(s.Item, s.Identity, s.Version, s.DurationChecked))
            .ToList();
        if (options.Count == 0)
            return new TargetDecision(TargetOutcome.None, []);
        return decision.Kind == MatchKind.Accepted
            ? new TargetDecision(TargetOutcome.Accept, options.Take(1).ToList())
            : new TargetDecision(TargetOutcome.Choose, options);
    }
}
