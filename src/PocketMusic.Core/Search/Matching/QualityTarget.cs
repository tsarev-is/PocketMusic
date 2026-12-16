using System.Globalization;
using PocketMusic.Core.Resources;

namespace PocketMusic.Core.Search.Matching;

/// <summary>
/// What is known about the quality of a file or of a copy: what a source declares before the download, or what the analysis of the file
/// measured after it.
/// </summary>
/// <param name="Codec">
/// The codec: <c>mp3</c>, <c>aac</c>, <c>opus</c>, <c>flac</c>, <c>alac</c>, <c>wav</c>, <c>vorbis</c> or another name.
/// </param>
/// <param name="Kbps">
/// The effective bitrate in kbit/s, or <see langword="null"/> while it is not measured.
/// </param>
public sealed record QualityFacts(string Codec, double? Kbps)
{
    /// <summary>
    /// Where the facts come from: the analysis of the file, the declaration of a source, or nothing yet (the file waits for its analysis).
    /// </summary>
    public QualityEvidence Evidence { get; init; } = QualityEvidence.Measured;

    /// <summary>
    /// Whether the file is MP3 V0 with the header of the encoder, or a copy its source names V0.
    /// </summary>
    public bool V0 { get; init; }

    /// <summary>
    /// Whether the declared bitrate is only what the source gives as a rule (YouTube Music names no format: «Opus 160»), not a fact of this
    /// copy as the files of a peer or the probe of a stream tell it.
    /// </summary>
    public bool Nominal { get; init; }

    /// <summary>
    /// Whether the analysis confirmed that a lossless file was made from a lossy one.
    /// </summary>
    public bool TranscodeConfirmed { get; init; }

    /// <summary>
    /// Whether the file is the sound of a video clip (not the album track).
    /// </summary>
    public bool FromClip { get; init; }

    /// <summary>
    /// Whether the copy is the album track linked to the clip of the current file.
    /// </summary>
    public bool LinkedAlbumTrack { get; init; }

    /// <summary>
    /// The officiality of the copy, which only settles ties between candidates with one outcome.
    /// </summary>
    public double Officiality { get; init; }

    /// <summary>
    /// The size of the copy in bytes, when known.
    /// </summary>
    public long? SizeBytes { get; init; }

    /// <summary>
    /// The codec in a canonical spelling.
    /// </summary>
    public string CanonicalCodec => Codec.Trim().ToLowerInvariant() switch
    {
        "m4a" or "mp4a" or "mp4a.40.2" or "aac" => "aac",
        "alac" or "wav" or "aiff" or "ape" or "wv" or "wavpack" or "flac" => "lossless",
        "ogg" or "vorbis" => "vorbis",
        var other => other,
    };

    /// <summary>
    /// Whether the codec is lossless.
    /// </summary>
    public bool Lossless => CanonicalCodec == "lossless";

    /// <summary>
    /// The short caption of the quality: «MP3 320», «Opus 132», «FLAC».
    /// </summary>
    public string Caption => CanonicalCodec switch
    {
        "lossless" => Codec.Trim().ToUpperInvariant() is "LOSSLESS" ? "FLAC" : Codec.Trim().ToUpperInvariant(),
        _ when V0 => "MP3 V0",
        var codec => (codec == "opus" ? "Opus" : codec.ToUpperInvariant()) + (Kbps is { } kbps ? " " + Math.Round(kbps).ToString(CultureInfo.InvariantCulture) : ""),
    };
}

/// <summary>
/// Whether a file reaches the target of quality.
/// </summary>
public enum TargetState
{
    /// <summary>
    /// The bitrate is not measured yet: «не определено». No gain is counted and nothing is searched.
    /// </summary>
    Undetermined,

    /// <summary>
    /// The codec has no target (Vorbis and the others).
    /// </summary>
    NoTarget,

    /// <summary>
    /// Below the target.
    /// </summary>
    Below,

    /// <summary>
    /// The target is reached.
    /// </summary>
    Reached,
}

