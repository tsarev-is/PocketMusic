using System.Diagnostics;
using PocketMusic.Core.Acquisition;

namespace PocketMusic.Tests.Acquisition;

public class LinkFormatTests
{
    [Test]
    public void ResumeStillUsesTheCodecAndBitrateProfile()
    {
        var job = new DownloadJob { Kind = DownloadKind.Track, FormatId = "328" };
        var args = YtDlpProtocol.Arguments(new(job, [job]), "/staging").ToList();
        var selector = args[args.IndexOf("-f") + 1];
        Assert.That(selector, Does.StartWith("bestaudio[acodec=mp3][abr>=320]/"));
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
}
