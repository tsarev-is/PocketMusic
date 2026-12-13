using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// The set of models pinned in this version: Discogs-EffNet with the heads of Essentia, MusiCNN with the head of arousal and valence, and the small
/// model of Beat This!. Nothing of it is in the repository or in the APK.
/// </summary>
/// <remarks>
/// The page of the models names CC BY-NC-SA 4.0, the licence file beside them is titled «NonCommercial-NoDerivatives». Until that is settled the
/// build does not offer the download (<see cref="SoundModelInstaller.MayDownload"/>).
/// </remarks>
public static class DiscogsEffNet
{
    private const string Essentia = "https://essentia.upf.edu/models/";
    private const string EssentiaLicense = "CC BY-NC-SA 4.0";

    /// <summary>
    /// The file names the runtime opens.
    /// </summary>
    internal const string Embeddings = "discogs-effnet-bsdynamic-1.onnx",
        Aggressive = "mood_aggressive-discogs-effnet-1.onnx",
        Happy = "mood_happy-discogs-effnet-1.onnx",
        Party = "mood_party-discogs-effnet-1.onnx",
        Relaxed = "mood_relaxed-discogs-effnet-1.onnx",
        Sad = "mood_sad-discogs-effnet-1.onnx",
        Danceability = "danceability-discogs-effnet-1.onnx",
        Voice = "voice_instrumental-discogs-effnet-1.onnx",
        MusiCnn = "msd-musicnn-1.onnx",
        ArousalValence = "deam-msd-musicnn-2.onnx",
        BeatThis = "beat_this_small0.onnx";

    /// <summary>
    /// The rows of a window of the embedding model (about 2 s), the step between two windows and the most windows of a track.
    /// </summary>
    internal const int PatchFrames = 128, PatchStep = 62, MostPatches = 30;

    /// <summary>
    /// The same for MusiCNN (about 3 s). A window costs ten times one of the embedding model, and ten of them give the mean of a track well. When there
    /// are more, ten windows of the embedding model are heard a second longer instead (<see cref="MoodPatches"/>).
    /// </summary>
    internal const int MoodPatchFrames = 187, MoodPatchStep = 93, MostMoodPatches = 10;

    /// <summary>
    /// The rows of a window of the tempo model (30 s, the length it was trained on) and the windows around the middle of the track. This model is the
    /// dearest of the set, and its cost grows with the square of the window: a second window doubled the time of a track and changed the tempo of
    /// 3 of the 20 tracks of the reference corpus. If the phone needs more speed, three windows of 10 s cost 40 % less.
    /// </summary>
    internal const int TempoFrames = 1500, TempoWindows = 1;

    /// <summary>
    /// The set. The version grows with any change of a file, of the recipe of the input or of the choice of the windows.
    /// </summary>
    public static SoundModelSpec Spec { get; } = new("discogs-effnet-1.linear-2", [SpectrogramRecipe.MusiCnn, SpectrogramRecipe.BeatThis], 1280,
    [
        File("feature-extractors/discogs-effnet/", Embeddings, 18_027_718, "a280825b334797cf677939db8cd5762c0392aedd0ca6415dbc1cd083f045e43c"),
        File("classification-heads/mood_aggressive/", Aggressive, 514_107, "de36550b5d1660791ad732ed6de6ebfdc3e65dcf50b928b2578ddf103dbfb400"),
        File("classification-heads/mood_happy/", Happy, 514_097, "0ca322819ef137b4b87e9866bffe7370a630e6f1165184ec106326cef6f81e06"),
        File("classification-heads/mood_party/", Party, 514_097, "c50ac2106ec2f209dd04ad48756582df0e3f3512235310d1a4a3fcc453745f04"),
        File("classification-heads/mood_relaxed/", Relaxed, 514_101, "8ba6515a1e5943a72b3b475e3a25fc7a2ff04142c3eaa6aa0716fca371efdfff"),
        File("classification-heads/mood_sad/", Sad, 514_093, "1a50d11c23181bdfdeabc7d6032a2dad829dfc19c3776d2ee57ef1724cb08805"),
        File("classification-heads/danceability/", Danceability, 514_101, "9ce9b8c44f1dd5df5ffc124e5d41d67acf254232c1b90c7e057e079ab7cead73"),
        File("classification-heads/voice_instrumental/", Voice, 514_114, "20155e4c439714b0c45c08644b73c8e12d9dccb173bd4ab9934bf1e5aee837ca"),
        File("feature-extractors/musicnn/", MusiCnn, 3_168_334, "49668ffec47e52e94b96f45930bb46a28a1368d4bdfb5c05378fa834aca616e1"),
        File("classification-heads/deam/", ArousalValence, 82_032, "2cb8f33f188d73fcb651f7c065b049959166c7852f454a59c13e66fe2c092bde"),
        new(BeatThis, new Uri("https://huggingface.co/jenila-ai/beat-this-small0-onnx/resolve/a1e1e4a99a55e167f4a7dc2df254ae404c2729ec/" + BeatThis),
            OutboundProvider.HuggingFace, 10_401_066, "1dbbac9e2410debf083d4002f2c2b12b61a42b3cde9b0f6fb27cc9e1b61e7517", "MIT"),
    ], Rows);

    /// <summary>
    /// The first rows of the windows of the embedding model.
    /// </summary>
    internal static int[] Patches(int frames) => SoundMath.Windows(frames, PatchFrames, PatchStep, MostPatches);

    /// <summary>
    /// The first rows of the windows of MusiCNN. In a long track they begin with windows of the embedding model, so that a pass over windows
    /// decodes no place of its own for them.
    /// </summary>
    internal static int[] MoodPatches(int frames)
    {
        if (frames < MoodPatchFrames) return [];
        if ((frames - MoodPatchFrames) / MoodPatchStep + 1 <= MostMoodPatches) return SoundMath.Windows(frames, MoodPatchFrames, MoodPatchStep, MostMoodPatches);
        var patches = Patches(frames);
        return [.. SoundMath.Windows(patches.Length, 1, 1, MostMoodPatches).Select(i => Math.Min(patches[i], frames - MoodPatchFrames)).Distinct()];
    }

    /// <summary>
    /// The windows of the tempo model.
    /// </summary>
    internal static (int Start, int Length)[] TempoParts(int frames) => SoundMath.Middle(frames, TempoFrames, TempoWindows);

    private static IReadOnlyList<(int Start, int Length)> Rows(SpectrogramRecipe recipe, int frames) => recipe == SpectrogramRecipe.BeatThis
        ? TempoParts(frames)
        : [.. Patches(frames).Select(start => (start, PatchFrames)), .. MoodPatches(frames).Select(start => (start, MoodPatchFrames))];

    private static SoundModelFile File(string folder, string name, long size, string sha256) =>
        new(name, new Uri(Essentia + folder + name), OutboundProvider.Essentia, size, sha256, EssentiaLicense);

    /// <summary>
    /// The styles in the order of the outputs of the model.
    /// </summary>
    internal static string[] ReadStyles()
    {
        using var stream = typeof(DiscogsEffNet).Assembly.GetManifestResourceStream("PocketMusic.Core.Analysis.Sound.discogs-styles.txt")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
