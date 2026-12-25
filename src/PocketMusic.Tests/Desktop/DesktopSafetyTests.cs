using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Platform;
using PocketMusic.Desktop.Extractor;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Playback;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// What a desktop client must not lose: the files, the secrets, a library on another disk, and no program left behind.
/// </summary>
public sealed class DesktopSafetyTests
{
    private const string Disk = "uuid:1 /", System = "uuid:2 /";

    private string _folder = null!;
    private string _music = null!;
    private string? _volume;
    private FileSettings _settings = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("pm-safety-").FullName;
        _music = Directory.CreateDirectory(Path.Combine(_folder, "music")).FullName;
        _settings = new FileSettings(Path.Combine(_folder, "settings.json"));
        _volume = Disk;
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void AMoveToAnotherDisk_LeavesOnlyTheWholeFileInItsPlace()
    {
        var files = new OtherDisk(Storage());
        var (from, to) = Song("song");

        files.Move(from, to);

        Assert.That(File.ReadAllText(to), Is.EqualTo("song"));
        Assert.That(Everything(), Is.EqualTo(new[] { to }));
    }

    [Test]
    public void AFileSavedAnewDuringTheMove_IsNotDeletedWithTheOldOne()
    {
        var files = new OtherDisk(Storage());
        var (from, to) = Song("old");
        files.DuringTheCopy = () =>
        {
            File.WriteAllText(from + ".new", "new");
            File.Move(from + ".new", from, overwrite: true);
        };

        Assert.That(() => files.Move(from, to), Throws.InstanceOf<IOException>());

        Assert.That(File.ReadAllText(from), Is.EqualTo("new"));
        Assert.That(Everything(), Is.EqualTo(new[] { from }), "nothing half done stays");
    }

    [Test]
    public void AFileSavedAnewInTheLastMoment_GetsItsPlaceBack()
    {
        var files = new OtherDisk(Storage());
        var (from, to) = Song("old");
        files.BeforeTheSourceGoes = () =>
        {
            File.WriteAllText(from + ".new", "new");
            File.Move(from + ".new", from, overwrite: true);
        };

        Assert.That(() => files.Move(from, to), Throws.InstanceOf<IOException>());

        Assert.That(File.ReadAllText(from), Is.EqualTo("new"));
        Assert.That(Everything(), Is.EqualTo(new[] { from }));
    }

    [Test]
    public void AFileWrittenOnDuringTheMove_StaysWhereItIs()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Nobody can write into it there.");
        var files = new OtherDisk(Storage());
        var (from, to) = Song("old");
        files.DuringTheCopy = () => Process.Start("/bin/sh", ["-c", "printf more >> \"$1\"", "sh", from]).WaitForExit();

        Assert.That(() => files.Move(from, to), Throws.InstanceOf<IOException>());

