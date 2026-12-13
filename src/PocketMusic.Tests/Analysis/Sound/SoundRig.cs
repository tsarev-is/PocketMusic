using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// The analysis of a temporary library with a model that answers from the path of a file: the decoder and the runtime are fakes, the queue, the
/// storage and the installer are those of the app.
/// </summary>
internal sealed class SoundRig : IAsyncDisposable, ISoundDecoder, IEmbeddingModel
{
    private SoundRig(TempLibrary library, ModelServer server)
    {
        Library = library;
        Server = server;
        Spec = server.Spec;
        Installer = server.Installer();
        Analysis = new(library.Writer, library.Time, library.Events);
        Store = new(library.Writer, library.Time, library.Events);
        Preferences = new(new MemorySettings());
        Plain.Measure = _ => AnalysisWorkTests.Measure();
        Restart();
        library.Events.SoundChanged += tracks => Announced.AddRange(tracks);
    }

    internal static async Task<SoundRig> CreateAsync(bool installed = true, string model = "test-1", TempLibrary? library = null)
    {
        library ??= await TempLibrary.CreateAsync();
        var rig = new SoundRig(library, new ModelServer(library, model));
        if (installed) await rig.Installer.DownloadAsync();
        return rig;
    }

    internal TempLibrary Library { get; }
    internal ModelServer Server { get; }
    internal SoundModelInstaller Installer { get; }
    internal AnalysisStore Analysis { get; }
    internal SoundStore Store { get; }
    internal AnalysisPreferences Preferences { get; }
    internal AnalysisWorkTests.Device Device { get; } = new() { CanRead = true, Charging = true };
    internal AnalysisWorkTests.Decoder Plain { get; } = new();
    internal AnalysisWork Work { get; private set; } = null!;
    internal SoundWork Sound { get; private set; } = null!;
    internal AnalysisJobQueue Queue { get; private set; } = null!;

    /// <summary>
    /// The decoded files: the name and the measurements requested in the same pass.
    /// </summary>
    internal List<(string File, SoundMeasurements Measurements)> Decoded { get; } = [];

    /// <summary>
    /// The parts asked for with each decoded file; <see langword="null"/> for a whole one.
    /// </summary>
    internal List<SoundWindows?> Windows { get; } = [];

    internal List<long> Announced { get; } = [];
    internal int Opened { get; private set; }
    internal int Closed { get; private set; }
    internal TimeSpan FrontEnd { get; set; }

    /// <summary>
    /// The decoder cannot read files in parts.
    /// </summary>
    internal bool FallsBack { get; set; }

    internal bool CannotOpen { get; set; }
    internal Action<string>? BeforeDecode { get; set; }
    internal Action<CancellationToken>? WhileDecoding { get; set; }
    internal Func<string, CancellationToken, SoundDescription?> Answer { get; set; } = (path, _) => Describe(path);

    /// <summary>
    /// The process starts again: the same database and files, new workers.
    /// </summary>
    internal void Restart()
    {
        var sound = new SoundAnalysis(this, Installer, Store, this, NullLogger<SoundAnalysis>.Instance);
        Work = new(Analysis, Plain, Device, Preferences, Library.Time, NullLogger<AnalysisWork>.Instance, sound);
        Sound = new(sound, Store, Work, Device, Preferences, Library.Time, NullLogger<SoundWork>.Instance);
        Queue = new(Work, Analysis, null!, Device, sound: Sound);
    }

    /// <summary>
    /// A measurement on this library.
    /// </summary>
    internal SoundMeasure Measure(Microsoft.Extensions.Logging.ILogger<SoundMeasure> logger) =>
        new(new(this, Installer, Store, this, NullLogger<SoundAnalysis>.Instance), Store, Work, Device, Library.Time, logger);

    internal static SoundDescription Describe(string path, double bpm = 124)
    {
        var number = float.Parse(Path.GetFileNameWithoutExtension(path), System.Globalization.CultureInfo.InvariantCulture);
        return new([number, 1, 0, 0], 0.5, [new("Electronic---Synth-pop", 0.6), new("Electronic---Electro", 0.3)], new(0.1, 0.2, 0.3, 0.4, 0.15), 0.9, 0.8, 6.5, 5, bpm);
    }

    internal async Task<IndexOutcome> AddAsync(int number, bool imported = false, bool analyzed = false)
    {
        var facts = new FileFacts(Library.Lib(number + ".mp3"), 100, 1, SniffResult.Ok(ContainerKind.Mp3, "mp3"));
        var tags = new TagSnapshot { Title = "Song " + number, Artists = ["Artist"], TrackNumber = number };
        var item = await Library.Indexer.IndexAsync(facts, tags, null, imported ? new Provenance(ProvenanceSource.Share) : Provenance.LocalScan);
        if (analyzed) await Analysis.CompleteAsync(item.FileId, 0, AnalysisWorkTests.Measure(), AnalysisState.Done, default);
        return item;
    }

    internal T? Value<T>(int number, string column, string? model = null) => Library.Read(c => c.Scalar<T>($"""
        SELECT v.{column} FROM track_vec v JOIN track t ON t.recording_id = v.recording_id JOIN track_file tf ON tf.track_id = t.id JOIN file f ON f.id = tf.file_id
        WHERE f.path = @path AND v.model = @model
        """, ("@path", Library.Lib(number + ".mp3")), ("@model", model ?? Spec.Id)));

    internal string? State(int number, string? model = null) => Value<string>(number, "state", model);

    public SoundModelSpec Spec { get; }

    public IEmbeddingSession Open(string directory)
    {
        if (CannotOpen) throw new InvalidOperationException("The runtime does not know this model.");
        Assert.That(Spec.Files.All(f => File.Exists(Path.Combine(directory, f.Name))), Is.True);
        Opened++;
        return new Session(this);
    }

    SoundPass ISoundDecoder.Decode(string path, IReadOnlyList<SpectrogramRecipe> inputs, SoundMeasurements measure, SoundWindows? windows, CancellationToken token)
    {
        Assert.That(inputs, Is.EqualTo(Spec.Inputs));
        Decoded.Add((Path.GetFileName(path), measure));
        Windows.Add(windows);
        BeforeDecode?.Invoke(path);
        WhileDecoding?.Invoke(token);
        token.ThrowIfCancellationRequested();
        var measurements = measure == SoundMeasurements.None ? null
            : AnalysisWorkTests.Measure() with { Transition = new(9, true, 0.9, 2000, 220000, 200000) };
        return new(measurements, 225000, [new(SpectrogramRecipe.MusiCnn, path.Length, [.. path.Select(c => (float)c)])]) { FrontEnd = FrontEnd, Windowed = windows is not null && !FallsBack };
    }

    private sealed class Session(SoundRig rig) : IEmbeddingSession
    {
        public SoundDescription? Describe(IReadOnlyList<Spectrogram> inputs, CancellationToken token) =>
            rig.Answer(new string([.. inputs.Single().Data.Select(c => (char)c)]), token);

        public void Dispose() => rig.Closed++;
    }

    public async ValueTask DisposeAsync()
    {
        Installer.Dispose();
        Server.Dispose();
        await Library.DisposeAsync();
    }
}
