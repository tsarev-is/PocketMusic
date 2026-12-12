using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// The measurement of the sound analysis: the line it writes and what it leaves behind.
/// </summary>
public sealed class SoundMeasureTests
{
    private SoundRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await SoundRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private static MeasuredSound Track(string format, double decode, double frontEnd, double model, double? write, double? cosine = null) => new(format,
        new(TimeSpan.FromMilliseconds(decode), TimeSpan.FromMilliseconds(frontEnd), TimeSpan.FromMilliseconds(model), write is { } saved ? TimeSpan.FromMilliseconds(saved) : null), cosine);

    [Test]
    public void TheLineHasBothPercentilesOfEveryStage()
    {
        // 200 tracks: the nearest rank of 0,5 is the 100th, of 0,95 the 190th.
        var tracks = Enumerable.Range(1, 200).Reverse().Select(i => Track("mp3/mp3", i * 10, i, 500, 2)).ToList();

        Assert.That(SoundMeasure.Format(tracks, 3, SoundMeasureMode.Windows, "done")[0], Is.EqualTo(
            "Sound analysis, windows: tracks=200 failed=3 fallback=0 end=done, ms: decode p50=1000 p95=1900; frontend p50=100 p95=190; model p50=500 p95=500; write p50=2 p95=2; total p50=1602 p95=2592"));
        Assert.That(SoundMeasure.Format([], 0, SoundMeasureMode.Whole, "no_model"), Is.EqualTo(new[] { "Sound analysis, whole files: tracks=0 failed=0 fallback=0 end=no_model" }));
    }

    [Test]
    public void EachFormatHasALineAndAComparisonNamesTheLeastLikeTrack()
    {
        var lines = SoundMeasure.Format([Track("mp3/mp3", 10, 1, 1, 1, 0.9991), Track("flac/flac", 20, 1, 1, 1, 0.99501), Track("mp3/mp3", 30, 1, 1, 1, 0.9999)], 0,
            SoundMeasureMode.Compare, "done");

        Assert.That(lines, Has.Count.EqualTo(3));
        Assert.That(lines[0], Does.StartWith("Sound analysis, windows: tracks=3 ").And.EndsWith("; compared=3 lowest cosine=0.9950"));
        Assert.That(lines[1], Does.StartWith("Sound analysis, flac/flac: tracks=1 fallback=0, ms: decode p50=20 p95=20; ").And.EndsWith("; compared=1 lowest cosine=0.9950"));
        Assert.That(lines[2], Does.StartWith("Sound analysis, mp3/mp3: tracks=2 fallback=0, ms: decode p50=10 p95=30; ").And.EndsWith("; compared=2 lowest cosine=0.9991"));
    }

    private Microsoft.Extensions.Logging.ILogger<SoundMeasure> Log => _rig.Library.Log.For<SoundMeasure>();

    private async Task AddAsync(int count)
    {
        for (var i = 1; i <= count; i++) await _rig.AddAsync(i, analyzed: true);
        await _rig.Library.Writer.ExecuteAsync(c => Core.Library.Data.Sql.Execute(c, "UPDATE file_analysis SET fp_duration_ms = 225000"));
    }

    [Test]
    public async Task TheTracksAreTimedAndTheLogNamesNoneOfThem()
    {
        await AddAsync(5);
        _rig.FrontEnd = TimeSpan.FromMilliseconds(300);
        _rig.WhileDecoding = _ => _rig.Library.Time.Advance(TimeSpan.FromMilliseconds(1300));
        _rig.Answer = (path, _) =>
        {
            if (path.EndsWith("4.mp3", StringComparison.Ordinal)) throw new InvalidOperationException(path);
            _rig.Library.Time.Advance(TimeSpan.FromMilliseconds(400));
            return SoundRig.Describe(path);
        };

        var lines = await _rig.Measure(Log).RunAsync(200, SoundMeasureMode.Windows, default);

        Assert.That(lines[0], Does.StartWith("Sound analysis, windows: tracks=4 failed=1 fallback=0 end=done, ms: decode p50=1000 p95=1000; frontend p50=300 p95=300; model p50=400 p95=400; write p50="));
        Assert.That(_rig.Windows, Has.Count.EqualTo(5).And.None.Null);
        var log = string.Join("\n", _rig.Library.Log.Entries.Select(e => e.Message));
        Assert.That(log, Does.Contain(lines[0]).And.Contain(lines[1]));
        Assert.That(log, Does.Not.Contain(".mp3").And.Not.Contain(_rig.Library.Root).And.Not.Contain("Song"));
    }

    [Test]
    public async Task AWholePassIsMeasuredWithoutTouchingTheLoudnessAndTheQueueGoesOn()
    {
        await AddAsync(3);

        var lines = await _rig.Measure(Log).RunAsync(2, SoundMeasureMode.Whole, default);

        Assert.That(lines[0], Does.StartWith("Sound analysis, whole files: tracks=2 failed=0 fallback=0 end=done"));
        Assert.That(_rig.Decoded.Select(d => d.Measurements), Is.EqualTo(new[] { SoundMeasurements.Full, SoundMeasurements.Full }));
        Assert.That(await _rig.Store.ProgressAsync(_rig.Spec.Id), Is.EqualTo((2L, 3L)), "what was heard is kept");
        await _rig.Sound.RunAsync(default);
        Assert.That(await _rig.Store.ProgressAsync(_rig.Spec.Id), Is.EqualTo((3L, 3L)));
    }

