using Microsoft.Extensions.Logging.Abstractions;
using System.Text;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Privacy;

public sealed class DiagnosticsTests
{
    private string _directory = null!;
    private string _file = null!;
    private FakeDeviceKeyWrapper _cipher = null!;
    private SecretStore _store = null!;
    private DiagnosticPrivacy _filter = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("pm-secrets-").FullName;
        _file = Path.Combine(_directory, "secrets.bin");
        _cipher = new FakeDeviceKeyWrapper();
        _store = new SecretStore(_file, _cipher, NullLogger<SecretStore>.Instance);
        _filter = new DiagnosticPrivacy(_store.Redact, "/data/user/0/com.pocketmusic/files");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void SecretSurvivesRestartButCannotBeReadWithADifferentKey()
    {
        const string token = "owner-private-source-token";
        var reference = _store.Save(token);
        Assert.That(Encoding.UTF8.GetString(File.ReadAllBytes(_file)), Does.Not.Contain(token));
        ISecretStore reopened = new SecretStore(_file, _cipher, NullLogger<SecretStore>.Instance);
        Assert.That(reopened.Read(reference), Is.EqualTo(token));
        Assert.That(reopened.GetState(reference), Is.EqualTo(SourceSignInState.Ready));
        _cipher.Delete();
        Assert.That(reopened.GetState(reference), Is.EqualTo(SourceSignInState.NeedsSignIn));
        Assert.That(reopened.Read(reference), Is.Null);
        var replacement = reopened.Save("new session");
        Assert.That(reopened.GetState(replacement), Is.EqualTo(SourceSignInState.Ready));
        reopened.Remove(replacement);
        Assert.That(reopened.Read(replacement), Is.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TransientReadFailuresRequireSignInAndMutationsPreserveTheEncryptedFile(bool storageFailure)
    {
        const string privateMessage = "private credential identifier";
        var reference = _store.Save("recoverable credential");
        var before = File.ReadAllBytes(_file);
        var failure = storageFailure ? (Exception)new IOException(privateMessage)
            : new System.Security.Cryptography.CryptographicException(privateMessage);
        using var log = new Library.TestLog();
        ISecretStore unavailable = new SecretStore(_file, new UnavailableKey(failure), log.For<SecretStore>());
        Assert.That(unavailable.Read(reference), Is.Null);
        Assert.That(unavailable.GetState(reference), Is.EqualTo(SourceSignInState.NeedsSignIn));
        Assert.That(unavailable.IsUnavailable, Is.True);
        Assert.That(log.Entries.All(e => e.Message.Contains(failure.GetType().Name) && !e.Message.Contains(privateMessage)), Is.True);
        Assert.That(() => unavailable.Save("replacement"), Throws.TypeOf(failure.GetType()));
        Assert.That(() => unavailable.Remove(reference), Throws.TypeOf(failure.GetType()));
        Assert.That(File.ReadAllBytes(_file), Is.EqualTo(before));
        Assert.That(_store.Read(reference), Is.EqualTo("recoverable credential"));
    }

    [Test]
    public void WhatTheKeyStoreLogsWhileTheSecretsAreRead_DoesNotReadThemAgain()
    {
        var reference = _store.Save("password");
        SecretStore? store = null;
        var logged = new List<string>();
        store = new SecretStore(_file, new LoggingKey(_cipher, () =>
        {
            Assert.That(logged, Has.Count.LessThan(10), "the log calls itself");
            logged.Add("");
            logged[^1] = store!.Redact("the password is asked for");
        }), NullLogger<SecretStore>.Instance);

        Assert.That(store.Redact("password"), Is.EqualTo("[скрыто]"));
        Assert.That(store.Read(reference), Is.EqualTo("password"));
        Assert.That(logged[0], Is.EqualTo("[скрыто]"));
        Assert.That(store.IsUnavailable, Is.False);
    }

    private sealed class LoggingKey(IDeviceKeyWrapper inner, Action log) : IDeviceKeyWrapper
    {
        public bool IsAvailable => inner.IsAvailable;
        public byte[] Wrap(byte[] key) => inner.Wrap(key);
        public byte[]? Unwrap(byte[] wrapped)
        {
            log();
            return inner.Unwrap(wrapped);
        }
        public void Delete() => inner.Delete();
    }

    private sealed class UnavailableKey(Exception exception) : IDeviceKeyWrapper
    {
        public bool IsAvailable => false;
        public byte[]? Unwrap(byte[] wrapped) => throw exception;
        public byte[] Wrap(byte[] key) => throw new AssertionException("A failed read must prevent writes.");
        public void Delete() => throw new AssertionException("An unreadable key must be preserved.");
    }

    [Test]
    public void BadAuthenticationTagRequiresSignInAndDoesNotCrash()
    {
        var reference = _store.Save("session");
        var bytes = File.ReadAllBytes(_file);
        bytes[^1] ^= 0xff;
        File.WriteAllBytes(_file, bytes);
        Assert.That(((ISecretStore)_store).GetState(reference), Is.EqualTo(SourceSignInState.NeedsSignIn));
    }

    [Test]
    public void LogAndEveryExportHideSecretsIncludingBeforeFirstAccountRead()
    {
        _store.Save("literal-from-keystore");
        var reopened = new SecretStore(_file, _cipher, NullLogger<SecretStore>.Instance);
        var filter = new DiagnosticPrivacy(reopened.Redact, _directory);
        Assert.That(filter.ForLog("exception: literal-from-keystore"), Is.EqualTo("exception: [скрыто]"));
        Assert.That(filter.ForExport("literal-from-keystore", false), Is.EqualTo("[скрыто]"));
    }

    [Test]
    public async Task CachedRedactionContinuesWhileAnotherCredentialIsBeingEncrypted()
    {
        using var release = new ManualResetEventSlim(false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = new BlockingKey(_cipher, started, release);
        var store = new SecretStore(_file, key, NullLogger<SecretStore>.Instance);
        store.Save("abc");
        key.Block = true;
        var save = Task.Run(() => store.Save("second credential"));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var safe = await Task.Run(() => store.Redact("credential=abc")).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(safe, Is.EqualTo("credential=[скрыто]"));
        }
        finally
        {
            release.Set();
            await save;
        }
    }

    private sealed class BlockingKey(IDeviceKeyWrapper inner, TaskCompletionSource started, ManualResetEventSlim release) : IDeviceKeyWrapper
    {
        public bool Block { get; set; }
        public bool IsAvailable => inner.IsAvailable;
        public byte[] Wrap(byte[] key)
        {
            if (Block)
            {
                started.TrySetResult();
                release.Wait();
            }
            return inner.Wrap(key);
        }
        public byte[]? Unwrap(byte[] wrapped) => inner.Unwrap(wrapped);
        public void Delete() => inner.Delete();
    }

    [TestCase("signature")]
    [TestCase("lsig")]
    [TestCase("sig")]
    [TestCase("expire")]
    [TestCase("token")]
    [TestCase("key")]
    [TestCase("X-Amz-Credential")]
    [TestCase("X-Amz-Signature")]
    public void StreamUrlOmitsSignedValuesInProcessMessages(string parameter)
    {
        var line = $"WARNING: [youtube] stream https://media.invalid/v?id=123&{parameter}=private&itag=251";
        Assert.That(_filter.ForLog(line), Does.Contain("itag=251").And.Not.Contain("private"));
    }

    [TestCase("Authorization: Bearer a b c")]
    [TestCase("Cookie: SID=123; B=abc")]
    [TestCase("Set-Cookie: session=123; HttpOnly")]
    public void FullHeaderValueIsHidden(string header) =>
        Assert.That(_filter.ForLog("HTTP 403\n" + header), Is.EqualTo("HTTP 403\n[скрыто]"));

    [Test]
    public void SearchTextNeverAppearsInFormattedDiagnostics()
    {
        const string query = "частный запрос";
        Assert.That(_filter.ForLog($"Search failed for {query}", [new("SearchQuery", query)]),
            Is.EqualTo($"Search failed for [длина: {query.Length}]"));
        Assert.That(_filter.ForLog("https://music.youtube.com/search?q=private%20words"), Does.Not.Contain("private"));
    }

    [Test]
    public void QueryAndCredentialsInJsonAreRemovedFromDiagnostics()
    {
        const string message = """{"query":"a private search", "token":"sensitive", "code":"HTTP-403"}""";
        var safe = _filter.ForLog(message);
        Assert.That(safe, Does.Contain("HTTP-403").And.Not.Contain("private").And.Not.Contain("sensitive"));
    }

    [Test]
    public void ExportPreservesOtherFieldsInStructuredDiagnosticLines()
    {
        const string message = """{"channel_name":"Private Name","authorization":"Bearer private","version":"2026.12.06","code":"ERR-23"}""";
        using var document = System.Text.Json.JsonDocument.Parse(_filter.ForExport(message));
        var entry = document.RootElement;
        Assert.That(entry.GetProperty("channel_name").GetString(), Is.EqualTo("<канал>"));
        Assert.That(entry.GetProperty("authorization").GetString(), Is.EqualTo("[скрыто]"));
        Assert.That(entry.GetProperty("code").GetString(), Is.EqualTo("ERR-23"));
        Assert.That(entry.GetProperty("version").GetString(), Is.EqualTo("2026.12.06"));
    }

    [Test]
    public void S2ProcessDiagnosticsKeepVersionAndStage()
    {
        // The stderr of a real run.
        const string version = "1676 E [debug] yt-dlp version stable@2026.12.06 from yt-dlp/yt-dlp [7912b5ffb] (zip)";
        const string stage = "4116 E [youtube] [jsc:quickjs] Solving JS challenges using quickjs";
        Assert.That(_filter.ForLog(version), Is.EqualTo(version));
        Assert.That(_filter.ForLog(stage), Is.EqualTo(stage));
    }

    [Test]
    public void GoogleVideoPlaybackUrlOmitsSessionAndSignatureFields()
    {
        // Reduced yt-dlp output from github.com/yt-dlp/yt-dlp/issues/17484. Host, IP and token values are anonymized.
        const string line = "https://edge.googlevideo.com/videoplayback?expire=123&ip=192.0.2.1&itag=140"
            + "&sparams=expire%2Cip%2Cid%2Citag&sig=test-signature&lsparams=mh%2Cmm&lsig=test-local-signature&pot=test-po-token";
        Assert.That(_filter.ForLog(line), Is.EqualTo("https://edge.googlevideo.com/videoplayback?itag=140"));
    }

    [TestCase("Failed /storage/emulated/0/Music/PocketMusic/a.mp3 reason 5", "Failed <путь> reason 5")]
    [TestCase("Failed /data/user/0/com.pocketmusic/files/Private Album/a song.mp3 errno 12", "Failed <путь> errno 12")]
    [TestCase("Failed \"Music/PocketMusic/name reason 5 private.mp3\" code 5", "Failed \"<путь>\" code 5")]
    public void ExportKeepsErrorCodesAfterPaths(string report, string expected) =>
        Assert.That(_filter.ForExport(report), Is.EqualTo(expected));

    [TestCase("")]
    [TestCase(" ")]
    [TestCase("/")]
    public void RequiresASpecificFilesDirectory(string path) =>
        Assert.That(() => new DiagnosticPrivacy(_store.Redact, path), Throws.InstanceOf<ArgumentException>());

    [Test]
    public void ExportDefaultsToRemovingPrivateDetailsAndRetainsVersionsAndCodes()
    {
        const string report = """
            PM-101 yt-dlp 2026.12.06
            Failed: "/storage/emulated/0/Music/PocketMusic/Library/Private Artist/Private Song.mp3"
            /data/user/0/com.pocketmusic/files/staging/file
            channel="Частный канал"
            """;
        var output = _filter.ForExport(report);
        Assert.That(output, Does.Contain("PM-101 yt-dlp 2026.12.06").And.Contain("<путь>").And.Contain("<канал>"));
        Assert.That(output, Does.Not.Contain("Private").And.Not.Contain("staging").And.Not.Contain("Частный"));
        Assert.That(_filter.ForExport(report, false), Is.EqualTo(report));
    }
}
