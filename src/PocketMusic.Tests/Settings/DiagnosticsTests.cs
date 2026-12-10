using System.IO.Compression;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Diagnostics;

namespace PocketMusic.Tests.Settings;

public sealed class DiagnosticsTests
{
    private static readonly DiagnosticInfo Info = new("0.2.0", 200, 7, "14", 34, "Test", "Phone", ["arm64-v8a"], null, null);

    [Test]
    public async Task ExportAlwaysRedactsSecretsAndScrubsIdentifiersOnlyWhenRequested()
    {
        var root = Directory.CreateTempSubdirectory("pm-diagnostics-");
        try
        {
            await using var provider = new FileLoggerProvider(Path.Combine(root.FullName, "logs"), TimeProvider.System);
            var logger = provider.CreateLogger("Test");
            logger.LogWarning("Authentication failed. Authorization: Bearer bearer-value\nCookie: sid=cookie-value");
            logger.LogInformation("Request {Url}", "https://example.test/a?token=token-value&part=hidden-part");
            logger.LogInformation("Request {Url}", "https://example.test/a?a=temporary-id&sig=sig-value&expire=999");
            logger.LogError("{Code} Input {Path} ({Name}, {Channel}), password {Password}", "TEST-CODE",
                "/storage/emulated/0/Music/album/My file.mp3", "My file.mp3", "Private Channel", "secret-password");
            logger.LogInformation("Fallback path '/data/data/pocketmusic/private/Other file.flac'.");
            logger.LogInformation("Fallback filename: 01 - Song Title.mp3.");
            logger.LogInformation("Copy: '{File}', album '{Album}', artist '{Artist}'.", "Recording", "Personal Album", "Personal Artist");

            var archive = new DiagnosticsArchive(provider, Path.Combine(root.FullName, "export"));
            var scrubbed = Read(await archive.BuildAsync(Info, scrub: true));
            var full = Read(await archive.BuildAsync(Info, scrub: false));
            var original = File.ReadAllText(Path.Combine(root.FullName, "logs", "pm-0.log"));
            foreach (var text in new[] { scrubbed, full, original })
            {
                Assert.That(text, Does.Contain("***").And.Contain("TEST-CODE"));
                foreach (var secret in new[] { "bearer-value", "cookie-value", "token-value", "hidden-part", "temporary-id", "sig-value", "secret-password" })
                    Assert.That(text, Does.Not.Contain(secret));
            }

            Assert.That(scrubbed, Does.Not.Contain("/storage/").And.Not.Contain("/data/").And.Not.Contain("My file.mp3")
                .And.Not.Contain("Other file.flac").And.Not.Contain("Private Channel").And.Not.Contain("01 - Song")
                .And.Not.Contain("Recording").And.Not.Contain("Personal Album").And.Not.Contain("Personal Artist"));
            Assert.That(full, Does.Contain("/storage/").And.Contain("My file.mp3").And.Contain("Private Channel")
                .And.Contain("01 - Song Title.mp3").And.Contain("Personal Album").And.Contain("Personal Artist"));
            archive.Clean();
            Assert.That(Directory.EnumerateFiles(Path.Combine(root.FullName, "export")), Is.Empty);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task ArchiveCombinesM1ScrubbingWithM2LogAndReportRedaction()
    {
        var root = Directory.CreateTempSubdirectory("pm-diagnostics-privacy-");
        try
        {
            const string credential = "stored-source-credential";
            var privacy = new DiagnosticPrivacy(text => text.Replace(credential, "[скрыто]", StringComparison.Ordinal), root.FullName);
            var logs = Path.Combine(root.FullName, "logs");
            await using var provider = new FileLoggerProvider(logs, TimeProvider.System, privacy: privacy);
            var logger = provider.CreateLogger("Test");
            logger.LogWarning("Lookup {SearchQuery}, credential {Message}", "private search terms", credential);
            logger.LogWarning("yt-dlp URL https://example.test/a?lsig=private-signature&itag=251");
            logger.LogWarning("uploader: 'Private Uploader'");
            var report = "DB-012 channel=\"Private Channel\"\n" + root.FullName + "/private-db\ncredential " + credential;

            var archive = new DiagnosticsArchive(provider, Path.Combine(root.FullName, "export"));
            var scrubbed = Read(await archive.BuildAsync(Info with { DatabaseUpdateReport = report }, scrub: true));
            var full = Read(await archive.BuildAsync(Info with { DatabaseUpdateReport = report }, scrub: false));
            var original = File.ReadAllText(Path.Combine(logs, "pm-0.log"));
            foreach (var text in new[] { scrubbed, full, original })
                Assert.That(text, Does.Contain("itag=251").And.Not.Contain("private-signature")
                    .And.Not.Contain("private search terms").And.Not.Contain(credential));
            Assert.That(full, Does.Contain("Private Uploader").And.Contain("Private Channel").And.Contain("private-db"));
            Assert.That(scrubbed, Does.Contain("DB-012").And.Not.Contain("Private Uploader")
                .And.Not.Contain("Private Channel").And.Not.Contain("private-db"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task EmptyExportContainsInfoAndRotationKeepsOnlyFourBoundedFiles()
    {
        var root = Directory.CreateTempSubdirectory("pm-diagnostics-");
        try
        {
            await using var provider = new FileLoggerProvider(Path.Combine(root.FullName, "logs"), TimeProvider.System);
            var archive = new DiagnosticsArchive(provider, Path.Combine(root.FullName, "export"));
            using (var empty = ZipFile.OpenRead(await archive.BuildAsync(Info, scrub: true)))
            {
                Assert.That(empty.Entries.Select(entry => entry.FullName), Is.EqualTo(new[] { "info.json" }));
                using var reader = new StreamReader(empty.Entries[0].Open());
                Assert.That(reader.ReadToEnd(), Does.Contain("0.2.0").And.Contain("arm64-v8a").And.Contain("\"databaseSchema\":7"));
            }

            var logger = provider.CreateLogger("Rotation");
            var payload = new string('a', 8192);
            for (var index = 0; index < 850; index++)
                logger.LogInformation("Record {Index} {Message}", index, payload);
            await provider.DisposeAsync();

            var files = new DirectoryInfo(Path.Combine(root.FullName, "logs")).GetFiles("pm-*.log");
            Assert.That(files, Has.Length.EqualTo(FileLoggerProvider.FileCount));
            Assert.That(files.Sum(file => file.Length), Is.LessThanOrEqualTo(FileLoggerProvider.FileCount * FileLoggerProvider.FileLimit));
            Assert.That(File.ReadAllText(Path.Combine(root.FullName, "logs", "pm-0.log")), Does.Contain("Record 849"));
            Assert.That(files.SelectMany(file => File.ReadLines(file.FullName)).Any(line => line.Contains("Record 0 ")), Is.False);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestCase("Monkey", false)]
    [TestCase("Keyboard", false)]
    [TestCase("KeyCount", false)]
    [TestCase("ui.keyboard_layout", false)]
    [TestCase("backup.key", true)]
    [TestCase("ApiKey", true)]
    [TestCase("api-key", true)]
    [TestCase("privatekey", true)]
    [TestCase("AccessToken", true)]
    [TestCase("AuthorizationHeader", true)]
    public void SecretNamesMatchWholeSegments(string name, bool secret)
    {
        Assert.That(LogRedactor.IsSecret(name), Is.EqualTo(secret));
    }

    [Test]
    public void ReleaseLogcatFormatterRedactsValuesAndRetainsStackFrames()
    {
        var state = new[] { new KeyValuePair<string, object?>("SigningKey", "private-key-material"),
            new KeyValuePair<string, object?>("KeyCount", 19) };
        try
        {
            throw new InvalidOperationException("unstructured-exception-data");
        }
        catch (InvalidOperationException failure)
        {
            var line = LogRedactor.ForLogcat(state, "KeyCount=19: private-key-material; Authorization: Bearer bearer-key", failure);
            Assert.That(line, Does.Contain("KeyCount=19").And.Contain("***").And.Contain("InvalidOperationException")
                .And.Contain(nameof(ReleaseLogcatFormatterRedactsValuesAndRetainsStackFrames))
                .And.Not.Contain("private-key-material").And.Not.Contain("bearer-key").And.Not.Contain("unstructured-exception-data"));
        }
    }

    [Test]
    public async Task DatabaseProblemReportSurvivesAnEmptyLogAndOnlyExpiredExportsArePruned()
    {
        var root = Directory.CreateTempSubdirectory("pm-diagnostics-report-");
        try
        {
            await using var provider = new FileLoggerProvider(Path.Combine(root.FullName, "logs"), TimeProvider.System);
            var archive = new DiagnosticsArchive(provider, Path.Combine(root.FullName, "export"));
            var report = "Database schema 6: no such table. Source: /storage/emulated/0/bad.db\nCookie: sid=unsafe-report-value";
            var recent = await archive.BuildAsync(Info with { DatabaseUpdateReport = report }, scrub: true);
            var expired = await archive.BuildAsync(Info, scrub: true);
            var now = DateTimeOffset.UtcNow;
            File.SetLastWriteTimeUtc(expired, now.AddMinutes(-31).UtcDateTime);

            var content = Read(recent);
            Assert.That(content, Does.Contain("databaseUpdateReport").And.Contain("no such table")
                .And.Not.Contain("/storage/").And.Not.Contain("unsafe-report-value"));
            archive.Clean(now.AddMinutes(-30));
            Assert.That(File.Exists(recent), Is.True);
            Assert.That(File.Exists(expired), Is.False);
        }
        finally { root.Delete(recursive: true); }
    }

    private static string Read(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        Assert.That(archive.Entries.All(entry => entry.FullName == "info.json" || entry.FullName.StartsWith("logs/pm-", StringComparison.Ordinal)), Is.True);
        return string.Join('\n', archive.Entries.Select(entry =>
        {
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        }));
    }
}
