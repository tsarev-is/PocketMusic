using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the sound analysis: the page of the settings and the part of the sheet «О треке».
/// </summary>
public static class SoundTexts
{
    /// <summary>
    /// The page «Анализ звучания».
    /// </summary>
    internal static string Title => Strings.Sound_Title;
    internal static string About => Strings.Sound_About;
    internal static string Sources => Strings.Sound_Sources;
    internal static string Operation => Strings.Sound_Operation;
    internal static string Model => Strings.Sound_Model;
    internal static string Cancel => Strings.Sound_Cancel;
    internal static string Delete => Strings.Sound_Delete;
    internal static string Retry => Strings.Sound_Retry;

    /// <summary>
    /// The part «Звучание» of the sheet.
    /// </summary>
    internal static string Section => Strings.Sound_Section;
    internal static string NotAnalyzed => Strings.Sound_NotAnalyzed;
    internal static string NoModel => Strings.Sound_NoModel;
    internal static string TooShort => Strings.Sound_TooShort;
    internal static string Tempo => Strings.Sound_Tempo;
    internal static string Key => Strings.Sound_Key;
    internal static string NoTempo => Strings.Sound_NoTempo;
    internal static string NoMood => Strings.Sound_NoMood;
    internal static string Unreadable => Strings.Sound_Unreadable;
    internal static string Settings => Strings.Sound_Settings;

    /// <summary>
    /// The state of the model.
    /// </summary>
    internal static string Status(SoundModelState state, long received, long size) => state switch
    {
        SoundModelState.Downloading => Loc.Format(Strings.Sound_Downloading, TextFormat.Size(received), TextFormat.Size(size)),
        SoundModelState.Installed => Strings.Sound_Installed,
        SoundModelState.Outdated => Strings.Sound_Outdated,
        SoundModelState.Damaged => Strings.Sound_Damaged,
        SoundModelState.NoNetwork => Strings.Sound_NoNetwork,
        SoundModelState.ServerUnavailable => Strings.Sound_ServerUnavailable,
        SoundModelState.NoSpace => Loc.Format(Strings.Sound_NoSpace, TextFormat.Size(size)),
        SoundModelState.Interrupted => Strings.Sound_Interrupted,
        _ => Strings.Sound_NotInstalled,
    };

    /// <summary>
    /// The one button of the page.
    /// </summary>
    internal static string Action(SoundModelState state, long size) => state switch
    {
        SoundModelState.Downloading => Cancel,
        SoundModelState.Installed => Delete,
        SoundModelState.Outdated => Loc.Format(Strings.Sound_DownloadUpdate, TextFormat.Size(size)),
        SoundModelState.Damaged => Strings.Sound_DownloadAgain,
        SoundModelState.NoNetwork or SoundModelState.ServerUnavailable => Retry,
        SoundModelState.NoSpace => Strings.Sound_FreeSpace,
        SoundModelState.Interrupted => Strings.Sound_Continue,
        _ => Loc.Format(Strings.Sound_DownloadModel, TextFormat.Size(size)),
    };

    private static string[] Notes =>
    [
        Strings.Sound_NoteC, Strings.Sound_NoteCSharp, Strings.Sound_NoteD, Strings.Sound_NoteEFlat, Strings.Sound_NoteE, Strings.Sound_NoteF,
        Strings.Sound_NoteFSharp, Strings.Sound_NoteG, Strings.Sound_NoteAFlat, Strings.Sound_NoteA, Strings.Sound_NoteBFlat, Strings.Sound_NoteB,
    ];

    internal static string KeyName(TransitionAnalysis facts) => Loc.Format(facts.Minor ? Strings.Sound_Minor : Strings.Sound_Major, Notes[facts.Key]);

    internal static string TempoValue(double bpm) => $"{TextFormat.Number((decimal)Math.Round(bpm))} BPM";

    internal static string Progress(long done, long total) => Loc.Format(Strings.Sound_Progress, Title, TextFormat.Number(done), TextFormat.Number(total));

    /// <summary>
    /// How a track sounds in one line: «124 BPM · Энергичное · С вокалом · Synth-pop, Electro». What the models could not tell (no steady beat, no
    /// likely mood) is named, so that the line never looks unfinished.
    /// </summary>
    internal static string Describe(TrackSound sound, bool separateTempo = false)
    {
        var parts = new List<string>();
        if (sound.Bpm is not > 0) parts.Add(NoTempo);
        else if (!separateTempo) parts.Add(TempoValue(sound.Bpm.Value));
        parts.Add(Mood(sound) ?? NoMood);
        if (sound.Voice is { } voice) parts.Add(voice >= 0.5 ? Strings.Sound_WithVocals : Strings.Sound_Instrumental);
        // The surest style, and up to two more the model means as well.
        var styles = (sound.Styles ?? []).Where((style, i) => i == 0 || i < 3 && style.Score >= 0.1).Select(style => style.Name.Split("---")[^1]).ToList();
        if (styles.Count > 0) parts.Add(string.Join(", ", styles));
        return string.Join(" · ", parts);
    }

    // The surest of the five moods. When none is likely, the energy says at least whether the track is calm.
    private static string? Mood(TrackSound sound)
    {
        if (sound.Moods is { } moods)
        {
            var (label, score) = new[]
            {
                (Strings.Sound_MoodCalm, moods.Relaxed), (Strings.Sound_MoodHappy, moods.Happy), (Strings.Sound_MoodSad, moods.Sad),
                (Strings.Sound_MoodAggressive, moods.Aggressive), (Strings.Sound_MoodParty, moods.Party),
            }.MaxBy(mood => mood.Item2);
            if (score >= 0.5) return label;
        }

        return sound.Arousal switch { >= 5.5 => Strings.Sound_MoodEnergetic, <= 4.5 => Strings.Sound_MoodCalm, _ => null };
    }

    /// <summary>
    /// What the sheet says about the sound of a track.
    /// </summary>
    /// <param name="sound">
    /// What is stored.
    /// </param>
    /// <param name="hasModel">
    /// Whether the model is on the phone.
    /// </param>
    /// <param name="analysisState">
    /// The outcome of the audio analysis of the file.
    /// </param>
    /// <returns>
    /// The line, and whether the owner has to download the model first.
    /// </returns>
    internal static (string Text, bool NeedsModel) Line(TrackSound sound, bool hasModel, string? analysisState) => sound.State switch
    {
        SoundState.Done => (Describe(sound, separateTempo: true), false),
        SoundState.TooShort => (TooShort, false),
        SoundState.Failed or SoundState.Unsupported => (Unreadable, false),
        _ when analysisState is AnalysisState.Failed or AnalysisState.Unsupported => (Unreadable, false),
        _ => hasModel ? (NotAnalyzed, false) : (NoModel, true),
    };
}