        Assert.That(File.ReadAllText(from), Is.EqualTo("oldmore"));
        Assert.That(File.Exists(to), Is.False);
    }

    [Test]
    public void ADiskThatIsNotConnected_IsNotAnEmptyLibrary_AndNothingIsWrittenInItsPlace()
    {
        var storage = Storage();
        storage.Choose(_music);
        Assert.That(storage.HasCollectionAccess, Is.True);
        var changes = 0;
        storage.Changed += (_, _) => changes++;

        // Its mount point stays, an empty folder of the system.
        _volume = System;
        storage.Check();
        storage.Check();

        var files = new DesktopFiles(storage);
        var song = Path.Combine(_music, "Artist", "01.flac");
        Assert.Multiple(() =>
        {
            Assert.That((storage.HasCollectionAccess, storage.IsMounted, storage.FolderIsAway), Is.EqualTo((false, false, true)));
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(() => files.CreateDirectory(Path.GetDirectoryName(song)!), Throws.InstanceOf<IOException>());
            Assert.That(() => files.OpenNew(Path.Combine(_music, "a")), Throws.InstanceOf<IOException>());
            Assert.That(() => files.OpenWrite(Path.Combine(_music, "a")), Throws.InstanceOf<IOException>());
            Assert.That(Directory.EnumerateFileSystemEntries(_music), Is.Empty);
            Assert.That(() => files.CreateDirectory(Path.Combine(_folder, "own")), Throws.Nothing, "the data of the app are elsewhere");
        });

        storage.Choose(_music);
        Assert.That(storage.FolderIsAway, Is.True, "the empty place chosen once more is still not the disk");
        Assert.That(Storage().FolderIsAway, Is.True, "also after a restart");

        _volume = Disk;
        storage.Check();
        Assert.That((storage.HasCollectionAccess, changes), Is.EqualTo((true, 3)));
    }

    [Test]
    public void ACollectionOnADiskConnectedLater_IsStillACollection()
    {
        Directory.CreateDirectory(Path.Combine(_music, "Library"));
        Directory.CreateDirectory(Path.Combine(_music, ".backup"));
        Storage().Choose(_music);
        Directory.Move(_music, _music + "-away");

        var storage = Storage();
        Assert.That(storage.HasCollectionAccess, Is.False);
        Directory.Move(_music + "-away", _music);

        Assert.That(storage.HasCollectionAccess, Is.True);
        Assert.That(storage.LibraryRoot, Is.EqualTo(Path.Combine(_music, "Library")));
    }

    [Test]
    public void TheFileSystemOfAFolder_IsReadFromTheMounts()
    {
        string[] mounts =
        [
            "22 1 0:20 / /proc rw,nosuid shared:5 - proc proc rw",
            @"61 30 8:17 / /mnt/My\040Music rw,relatime shared:31 master:2 - ext4 /dev/sdb1 rw",
            "62 30 0:50 /@home /home rw - btrfs /dev/mapper/root rw,subvol=/@home",
            "63 30 0:60 / /mnt/nas rw - nfs4 nas:/music rw",
        ];
        string? Uuid(string device) => device == "/dev/sdb1" ? "abcd" : null;

        Assert.Multiple(() =>
        {
            Assert.That(FolderVolume.Find(mounts, 61, Uuid), Is.EqualTo("uuid:abcd /"));
            Assert.That(FolderVolume.Find(mounts, 62, Uuid), Is.EqualTo("device:/dev/mapper/root /@home"));
            Assert.That(FolderVolume.Find(mounts, 63, Uuid), Is.EqualTo("nfs4:nas:/music /"));
            Assert.That(FolderVolume.Find(mounts, 6, Uuid), Is.Null);
            Assert.That(FolderVolume.IsSame("uuid:1 /@", "uuid:1 /@old", () => false), Is.True, "a rolled back system");
            Assert.That(FolderVolume.IsSame("uuid:1 /@music", "uuid:1 /@", () => true), Is.False, "an empty mount point on the same disk");
        });
        if (OperatingSystem.IsLinux())
            Assert.That(FolderVolume.Of(_folder), Is.Not.Null.And.EqualTo(FolderVolume.Of(_music)));
    }

    [Test]
    public void AKeyringThatIsAway_NeitherLosesNorReplacesTheSecrets()
    {
        var keyring = new Keyring();
        var clock = new FakeTimeProvider();
        var path = Path.Combine(_folder, "secrets.bin");
        SecretStore Open() => new(path, new DesktopKeyWrapper(keyring, new KeyFile(Path.Combine(_folder, "key")), clock), NullLogger<SecretStore>.Instance);
        var reference = Open().Save("password");
        var before = File.ReadAllBytes(path);

        foreach (var failure in new Exception[] { new NoKeyPlaceException(), new CryptographicException("locked") })
        {
            keyring.Failure = failure;
            var store = Open();
            Assert.Multiple(() =>
            {
                Assert.That(store.IsUnavailable, Is.True);
                Assert.That(store.Read(reference), Is.Null);
                Assert.That(() => store.Save("other"), Throws.InstanceOf<CryptographicException>());
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
                Assert.That(File.Exists(Path.Combine(_folder, "key")), Is.False, "no second key beside the one of the keyring");
            });

            File.Delete(Path.Combine(_folder, "key.in-keyring"));
            Assert.That(() => Open().Save("other"), Throws.InstanceOf<CryptographicException>(), "also without the note where the key is");
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));

            keyring.Failure = null;
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.That(store.Read(reference), Is.EqualTo("password"), "without a restart");
        }
    }

    [Test]
    public void AKeyringThatIsGone_CanBeGivenUp()
    {
        var path = Path.Combine(_folder, "secrets.bin");
        foreach (var failure in new Exception[] { new NoKeyPlaceException(), new CryptographicException("locked") })
        {
            var keyring = new Keyring();
            SecretStore Open() => new(path, new DesktopKeyWrapper(keyring, new KeyFile(Path.Combine(_folder, "key")), new FakeTimeProvider()),
                NullLogger<SecretStore>.Instance);
            Open().Save("password");
            keyring.Failure = failure;
            var store = Open();
            Assert.That(store.IsUnavailable, Is.True);

            store.ForgetAll();

            Assert.That(store.IsUnavailable, Is.False);
            var reference = store.Save("another");
            Assert.That(Open().Read(reference), Is.EqualTo("another"), "after a restart, still without the keyring");
            Open().ForgetAll();
            File.Delete(Path.Combine(_folder, "key"));
        }
    }

    [Test]
    public void AKeyringThatIsAway_IsNotAskedForEveryLineOfTheLog()
    {
        var keyring = new Keyring();
        var path = Path.Combine(_folder, "secrets.bin");
        var key = new KeyFile(Path.Combine(_folder, "key"));
        new SecretStore(path, new DesktopKeyWrapper(keyring, key, TimeProvider.System), NullLogger<SecretStore>.Instance).Save("password");
        keyring.Failure = new CryptographicException("locked");
        keyring.Reads = 0;
        var store = new SecretStore(path, new DesktopKeyWrapper(keyring, key, new FakeTimeProvider()), NullLogger<SecretStore>.Instance);

        for (var line = 0; line < 100; line++)
            Assert.That(store.Redact("password"), Is.EqualTo("[скрыто]"));

        Assert.That(keyring.Reads, Is.EqualTo(1));
    }

    [Test]
    [CancelAfter(20_000)]
    public void AStreamThatNeverOpens_EndsWithTheLimit_AndALateAnswerIsClosed()
    {
        var answer = new TaskCompletionSource<OpenBody>();
        var late = false;
        // An opener that does not listen to its token.
        using var source = new NetworkSource((_, _) => answer.Task, seekable: true, TimeSpan.FromMilliseconds(100)) { Late = () => late = true };

        Assert.That(Task.Run(source.Open).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(), Is.False);
        Assert.That(late, Is.True);

        var body = new MemoryStream();
        answer.SetResult(new(body, null));
        Assert.That(() => body.CanRead, Is.False.After(5000, 20));
    }

    [Test]
    [CancelAfter(20_000)]
    public async Task AStreamThatIsBeingOpened_CanBeCancelled()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = false;
        using var source = new NetworkSource((_, _) =>
        {
            asked.SetResult();
            return new TaskCompletionSource<OpenBody>().Task;
        }, seekable: true, TimeSpan.FromMinutes(5)) { Late = () => late = true };
        var opening = Task.Run(source.Open);
        await asked.Task;

        source.Cancel();

        Assert.That(await opening.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That(late, Is.False, "nobody was late: the owner chose something else");
    }

    [TestCase(true)]
    [TestCase(false)]
    [CancelAfter(30_000)]
    public async Task ClosingTheApp_EndsYtDlpWithEverythingItStarted(bool listens)
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("The guard of Linux.");
        // It starts a program of its own that does not care about an interrupt, as a download with ffmpeg does.
        var program = Program($"""
            {(listens ? "" : "trap '' INT")}
            sh -c 'trap "" INT; echo $$ > child; while :; do sleep 1; done' &
            echo $$ > parent
            wait; wait
            """);
        var host = new YtDlpHost(program, Path.Combine(_folder, "extractor"), () => true, NullLogger<YtDlpHost>.Instance);
        var staging = Path.Combine(_folder, "staging");
        var run = Task.Run(() => ((IExtractorHost)host).RunAsync("", true, [], staging, _ => { }, CancellationToken.None));
        var ids = new[] { "parent", "child" }.Select(name => Written(Path.Combine(staging, name))).ToArray();
        Assert.That(ids.All(Runs), Is.True);

        host.Dispose();

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        foreach (var id in ids)
            Assert.That(() => Runs(id), Is.False.After(10_000, 50));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task YtDlpUnderTheGuard_GivesItsOutputAndItsCode_AndDoesNotWaitForWhatItLeftBehind()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("The guard of Linux.");
        var program = Program("""
            sleep 600 &
            echo "$# $4"
            echo problem >&2
            exit 7
            """);
        using var host = new YtDlpHost(program, Path.Combine(_folder, "extractor"), () => true, NullLogger<YtDlpHost>.Instance);
        var lines = new List<string>();

        var code = await ((IExtractorHost)host).RunAsync("", true, ["a b'\"$c"], Path.Combine(_folder, "staging"), line =>
        {
            lock (lines)
                lines.Add($"{line.Stream} {line.Text}");
        }, CancellationToken.None);

        Assert.That(code, Is.EqualTo(7));
        Assert.That(lines, Is.EquivalentTo(new[] { "Stdout 4 a b'\"$c", "Stderr problem" }));
    }

    [Test]
    [CancelAfter(20_000)]
    public async Task TheDownloads_StopWhileTheContainerIsBeingClosed()
    {
        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<DesktopDownloads>>(NullLogger<DesktopDownloads>.Instance);
        services.AddSingleton<DesktopDownloads>();
        services.AddSingleton<DownloadCoordinator>(_ =>
        {
            asked.Set();
            release.Wait();
            throw new InvalidOperationException("closed");
        });
        services.AddSingleton<DownloadRunner>(_ => throw new AssertionException("Not asked for at the end."));
        var container = services.BuildServiceProvider();
        var downloads = container.GetRequiredService<DesktopDownloads>();
        downloads.ScheduleLocalDownloads();
        asked.Wait();

        Assert.That(async () => await container.DisposeAsync(), Throws.Nothing);
        release.Set();

        await downloads.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(downloads.IsDownloadJobPending, Is.False);
        Assert.That(downloads.ScheduleDownloads(DownloadNetwork.Any, 0), Is.EqualTo(ScheduleResult.NotVisible), "a refusal would leave the queue to the owner");
    }

    private DesktopStorage Storage() => new(_settings, Path.Combine(_folder, "own"), NullLogger<DesktopStorage>.Instance, _ => _volume);

    private (string From, string To) Song(string text)
    {
        var from = Path.Combine(_folder, "from", "song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(from)!);
        File.WriteAllText(from, text);
        return (from, Path.Combine(_music, "song.flac"));
    }

    private IEnumerable<string> Everything() => new[] { "from", "music" }.SelectMany(name => Directory.EnumerateFileSystemEntries(Path.Combine(_folder, name)));

    private YtDlpProgram Program(string script)
    {
        var path = Path.Combine(_folder, "yt-dlp");
        File.WriteAllText(path, "#!/bin/sh\n" + script);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new(path, "2026.12.06", null);
    }

    private static int Written(string path)
    {
        var id = 0;
        Assert.That(() => File.Exists(path) && int.TryParse(File.ReadAllText(path), out id), Is.True.After(10_000, 20));
        return id;
    }

    // One that has ended and is not yet collected by its parent does nothing any more.
    private static bool Runs(int id)
    {
        try
        {
            return File.ReadAllText($"/proc/{id}/stat").Split(')')[^1].TrimStart()[0] is not ('Z' or 'X');
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// The folder with the music on a disk of its own: nothing can be renamed from elsewhere into it.
    /// </summary>
    private sealed class OtherDisk(DesktopStorage storage) : DesktopFiles(storage)
    {
        public Action? DuringTheCopy { get; set; }
        public Action? BeforeTheSourceGoes { get; set; }

        public override FileStream OpenNew(string path)
        {
            DuringTheCopy?.Invoke();
            return base.OpenNew(path);
        }

        protected override void Rename(string from, string to)
        {
            if (Path.GetDirectoryName(from) != Path.GetDirectoryName(to))
                throw new IOException("Another disk.");
            if (Path.GetFileName(Path.GetDirectoryName(from)) != "from")
            {
                base.Rename(from, to);
                return;
            }

            var (last, _) = (BeforeTheSourceGoes, BeforeTheSourceGoes = null);
            last?.Invoke();
            base.Rename(from, to);
        }
    }

    private sealed class Keyring : IKeyPlace
    {
        private byte[]? _key;

        public Exception? Failure { get; set; }
        public int Reads { get; set; }

        public byte[]? Read()
        {
            Reads++;
            return Failure is null ? _key : throw Failure;
        }

        public bool Write(byte[] key)
        {
            if (Failure is not null)
                return false;
            _key = key;
            return true;
        }

        public void Delete() => _key = null;
    }
}