/// <summary>
/// Where the facts of quality come from.
/// </summary>
public enum QualityEvidence
{
    /// <summary>
    /// The analysis of the file measured them.
    /// </summary>
    Measured,

    /// <summary>
    /// A source declared them before the download (a candidate).
    /// </summary>
    Declared,

    /// <summary>
    /// The file has not been analysed yet: its state is «не определено», whatever its codec.
    /// </summary>
    NotAnalyzed,
}

/// <summary>
/// The one definition of the target of quality (design-study s05, 10.12.2026), by the goal the owner chose («Достаточное качество»):
/// «Обычное» is Opus from 128, MP3 and AAC from 256 kbit/s, MP3 V0, FLAC and other lossless without a confirmed transcode; «MP3 320» is
/// MP3 320 or V0, AAC 256, Opus 160 and lossless; «Без потерь» is lossless only. A value from 98 % of the threshold counts as reached. The
/// report, the manual replacement, the check in the background and the upgrades refer to this table.
/// </summary>
public static class QualityTarget
{
    /// <summary>
    /// The share of the threshold that counts as reached.
    /// </summary>
    public const double Tolerance = 0.98;

    /// <summary>
    /// Gets the threshold of a lossy codec.
    /// </summary>
    /// <param name="codec">
    /// The canonical codec.
    /// </param>
    /// <param name="goal">
    /// The goal the owner chose.
    /// </param>
    /// <returns>
    /// The bitrate in kbit/s, or <see langword="null"/> when the codec has no target. With «Без потерь» no lossy bitrate reaches the goal:
    /// the thresholds of «MP3 320» only measure how far a lossy file is from it.
    /// </returns>
    public static double? Threshold(string codec, QualityGoal goal = QualityGoal.Standard) => goal switch
    {
        QualityGoal.Standard => codec switch
        {
            "opus" => 128,
            "mp3" or "aac" => 256,
            _ => null,
        },
        _ => codec switch
        {
            "opus" => 160,
            "mp3" => 320,
            "aac" => 256,
            _ => null,
        },
    };

    /// <summary>
    /// Tells whether a file reaches the target.
    /// </summary>
    /// <param name="facts">
    /// The quality of the file.
    /// </param>
    /// <param name="goal">
    /// The goal the owner chose.
    /// </param>
    /// <returns>
    /// The state.
    /// </returns>
    public static TargetState Of(QualityFacts facts, QualityGoal goal = QualityGoal.Standard)
    {
        // Until the analysis ran nothing is known, not even of a FLAC or of a V0.
        if (facts.Evidence == QualityEvidence.NotAnalyzed)
            return TargetState.Undetermined;
        if (facts.Lossless)
            return facts.TranscodeConfirmed ? TargetState.Below : TargetState.Reached;
        var codec = facts.CanonicalCodec;
        if (Threshold(codec, goal) is not { } threshold)
            return TargetState.NoTarget;
        if (codec == "mp3" && facts.V0)
            return goal == QualityGoal.Lossless ? TargetState.Below : TargetState.Reached;
        if (facts.Kbps is not { } kbps)
            return TargetState.Undetermined;
        // What a source calls «Opus 160» by rule is a file of 100 to 160 kbps: by that name alone it is not known to reach 160. The bitrate a
        // peer or the probe of a stream tells is a fact of the copy.
        if (goal == QualityGoal.Lossless || goal == QualityGoal.High && codec == "opus" && facts is { Evidence: QualityEvidence.Declared, Nominal: true })
            return TargetState.Below;
        return kbps >= threshold * Tolerance ? TargetState.Reached : TargetState.Below;
    }

