using System.Diagnostics;
using System.Text.Json;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;

namespace PocketMusic.Tests.Acquisition;

public class LinkFormatTests
{
    [Test]
    public void ResumeStillUsesTheCodecAndBitrateProfile()
    {
        var job = new DownloadJob { Kind = DownloadKind.Track, FormatId = "328" };
        var args = YtDlpProtocol.Arguments(new(job, [job]), "/staging").ToList();
        var selector = args[args.IndexOf("-f") + 1];
        Assert.That(selector, Does.StartWith("bestaudio[acodec=mp3][abr>=320][format_id!*=-drc]/"));
        Assert.That(selector.Split('/').All(f => f.StartsWith("bestaudio[acodec", StringComparison.Ordinal)), Is.True);
        Assert.That(selector, Does.Not.Contain("328"));
        Assert.That(args, Does.Contain("--continue").And.Contain("--progress"));
    }

    [Test]
    public async Task PackagedExtractorSelectsOnlyTheExpectedAudioFromSavedFormats()
    {
        // Use the same selector interpreter as the APK. No extractor or transport is invoked.
        var cache = RepositoryPaths.File("src", "PocketMusic.Android", "obj", "extractor");
        var zip = Directory.Exists(cache) ? Directory.GetFiles(cache, "yt-dlp-2*").SingleOrDefault() : null;
        if (zip is null) Assert.Ignore("The packaged selector is available after the Android build.");
        var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        foreach (var arg in new[]
        {
            "-c", """
            import json, sys
            sys.path.insert(0, sys.argv[1])
            from yt_dlp import YoutubeDL
            with open(sys.argv[3], encoding='utf-8') as f:
                formats = json.load(f)
            select = YoutubeDL({'quiet': True}, auto_init=False).build_format_selector(sys.argv[2])
            for case in sys.argv[4:]:
                streams = sorted((f for f in formats if f['format_id'] in case.split(',')), key=lambda f: f['abr'])
                result = list(select({'formats': streams, 'incomplete_formats': False, 'has_merged_format': False}))
                print(result[0]['format_id'] if result else '-')
            """, zip!, YtDlpProtocol.DefaultFormat, Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "links", "formats.json"),
            "flac,mp3320", "flac,opus160", "flac,opus96", "flac,mp3128", "opus160,aac128", "vorbis320,flac",
            "328,380,251,140", "video", "mp3256,mp3320", "aac256,flac", "aac128", "328,380",
        }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.That(process.ExitCode, Is.Zero, await errors);
        Assert.That((await output).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        { "mp3320", "opus160", "flac", "flac", "opus160", "flac", "251", "-", "mp3320", "aac256", "aac128", "-" }));
    }

    // The bands as a job saved them before the -drc filter existed.
    private static readonly string LegacyProfile = AudioProfile.Selector.Replace(AudioProfile.NoDrc, "", StringComparison.Ordinal);

    internal static string Formats(string name) =>
        Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "youtube-formats", name);

    /// <summary>
    /// The alternatives of a selector: split at <c>/</c> outside brackets, parentheses and quotes.
    /// </summary>
    internal static IReadOnlyList<string> Alternatives(string selector)
    {
        var result = new List<string>();
        int depth = 0, start = 0;
        char? quote = null;
        for (var i = 0; i < selector.Length; i++)
        {
            var ch = selector[i];
            if (quote is { } open) { if (ch == '\\') i++; else if (ch == open) quote = null; }
            else if (ch is '\'' or '"') quote = ch;
            else if (ch is '[' or '(') depth++;
            else if (ch is ']' or ')') depth--;
            else if (ch == '/' && depth == 0) { result.Add(selector[start..i]); start = i + 1; }
        }
        result.Add(selector[start..]);
        return result;
    }

    private static string SelectorOf(DownloadJob job)
    {
        var args = YtDlpProtocol.Arguments(new(job, [job]), "/staging").ToList();
        return args[args.IndexOf("-f") + 1];
    }

    private static IEnumerable<TestCaseData> Jobs()
    {
        yield return new TestCaseData(new DownloadJob { Kind = DownloadKind.Track, Source = "YouTubeMusic" }).SetName("{m}(default)");
        yield return new TestCaseData(new DownloadJob { Kind = DownloadKind.Track, Source = "YouTube",
            Discography = new DiscographyJob(Format: "opus", Profile: AudioProfile.Selector) }).SetName("{m}(codec)");
        yield return new TestCaseData(new DownloadJob { Kind = DownloadKind.Album, Source = "YouTubeMusic",
            Discography = new DiscographyJob(Profile: LegacyProfile) }).SetName("{m}(saved profile)");
        yield return new TestCaseData(new DownloadJob { Kind = DownloadKind.Album, Source = "YouTubeMusic",
            Discography = new DiscographyJob(Format: "aac", Profile: LegacyProfile) }).SetName("{m}(codec over a saved profile)");
        yield return new TestCaseData(new DownloadJob { Kind = DownloadKind.Track, Source = "YouTubeMusic",
            TargetRef = "pocketmusic-repair:9:" + new string('a', 64) + ":251-drc" }).SetName("{m}(repair of a -drc copy)");
    }

    [TestCaseSource(nameof(Jobs))]
    public void EveryAlternativeOfTheSelectorLeavesOutDrcFormats(DownloadJob job)
    {
        var selector = SelectorOf(job);
        var alternatives = Alternatives(selector);

        Assert.Multiple(() =>
        {
            Assert.That(alternatives, Has.Count.GreaterThan(0));
            Assert.That(alternatives, Is.All.EndsWith(AudioProfile.NoDrc));
            Assert.That(alternatives.Select(a => a.Replace(AudioProfile.NoDrc, "", StringComparison.Ordinal)), Has.None.Contains("-drc"),
                "no alternative names a -drc format");
            Assert.That(AudioProfile.WithoutDrc(selector), Is.EqualTo(selector), "the filter is added once");
        });
    }

    [Test]
    public void TheBandsAndTheCodecRetryCarryTheFilterThemselves()
    {
        Assert.That(Alternatives(AudioProfile.Selector), Is.All.EndsWith(AudioProfile.NoDrc));
        Assert.That(Alternatives(AudioProfile.ForCodec("opus", LegacyProfile)!), Is.All.EndsWith(AudioProfile.NoDrc));
        Assert.That(Alternatives(LegacyProfile), Has.None.Contains("-drc"), "the saved string of an earlier version");
        Assert.That(AudioProfile.WithoutDrc("(bestaudio/best)[ext=webm]/ bestaudio[acodec~='^(?:a/b)$']"),
            Is.EqualTo("(bestaudio/best)[ext=webm][format_id!*=-drc]/bestaudio[acodec~='^(?:a/b)$'][format_id!*=-drc]"));
    }

    [Test]
    public void TheFormatCheckPrintsTheFormatIds()
    {
        var args = YtDlpProtocol.Arguments(new(new DownloadJob(), [new DownloadJob()]), "/staging");
        Assert.That(args.Single(a => a.StartsWith("pre_process:PMCHECK", StringComparison.Ordinal)),
            Does.Contain("%(formats.:.{format_id,acodec,vcodec}|[])j"));
    }

    [TestCase("regular.json", null)]
    [TestCase("mixed.json", null)]
    [TestCase("drc-only.json", EngineError.DrcOnly)]
    [TestCase("drc-with-muxed.json", EngineError.MuxedOnly)]
    [TestCase("no-audio.json", EngineError.NoAudio)]
    public void FormatProblemReportsDrcOnlyOnlyWhenEveryAudioStreamIsDrc(string fixture, EngineError? expected)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Formats(fixture)));
        Assert.That(LinkOutput.FormatProblem(doc.RootElement), Is.EqualTo(expected));
    }

    [Test]
    public void RegularAudioInsideAVideoIsNotDrcOnly()
    {
        // -drc audio-only streams next to the regular muxed 18: regular audio exists, only inside the video.
        using var muxed = JsonDocument.Parse(File.ReadAllText(Formats("drc-with-muxed.json")));
        // A print of an earlier version without format_id never says -drc.
        using var unnamed = JsonDocument.Parse("""{"formats":[{"acodec":"opus","vcodec":"none"}]}""");
        using var drcInsideVideo = JsonDocument.Parse("""{"formats":[{"format_id":"18-drc","acodec":"mp4a.40.2","vcodec":"avc1"}]}""");
        Assert.Multiple(() =>
        {
            Assert.That(LinkOutput.FormatProblem(muxed.RootElement), Is.EqualTo(EngineError.MuxedOnly));
            Assert.That(LinkOutput.FormatProblem(unnamed.RootElement), Is.Null);
            Assert.That(LinkOutput.FormatProblem(drcInsideVideo.RootElement), Is.EqualTo(EngineError.DrcOnly),
                "every format with audio, a muxed one too, is -drc");
        });
    }

    [TestCase("mixed.json", null, "251")]
    [TestCase("mixed.json", "opus", "251")]
    [TestCase("mixed.json", "aac", "140")]
    [TestCase("regular.json", null, "251")]
    [TestCase("drc-only.json", null, "-")]
    [TestCase("drc-only.json", "opus", "-")]
    [TestCase("drc-with-muxed.json", null, "-")]
    public async Task TheExtractorTakesTheRegularStreamOfARecordedList(string fixture, string? codec, string expected)
    {
        // The selector interpreter of yt-dlp: the packaged one after the Android build, else an installed yt_dlp module.
        var cache = RepositoryPaths.File("src", "PocketMusic.Android", "obj", "extractor");
        var zip = Directory.Exists(cache) ? Directory.GetFiles(cache, "yt-dlp-2*").FirstOrDefault() : null;
        var job = new DownloadJob { Kind = DownloadKind.Track, Source = "YouTubeMusic",
            Discography = codec is null ? null : new DiscographyJob(Format: codec, Profile: LegacyProfile) };
        var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        foreach (var arg in new[]
        {
            "-c", """
            import json, sys
            if sys.argv[1]: sys.path.insert(0, sys.argv[1])
            try:
                from yt_dlp import YoutubeDL
            except ImportError:
                print('unavailable'); sys.exit(0)
            with open(sys.argv[3], encoding='utf-8') as f:
                formats = [f for f in json.load(f)['formats'] if f.get('abr') or f['vcodec'] != 'none']
            select = YoutubeDL({'quiet': True}, auto_init=False).build_format_selector(sys.argv[2])
            streams = sorted(formats, key=lambda f: f.get('abr') or 0)
            result = list(select({'formats': streams, 'incomplete_formats': False, 'has_merged_format': False}))
            print(result[0]['format_id'] if result else '-')
            """, zip ?? "", SelectorOf(job), Formats(fixture),
        }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.That(process.ExitCode, Is.Zero, await errors);
        var selected = (await output).Trim();
        if (selected == "unavailable") Assert.Ignore("No yt-dlp selector is available on this machine.");
        Assert.That(selected, Is.EqualTo(expected));
    }
}
