using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Fragments;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// Descriptions of the sound of synthetic tracks, as the analysis would have written them.
/// </summary>
internal static class SoundSeeds
{
    internal const string Model = "test-1";

    /// <summary>
    /// Two kinds of music far from each other: calm electronics and loud metal.
    /// </summary>
    internal static readonly float[] Calm = [1, 0, 0, 0.1f], Loud = [0, 1, 0, 0.1f];

    internal static readonly SoundMoods CalmMoods = new(0.05, 0.2, 0.1, 0.9, 0.4), LoudMoods = new(0.9, 0.2, 0.3, 0.05, 0.1);

    internal static Task HearAsync(this TasteRig rig, long track, float[] vector, SoundMoods? moods = null, double? arousal = 5, double? valence = 5, double? bpm = 120, double voice = 0.5,
        string style = "Electronic---Ambient") => rig.Library.Writer.ExecuteAsync(c => Hear(c, track, vector, moods, arousal, valence, bpm, voice, style));

    internal static Task CalmAsync(this TasteRig rig, params IEnumerable<long> tracks) => rig.Library.Writer.ExecuteAsync(c =>
    {
        foreach (var track in tracks) Hear(c, track, Calm, CalmMoods, 3, 4, 80, 0.1, "Rock---Post Rock");
    });

    internal static Task LoudAsync(this TasteRig rig, params IEnumerable<long> tracks) => rig.Library.Writer.ExecuteAsync(c =>
    {
        foreach (var track in tracks) Hear(c, track, Loud, LoudMoods, 8, 4, 160, 0.9, "Rock---Thrash");
    });

    private static void Hear(Microsoft.Data.Sqlite.SqliteConnection c, long track, float[] vector, SoundMoods? moods, double? arousal, double? valence, double? bpm, double voice, string style)
    {
        moods ??= CalmMoods;
        c.Execute(FormattableString.Invariant($$"""
            INSERT OR REPLACE INTO track_vec (recording_id, model, state, emb_f16, emb_spread, styles_topk, moods, voice, dance, arousal, valence, bpm, analyzed_at)
            SELECT recording_id, @model, 'done', @vector, 0, @styles, '{"aggressive":{{moods.Aggressive}},"happy":{{moods.Happy}},"party":{{moods.Party}},"relaxed":{{moods.Relaxed}},"sad":{{moods.Sad}}}',
                @voice, 0.5, @arousal, @valence, @bpm, 1 FROM track WHERE id = @track
            """), ("@model", Model), ("@vector", SoundMath.Pack(vector)), ("@styles", $"[[\"{style}\",0.7]]"), ("@voice", voice), ("@arousal", arousal), ("@valence", valence), ("@bpm", bpm), ("@track", track));
    }
}

/// <summary>
/// The sound model of the phone, which can be deleted.
/// </summary>
internal sealed class FakeSoundModel : ICandidateSound
{
    public string Model => SoundSeeds.Model;

    public bool IsReady { get; set; } = true;

    public bool IsHot => false;

    public void Clear()
    {
    }

    public ICandidateEar Begin() => throw new NotSupportedException("The lists hear no fragments.");
}