    [Test]
    public async Task AComparisonDecodesEveryTrackInWindowsAndWhole()
    {
        await AddAsync(1);

        var lines = await _rig.Measure(Log).RunAsync(5, SoundMeasureMode.Compare, default);

        Assert.That(_rig.Windows.Select(w => w is not null), Is.EqualTo(new[] { true, false }));
        Assert.That(lines[0], Does.EndWith("compared=1 lowest cosine=1.0000"));
    }

    private async Task<float[]> VectorAsync() => (await _rig.Store.ReadVectorsAsync(_rig.Spec.Id)).Vectors.Values.Single();

    [TestCase(true, TestName = "ADecoderThatReadsTheFileWholeIsNoComparison")]
    [TestCase(false, TestName = "ATrackWithoutGapsBetweenTheWindowsIsNoComparison")]
    public async Task AWholeDecodeInPlaceOfTheWindowsIsCountedAndNotCompared(bool fallsBack)
    {
        await AddAsync(1);
        _rig.FallsBack = fallsBack;
        if (!fallsBack) await _rig.Library.Writer.ExecuteAsync(c => Core.Library.Data.Sql.Execute(c, "UPDATE file_analysis SET fp_duration_ms = 1500"));

        var lines = await _rig.Measure(Log).RunAsync(5, SoundMeasureMode.Compare, default);

        Assert.That(_rig.Windows.Single() is null, Is.EqualTo(!fallsBack), "what the decoder was asked for; nothing is decoded a second time");
        Assert.That(lines[0], Does.StartWith("Sound analysis, windows: tracks=1 failed=0 fallback=1 end=done").And.Not.Contain("cosine"));
        Assert.That(lines[1], Does.Contain("fallback=1"));
        Assert.That((await _rig.Measure(Log).RunAsync(5, SoundMeasureMode.Whole, default))[0], Does.Contain("fallback=0"), "there the whole file is what is measured");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AVectorThatFailsTheComparisonDoesNotReplaceTheStoredOne(bool referenceBreaks)
    {
        await AddAsync(1);
        await _rig.Sound.RunAsync(default);
        var before = await VectorAsync();
        _rig.Windows.Clear();
        if (referenceBreaks) _rig.BeforeDecode = _ => { if (_rig.Windows.Count == 2) throw new IOException(); };
        _rig.Answer = (path, _) => SoundRig.Describe(path) with { Vector = _rig.Windows.Count == 1 ? [0, 0, 1, 0] : [1, 0, 0, 0] };

        var lines = await _rig.Measure(Log).RunAsync(1, SoundMeasureMode.Compare, default);

        Assert.That(lines[0], referenceBreaks ? Does.EndWith("tracks=0 failed=1 fallback=0 end=done") : Does.Contain("; write -; ").And.EndWith("compared=1 lowest cosine=0.0000"));
        Assert.That(await VectorAsync(), Is.EqualTo(before));
        Assert.That((_rig.State(1), _rig.Value<long>(1, "attempts")), Is.EqualTo((SoundState.Done, 0L)));
    }

    [Test]
    public async Task ATrackThatKeepsEndingTheProcessIsNotTaken()
    {
        await AddAsync(2);
        await _rig.Sound.RunAsync(default);
        _rig.Decoded.Clear();
        var jobs = await _rig.Store.SampleAsync(2);
        var bad = jobs.Single(j => j.Job.Path.EndsWith("1.mp3", StringComparison.Ordinal)).Job;
        for (var i = 0; i < 3; i++) await _rig.Store.BeginAsync(_rig.Spec.Id, bad);

        var lines = await _rig.Measure(Log).RunAsync(2, SoundMeasureMode.Windows, default);

        Assert.That(lines[0], Does.StartWith("Sound analysis, windows: tracks=1 failed=1 "));
        Assert.That(_rig.Decoded.Select(d => d.File), Is.EqualTo(new[] { "2.mp3" }));
        Assert.That(_rig.State(1), Is.EqualTo(SoundState.Done), "its description stays");
    }

    [Test]
    public async Task WithoutAModelOrOnAHotPhoneTheLineSaysSo()
    {
        await AddAsync(2);
        _rig.Device.Hot = true;
        Assert.That((await _rig.Measure(Log).RunAsync(2, SoundMeasureMode.Windows, default)).Single(), Does.EndWith("tracks=0 failed=0 fallback=0 end=hot"));
        await _rig.Installer.DeleteAsync();
        Assert.That((await _rig.Measure(Log).RunAsync(2, SoundMeasureMode.Windows, default)).Single(), Does.EndWith("tracks=0 failed=0 fallback=0 end=no_model"));
        Assert.That(_rig.Decoded, Is.Empty);
    }
}