    /// <summary>
    /// Whether a source names an MP3 copy V0 in its folder or file name («[V0]», «MP3 V0»), as a peer often does.
    /// </summary>
    /// <param name="names">
    /// The names the source shows: the folder, the file, the title.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when one of them names V0.
    /// </returns>
    public static bool NamesV0(params string?[] names) =>
        names.Any(name => name is not null && System.Text.RegularExpressions.Regex.IsMatch(name, @"(?<![A-Za-z0-9])V0(?![A-Za-z0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant));

    /// <summary>
    /// The part of the declared bitrate an Opus file has at least: its bitrate follows the music.
    /// </summary>
    public const double NominalOpus = 0.6;

    private const double ClearStep = 0.1;

    /// <summary>
    /// Whether a lossy copy is better than another by more than the ear forgives, for two copies that reach the target: MP3 320, MP3 V0 and
    /// AAC 256 stand above Opus, whose files here have 125 to 160 kbps, and above MP3 256.
    /// </summary>
    /// <param name="current">
    /// The file of the library.
    /// </param>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the copy is worth the download.
    /// </returns>
    public static bool IsClearlyBetter(QualityFacts current, QualityFacts candidate) => Level(candidate) - Level(current) >= ClearStep;

    /// <summary>
    /// Whether nothing lossy is clearly better than the file.
    /// </summary>
    /// <param name="facts">
    /// The file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for MP3 320, MP3 V0, AAC 256 and a lossless file.
    /// </returns>
    public static bool IsTop(QualityFacts facts) => facts.Lossless ? !facts.TranscodeConfirmed : Level(facts) > 1 - ClearStep;

    /// <summary>
    /// How good a file sounds whatever the goal: 1 is the best a lossy file gives, a lossless file without a confirmed transcode stands
    /// above it, and an unknown bitrate is 0.
    /// </summary>
    /// <param name="facts">
    /// The quality.
    /// </param>
    /// <returns>
    /// The level.
    /// </returns>
    public static double Level(QualityFacts facts) => facts.CanonicalCodec switch
    {
        "lossless" => facts.TranscodeConfirmed ? 0 : 2,
        "mp3" when facts.V0 => 1,
        "mp3" => Math.Min(1, (facts.Kbps ?? 0) / 320),
        "aac" => Math.Min(1, (facts.Kbps ?? 0) / 256),
        "opus" => Math.Min(0.85, (facts.Kbps ?? 0) / 150),
        _ => 0,
    };

    /// <summary>
    /// Gets the share of the target a lossy file has, to compare two files below it.
    /// </summary>
    /// <param name="facts">
    /// The quality.
    /// </param>
    /// <param name="goal">
    /// The goal the owner chose.
    /// </param>
    /// <returns>
    /// The bitrate divided by the threshold of its codec; 0 when it is not known.
    /// </returns>
    public static double Share(QualityFacts facts, QualityGoal goal = QualityGoal.Standard) =>
        Threshold(facts.CanonicalCodec, goal) is { } threshold && facts.Kbps is { } kbps ? kbps / threshold : 0;
}

/// <summary>
/// The outcome of the decision about a replacement.
/// </summary>
public enum ReplacementOutcome
{
    /// <summary>
    /// «нет выигрыша».
    /// </summary>
    NoGain = 0,

    /// <summary>
    /// «ничья»: both reach the target.
    /// </summary>
    Tie = 1,

    /// <summary>
    /// «только вручную»: a gain below the target, or a lossless candidate.
    /// </summary>
    ManualOnly = 2,

    /// <summary>
    /// «выигрыш»: the file is below the target and the lossy candidate reaches it.
    /// </summary>
    Gain = 3,

    /// <summary>
    /// «исправление источника»: the file is the sound of a clip and the linked album track is known.
    /// </summary>
    SourceFix = 4,
}

/// <summary>
/// One decision about a candidate.
/// </summary>
/// <param name="Outcome">
/// The outcome.
/// </param>
/// <param name="Reason">
/// What the owner reads: «качество выше: MP3 320 вместо 128», «лучше, но ниже цели», «больше места», or an empty string.
/// </param>
/// <param name="Target">
/// The state of the current file against the target.
/// </param>
public sealed record ReplacementDecision(ReplacementOutcome Outcome, string Reason, TargetState Target)
{
    /// <summary>
    /// Whether the replacement may be applied without the owner: only a gain and a fix of the source.
    /// </summary>
    public bool Automatic => Outcome is ReplacementOutcome.Gain or ReplacementOutcome.SourceFix;
}

/// <summary>
/// The verdict after the downloaded file was checked.
/// </summary>
/// <param name="Decision">
/// The decision over the measured file.
/// </param>
/// <param name="Rejected">
/// Whether the candidate is refused: its outcome is worse than the declared one.
/// </param>
/// <param name="Reason">
/// «Качество не подтвердилось» for a refused candidate, otherwise an empty string.
/// </param>
public sealed record ReplacementCheck(ReplacementDecision Decision, bool Rejected, string Reason);

/// <summary>
/// The decision about a replacement (design-study s05, 10.12.2026), apart from the order of the search: the outcome comes from the target
/// of quality; officiality only settles ties between candidates with the same outcome. Only a gain and a fix of the source apply without
/// the owner; «только вручную» is shown in the sheet «Найти копию лучше» and applied only by the owner's press.
/// </summary>
public static class Replacement
{
    /// <summary>
    /// «качество выше».
    /// </summary>
    public static string QualityHigher => CoreStrings.Replacement_QualityHigher;

    /// <summary>
    /// The reason of a gain below the target.
    /// </summary>
    public static string BelowTarget => CoreStrings.Replacement_BelowTarget;

    /// <summary>
    /// The reason of a lossless candidate.
    /// </summary>
    public static string MoreSpace => CoreStrings.Replacement_MoreSpace;

    /// <summary>
    /// The reason of a fix of the source.
    /// </summary>
    public static string AlbumInsteadOfClip => CoreStrings.Replacement_AlbumInsteadOfClip;

    /// <summary>
    /// The reason of a candidate refused after the check.
    /// </summary>
    public static string NotConfirmed => CoreStrings.Replacement_NotConfirmed;

    /// <summary>
    /// Decides about one candidate.
    /// </summary>
    /// <param name="current">
    /// The quality of the current file.
    /// </param>
    /// <param name="candidate">
    /// The quality of the candidate: declared by the source, or measured after the download.
    /// </param>
    /// <param name="goal">
    /// The goal the owner chose («Достаточное качество»).
    /// </param>
    /// <returns>
    /// The decision.
    /// </returns>
    public static ReplacementDecision Decide(QualityFacts current, QualityFacts candidate, QualityGoal goal = QualityGoal.Standard)
    {
        var state = QualityTarget.Of(current, goal);
        // Before the analysis of the current file nothing is weighed and nothing is asked: not even the album track of a clip.
        if (state is TargetState.Undetermined)
            return new(ReplacementOutcome.NoGain, "", state);
        var offered = QualityTarget.Of(candidate, goal);
        // A FLAC takes more space: it is offered by hand, whatever the current file and its source, unless the owner wants lossless files.
        if (candidate.Lossless)
        {
            if (offered != TargetState.Reached || current.Lossless && state == TargetState.Reached)
                return new(ReplacementOutcome.NoGain, "", state);
            var reason = current.FromClip && candidate.LinkedAlbumTrack ? AlbumInsteadOfClip + ", " + MoreSpace
                : QualityTarget.IsTop(current) || current.Lossless ? MoreSpace : Better(current, candidate) + ", " + MoreSpace;
            return new(goal == QualityGoal.Lossless && state == TargetState.Below ? ReplacementOutcome.Gain : ReplacementOutcome.ManualOnly, reason, state);
        }

        // The sound of a clip gives way to the linked album track at any bitrate.
        if (current.FromClip && candidate.LinkedAlbumTrack)
            return new(ReplacementOutcome.SourceFix, AlbumInsteadOfClip, state);
        if (offered is TargetState.Undetermined or TargetState.NoTarget)
            return new(ReplacementOutcome.NoGain, "", state);
        if (state == TargetState.Reached)
        {
            // Two files that reach the target are a tie, unless one is clearly better: MP3 320 next to Opus 130. It is offered by hand, a
            // file that sounds well is never replaced by itself.
            return offered != TargetState.Reached || current.Lossless ? new(ReplacementOutcome.NoGain, "", state)
                : QualityTarget.IsClearlyBetter(current, candidate)
                    ? new(ReplacementOutcome.ManualOnly, Better(current, candidate), state)
                    : new(ReplacementOutcome.Tie, "", state);
        }

        // What a source calls «Opus 160» by its rule alone is a file of 100 to 160 kbps: the name does not promise more than the file has. A
        // bitrate the source tells of this very copy is weighed as it is.
        if (current.CanonicalCodec == "opus" && candidate.CanonicalCodec == "opus" && candidate is { Evidence: QualityEvidence.Declared, Nominal: true }
            && current.Kbps >= candidate.Kbps * QualityTarget.NominalOpus)
            return new(ReplacementOutcome.NoGain, "", state);

        if (offered == TargetState.Reached)
        {
            // A file without a target (Vorbis) is not known to be below it: a candidate that reaches the target is offered, not applied.
            return state == TargetState.NoTarget
                ? new(ReplacementOutcome.ManualOnly, QualityHigher, state)
                : new(ReplacementOutcome.Gain, Better(current, candidate), state);
        }

        return state == TargetState.Below && QualityTarget.Share(candidate, goal) > QualityTarget.Share(current, goal)
            ? new(ReplacementOutcome.ManualOnly, BelowTarget, state)
            : new(ReplacementOutcome.NoGain, "", state);
    }

    /// <summary>
    /// Orders candidates for one file: the outcome first, then officiality, which only settles ties.
    /// </summary>
    /// <param name="current">
    /// The quality of the current file.
    /// </param>
    /// <param name="candidates">
    /// The candidates.
    /// </param>
    /// <param name="goal">
    /// The goal the owner chose.
    /// </param>
    /// <returns>
    /// The candidates with their decisions, the best first.
    /// </returns>
    public static IReadOnlyList<(QualityFacts Candidate, ReplacementDecision Decision)> Rank(QualityFacts current, IEnumerable<QualityFacts> candidates,
        QualityGoal goal = QualityGoal.Standard) =>
        candidates.Select(c => (Candidate: c, Decision: Decide(current, c, goal)))
            .OrderByDescending(x => x.Decision.Outcome)
            .ThenByDescending(x => x.Candidate.Officiality)
            .ToList();

    /// <summary>
    /// Decides again over the downloaded file: a candidate whose outcome became worse than the declared one is refused with
    /// «Качество не подтвердилось» and does not go to «Нужна проверка».
    /// </summary>
    /// <param name="current">
    /// The quality of the current file.
    /// </param>
    /// <param name="declared">
    /// The quality the source declared.
    /// </param>
    /// <param name="measured">
    /// The quality the analysis measured in the downloaded file.
    /// </param>
    /// <param name="goal">
    /// The goal the owner chose.
    /// </param>
    /// <returns>
    /// The verdict.
    /// </returns>
    public static ReplacementCheck Confirm(QualityFacts current, QualityFacts declared, QualityFacts measured, QualityGoal goal = QualityGoal.Standard)
    {
        var before = Decide(current, declared, goal);
        var after = Decide(current, measured with { LinkedAlbumTrack = declared.LinkedAlbumTrack, Officiality = declared.Officiality }, goal);
        var rejected = after.Outcome < before.Outcome;
        return new(after, rejected, rejected ? NotConfirmed : "");
    }

    // «качество выше: MP3 320 вместо Opus 130».
    private static string Better(QualityFacts current, QualityFacts candidate) =>
        CoreText.Format(CoreStrings.Replacement_Gain, QualityHigher, candidate.Caption, Bitrate(current, candidate));

    // «MP3 320 вместо 128» within one codec; across codecs the current one is named: «Opus 160 вместо MP3 128», not «вместо 128».
    private static string Bitrate(QualityFacts facts, QualityFacts candidate) =>
        facts.Kbps is { } kbps && facts.CanonicalCodec == candidate.CanonicalCodec
            ? Math.Round(kbps).ToString(CultureInfo.InvariantCulture) : facts.Caption;
}
