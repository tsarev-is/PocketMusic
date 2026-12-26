using System.Security.Cryptography;
using System.Text;
using Avalonia.Input;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Desktop;
using PocketMusic.Desktop.Extractor;
using PocketMusic.Desktop.Platform;
using PocketMusic.Desktop.Playback;
using PocketMusic.Desktop.Shell;

namespace PocketMusic.Tests.Desktop;

public sealed class DesktopPlatformTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("pm-desktop-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void ANetworkThatComesBack_IsSeen_AlsoWhenItsAddressComesBeforeItsRoute()
    {
        var time = new FakeTimeProvider();
        var (there, reads, changes) = (false, 0, 0);
        using var network = new DesktopNetwork(() => (++reads > 0 && there, there), time);
        network.Changed += (_, _) => changes++;

        // The address is new, the route is not there yet.
        network.Look(DesktopNetwork.Settle);
        there = true;
        Assert.That(network.IsConnected, Is.False);
        time.Advance(DesktopNetwork.Settle);
        Assert.That((network.IsConnected, network.IsUnmetered, changes), Is.EqualTo((true, true, 1)));

        // A network that is there is not asked about again and again.
        var before = reads;
        time.Advance(TimeSpan.FromHours(1));
        Assert.That(reads, Is.EqualTo(before));

        // Nothing tells of the return: it goes on looking.
        there = false;
        network.Look(DesktopNetwork.Settle);
        time.Advance(DesktopNetwork.Settle);
        there = true;
        time.Advance(DesktopNetwork.Away);
        Assert.That((network.IsConnected, changes), Is.EqualTo((true, 3)));
    }

    [Test]
    public void AnUpdate_TakesThePlaceOfTheAppImage_AndAFailedOneLeavesTheOldFile()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("An AppImage is a program for Linux.");
            return;
        }

        var (image, update) = (Path.Combine(_folder, "Music.AppImage"), Path.Combine(_folder, "PocketMusic-0.2.0.AppImage"));
        File.WriteAllText(image, "old");
        File.SetUnixFileMode(image, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(update, "new");
        string? Variable(string name) => name switch { "APPIMAGE" => image, "APPDIR" => "/tmp/.mount_music", _ => null };
        Assert.That(DesktopPackage.OfAppImage(Variable, "/usr/lib/pocket-music/"), Is.Null, "the variables of another AppImage");
        var package = DesktopPackage.OfAppImage(Variable, "/tmp/.mount_music/usr/lib/")!;
        var (started, quits) = (new List<string>(), 0);
        var installer = new DesktopInstaller(package, () => quits++, NullLogger<DesktopInstaller>.Instance, (program, arguments) => started.Add($"{program} {arguments[0]}"));

        Assert.That(installer.Install(Path.Combine(_folder, "missing.AppImage")), Is.False);
        Assert.That((File.ReadAllText(image), quits, started.Count), Is.EqualTo(("old", 0, 0)));

        var broken = new DesktopInstaller(package, () => quits++, NullLogger<DesktopInstaller>.Instance, (_, _) => throw new System.ComponentModel.Win32Exception());
        Assert.That(broken.Install(update), Is.False, "a version that does not start");
        Assert.That((File.ReadAllText(image), quits), Is.EqualTo(("old", 0)));

        Assert.That(installer.Install(update), Is.True);
        Assert.That((File.ReadAllText(image), quits, started.Single()), Is.EqualTo(("new", 1, image + " --after")));
        Assert.That(File.GetUnixFileMode(image) & UnixFileMode.UserExecute, Is.Not.Zero);
        Assert.That(Directory.GetFiles(_folder).Select(Path.GetFileName), Is.EquivalentTo(new[] { "Music.AppImage", "PocketMusic-0.2.0.AppImage" }));

        File.WriteAllText(image, "something else of the owner");
        Assert.That(installer.Install(update), Is.False);
        Assert.That(File.ReadAllText(image), Is.EqualTo("something else of the owner"));
    }

    [Test]
    public void TheFolders_FollowTheVariables_AndIgnoreARelativeOne()
    {
        var variables = new Dictionary<string, string?> { ["XDG_DATA_HOME"] = "/data", ["XDG_CONFIG_HOME"] = "relative" };
        var folders = DesktopFolders.OnLinux(variables.GetValueOrDefault, "/home/me");

        Assert.That(folders, Is.EqualTo(new DesktopFolders("/data/pocket-music", "/home/me/.config/pocket-music", "/home/me/.cache/pocket-music")));
        Assert.That(folders.Collection, Is.EqualTo("/data/pocket-music/collection"));
    }

    [Test]
    public void TheSettings_SurviveARestart_AndADamagedFileIsKeptAside()
    {
        var path = Path.Combine(_folder, "config", "settings.json");
        var settings = new FileSettings(path);
        settings.Set("a", "Ж");
        settings.Set("a", "1");
        Assert.That(new FileSettings(path).Get("a"), Is.EqualTo("1"));

        // Something stands in the way of the new file: the same value is written once the way is free.
        Directory.CreateDirectory(path + ".tmp");
        Assert.That(() => settings.Set("a", "2"), Throws.InstanceOf<UnauthorizedAccessException>().Or.InstanceOf<IOException>());
        Assert.That(settings.Get("a"), Is.EqualTo("1"));
        Directory.Delete(path + ".tmp");
        settings.Set("a", "2");
        Assert.That(new FileSettings(path).Get("a"), Is.EqualTo("2"));

        File.WriteAllText(path, "{ broken");
        Assert.That(new FileSettings(path).Get("a"), Is.Null);
        Assert.That(File.Exists(path + ".damaged"), Is.True);
    }

    [Test]
    public void AFolderWithMusic_IsOnlyRead_AndACollectionOfThePhoneIsTakenWhole()
    {
        var own = Path.Combine(_folder, "own");
        var music = Directory.CreateDirectory(Path.Combine(_folder, "music")).FullName;
        var settings = new FileSettings(Path.Combine(_folder, "settings.json"));
        var storage = new DesktopStorage(settings, own, NullLogger<DesktopStorage>.Instance);
        Assert.That(storage.HasCollectionAccess, Is.False);

        var changes = 0;
        storage.Changed += (_, _) => changes++;
        storage.Choose(music + "/");
        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(storage.HasCollectionAccess, Is.True);
            Assert.That(storage.LibraryRoot, Is.EqualTo(music));
            Assert.That(storage.CollectionRoot, Is.EqualTo(own), "backups and the trash stay out of the chosen folder");
            Assert.That(Directory.EnumerateFileSystemEntries(music), Is.Empty);
        });

        Directory.CreateDirectory(Path.Combine(music, "Library"));
        Directory.CreateDirectory(Path.Combine(music, ".backup"));
        var again = new DesktopStorage(settings, own, NullLogger<DesktopStorage>.Instance);
        Assert.That(again.CollectionRoot, Is.EqualTo(music));
        Assert.That(again.LibraryRoot, Is.EqualTo(Path.Combine(music, "Library")));

        Directory.Move(music, music + "-away");
        Assert.That(again.HasCollectionAccess, Is.False);
        Assert.That(again.IsMounted, Is.False, "a disk that is not there is not an empty library");
    }

    [Test]
    public void ASettingsFileThatCannotBeWritten_LeavesTheFolderAsItWas()
    {
        var path = Path.Combine(_folder, "settings.json");
        var settings = new FileSettings(path);
        var (first, second) = (Directory.CreateDirectory(Path.Combine(_folder, "first")).FullName, Directory.CreateDirectory(Path.Combine(_folder, "second")).FullName);
        string VolumeOf(string folder) => folder == first ? "disk1 /" : "disk2 /";
        DesktopStorage Storage(FileSettings from) => new(from, Path.Combine(_folder, "own"), NullLogger<DesktopStorage>.Instance, VolumeOf);
        Storage(settings).Choose(first);

        // Something stands in the way of the new file.
        var way = Directory.CreateDirectory(path + ".tmp");
        Assert.That(() => Storage(settings).Choose(second), Throws.InstanceOf<UnauthorizedAccessException>().Or.InstanceOf<IOException>());

        var again = Storage(new FileSettings(path));
        Assert.That((again.Folder, again.HasCollectionAccess), Is.EqualTo((first, true)));

        // A folder that is seen for the first time is taken although its disk cannot be saved.
        way.Delete();
        settings.Set(DesktopStorage.VolumeKey, "");
        Directory.CreateDirectory(path + ".tmp");
        Assert.That(Storage(settings).HasCollectionAccess, Is.True);
    }

    [Test]
    public async Task AWatcherThatWasClosed_DoesNotBeginAnew()
    {
        var music = Directory.CreateDirectory(Path.Combine(_folder, "music")).FullName;
        var storage = new DesktopStorage(new FileSettings(Path.Combine(_folder, "settings.json")), Path.Combine(_folder, "own"), NullLogger<DesktopStorage>.Instance);
        storage.Choose(music);
        using var hints = new CollectionChangeHints(storage, new Scanner(), new Inbox(), TimeProvider.System, NullLogger<CollectionChangeHints>.Instance);
        var status = new LateStatus();
        var watcher = new FolderWatcher(storage, status, hints, TimeProvider.System, NullLogger<FolderWatcher>.Instance);
        await Until(() => status.Asked > 0);
        var late = status.Heard!;
        watcher.Dispose();
        var asked = status.Asked;

        // The change was on its way when the watcher was closed.
        late(status, EventArgs.Empty);
        await Task.Delay(300);

        Assert.That(status.Asked, Is.EqualTo(asked), "it does not ask what to watch any more");
    }

    private sealed class LateStatus : ICollectionStatus
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public EventHandler? Heard { get; private set; }

        public CollectionStatus Status
        {
            get
            {
                Interlocked.Increment(ref _asked);
                return CollectionStatus.Ready;
            }
        }

        public event EventHandler? StatusChanged
        {
            add => Heard = value;
            remove { }
        }

        public Task RetryAsync() => Task.CompletedTask;
    }

    [Test]
    public async Task MusicMovedIntoTheFolder_IsScanned_LikeCopiedMusic()
    {
        var music = Directory.CreateDirectory(Path.Combine(_folder, "music")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(_folder, "elsewhere")).FullName;
        Directory.CreateDirectory(Path.Combine(music, "Old"));
        Directory.CreateDirectory(Path.Combine(elsewhere, "New"));
        File.WriteAllText(Path.Combine(elsewhere, "one.mp3"), "one");
        File.WriteAllText(Path.Combine(elsewhere, "New", "two.mp3"), "two");
        var storage = new DesktopStorage(new FileSettings(Path.Combine(_folder, "settings.json")), Path.Combine(_folder, "own"), NullLogger<DesktopStorage>.Instance);
        storage.Choose(music);
        var scanner = new Scanner();
        using var hints = new CollectionChangeHints(storage, scanner, new Inbox(), TimeProvider.System, NullLogger<CollectionChangeHints>.Instance);
        using var watcher = new FolderWatcher(storage, new Shell.ShellHarness.ReadyStatus(), hints, TimeProvider.System, NullLogger<FolderWatcher>.Instance);
        // It begins to watch on another thread: a file that is written now and then shows when.
        await Until(() =>
        {
            File.WriteAllText(Path.Combine(music, "begin.mp3"), "begin");
            return scanner.Folders.Contains(music);
        }, 3000);

        File.Move(Path.Combine(elsewhere, "one.mp3"), Path.Combine(music, "Old", "one.mp3"));
        Directory.Move(Path.Combine(elsewhere, "New"), Path.Combine(music, "New"));

        await Until(() => scanner.Folders.Contains(Path.Combine(music, "Old")) && scanner.Folders.Contains(Path.Combine(music, "New")));
    }

    private static async Task Until(Func<bool> done, int every = 50)
    {
        for (var i = 0; i < 200; i++)
        {
            if (done())
                return;
            await Task.Delay(every);
        }

        Assert.Fail("It did not happen.");
    }

    private sealed class Inbox : IInboxSink
    {
        public void OnInboxFile(string path)
        {
        }
    }

    private sealed class Scanner : ILibraryScanner
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Folders { get; } = [];

        public bool IsRunning => false;

        public Task<ScanResult>? ActiveRun => null;

        public ScanScope? ActiveScope => null;

        public IReadOnlyCollection<string> KnownFolders => [];

        public Task<ScanResult> ScanAsync(ScanScope scope, CancellationToken cancellationToken = default)
        {
            foreach (var folder in scope.Folders!)
                Folders.Add(folder);
            return Task.FromResult(new ScanResult(ScanSkipReason.None));
        }

        public Task<ScanResult> RequestScanAsync(ScanScope scope) => ScanAsync(scope);

        public void Enqueue(string path)
        {
        }

        public Task PauseAsync() => Task.CompletedTask;

        public void Resume()
        {
        }
    }

    [Test]
    public void ASecret_IsReadBackWithTheKeyOfTheKeyring_AndNotWithAnother()
    {
        var keyring = new Keyring();
        var file = new KeyFile(Path.Combine(_folder, "key"));
        var wrapped = new DesktopKeyWrapper(keyring, file, TimeProvider.System).Wrap("secret"u8.ToArray());

        Assert.That(Encoding.UTF8.GetString(wrapped), Does.Not.Contain("secret"));
        Assert.That(File.Exists(Path.Combine(_folder, "key")), Is.False, "with a keyring there is no key on the disk");
        Assert.That(new DesktopKeyWrapper(keyring, file, TimeProvider.System).Unwrap(wrapped), Is.EqualTo("secret"u8.ToArray()));
        Assert.That(new DesktopKeyWrapper(new Keyring(), file, TimeProvider.System).Unwrap(wrapped), Is.Null);
    }

    [Test]
    public void ALockedKeyring_IsNotGivenANewKey()
    {
        var keyring = new Keyring();
        var file = new KeyFile(Path.Combine(_folder, "key"));
        new DesktopKeyWrapper(keyring, file, TimeProvider.System).Wrap([1]);
        var kept = keyring.Key;
        keyring.Locked = true;

        var wrapper = new DesktopKeyWrapper(keyring, file, TimeProvider.System);
        Assert.That(wrapper.IsAvailable, Is.False);
        Assert.Throws<CryptographicException>(() => wrapper.Wrap([1]));
        Assert.That(keyring.Key, Is.SameAs(kept));
        Assert.That(File.Exists(Path.Combine(_folder, "key")), Is.False);
    }

    [Test]
    public void WithoutAKeyring_TheKeyIsAFileOnlyTheOwnerReads()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("There the file is encrypted for the account instead.");
            return;
        }

        var path = Path.Combine(_folder, "key");
        var wrapped = new DesktopKeyWrapper(new Keyring { Missing = true }, new KeyFile(path), TimeProvider.System).Wrap([1, 2, 3]);

        Assert.That(File.GetUnixFileMode(path), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        Assert.That(new DesktopKeyWrapper(new Keyring(), new KeyFile(path), TimeProvider.System).Unwrap(wrapped), Is.EqualTo(new byte[] { 1, 2, 3 }),
            "a keyring that appears later does not replace the key");
    }

    [Test]
    public void YtDlp_IsTakenByItsDate_AndNodeIsNamedOnlyToAVersionThatKnowsIt()
    {
        Assert.That(YtDlpProgram.From("/bin/yt-dlp", "not a version\n", false, null), Is.Null);
        Assert.That(YtDlpProgram.From("/bin/yt-dlp", "2026.12.06\n", true, "/bin/node")!.Runtime, Is.Null, "deno is found by yt-dlp itself");
        Assert.That(YtDlpProgram.From("/bin/yt-dlp", "2025.01.01", false, "/bin/node")!.Runtime, Is.Null);

        var program = YtDlpProgram.From("/bin/yt-dlp", "2026.12.06", false, "/bin/node")!;
        Assert.That(program.Arguments("/cache", ["-J", "x"]),
            Is.EqualTo(new[] { "--ignore-config", "--cache-dir", "/cache", "--js-runtimes", "node:/bin/node", "-J", "x" }));
    }

    [Test]
    public void ThePlaylistOfAPreview_GivesItsPartsInTheirOrder()
    {
        var web = Web("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=2\nhigh.m3u8\n");
        web.Route(u => u.AbsolutePath == "/x/low.m3u8", _ => Text("#EXTM3U\n#EXT-X-MAP:URI=\"a.mp4?BYTERANGE=no\"\n#EXTINF:4,\n1.m4s\n#EXT-X-DISCONTINUITY\n#EXT-X-MAP:URI=\"b.mp4\"\n#EXTINF:4,\nhttps://b.sndcdn.com/2.m4s\n"));
        web.Route(u => u.AbsolutePath.EndsWith("mp4", StringComparison.Ordinal) || u.AbsolutePath.EndsWith("m4s", StringComparison.Ordinal), r => Text($"[{r.RequestUri!.AbsolutePath}]"));
        using var streams = Previews(web);

        using var source = streams.Find(streams.Preview(Hls))!;

        Assert.That(source.Open(), Is.True);
        var sound = new StringBuilder();
        var buffer = new byte[100];
        for (int count; (count = source.Read(buffer)) > 0;)
            sound.Append(Encoding.UTF8.GetString(buffer, 0, count));
        Assert.That(sound.ToString(), Is.EqualTo("[/x/a.mp4][/x/1.m4s][/x/b.mp4][/2.m4s]"));
    }

    [TestCase("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n#EXTINF:4,\n1.ts\n")]
    [TestCase("#EXTM3U\n#EXTINF:4,\n#EXT-X-BYTERANGE:100@0\nall.mp4\n#EXTINF:4,\n#EXT-X-BYTERANGE:100@100\nall.mp4\n", Description = "slices of one file")]
    [TestCase("#EXTM3U\n#EXT-X-MAP:URI=\"all.mp4?a=1,2\",BYTERANGE=\"100@0\"\n#EXTINF:4,\n1.m4s\n")]
    [TestCase("#EXTM3U\n#EXTINF:4,\nhttp://\n")]
    [TestCase("#EXTM3U\n")]
    [TestCase("<html>")]
    public void APlaylistThatCannotBePlayed_IsRefusedBeforeItsParts(string playlist)
    {
        var web = Web(playlist);
        using var streams = Previews(web);

        using var source = streams.Find(streams.Preview(Hls))!;

        Assert.That((source.Open(), streams.LastIssue), Is.EqualTo((false, (PlaybackIssue?)PlaybackIssue.DecodeFailed)));
        Assert.That(web.Requests, Has.Count.EqualTo(1));
    }

    private static readonly PreviewItem Hls = new("x", "https://a.sndcdn.com/x/list.m3u8", new Dictionary<string, string>(), "Song", null, null) { Hls = true };

    private static Metadata.FakeWeb Web(string playlist) => new Metadata.FakeWeb(TimeProvider.System).Route(u => u.AbsolutePath == "/x/list.m3u8", _ => Text(playlist));

    private static AppStreams Previews(Metadata.FakeWeb web) =>
        new(new(new ExternalServices(new MemorySettings())), null!, null!, null!, NullLogger<AppStreams>.Instance, web);

    private static HttpResponseMessage Text(string text) => new() { Content = new StringContent(text) };

    [Test]
    public void ABrokenConnection_IsOpenedAgainAtTheSamePlace()
    {
        var opened = new List<long>();
        byte[] sound = [1, 2, 3, 4, 5, 6];
        using var source = new NetworkSource((from, _) =>
        {
            opened.Add(from);
            // The first answer breaks off after two bytes.
            var body = opened.Count == 1 ? sound[..2] : sound[(int)from..];
            return Task.FromResult(new OpenBody(new MemoryStream(body), sound.Length));
        }, seekable: true);
        Assert.That(source.Open(), Is.True);

        var read = new List<byte>();
        var buffer = new byte[4];
        for (int count; (count = source.Read(buffer)) > 0;)
            read.AddRange(buffer[..count]);

        Assert.That(read, Is.EqualTo(sound));
        Assert.That(opened, Is.EqualTo(new[] { 0L, 2L }));
        Assert.That(source.Seek(5), Is.EqualTo(5));
        Assert.That(source.Read(buffer), Is.EqualTo(1));
    }

    [Test]
    public async Task TheNamesOfASong_AreTakenOutOfTheSoundOfAStation()
    {
        var blocks = new List<string>();
        var title = new byte[16];
        "Title"u8.CopyTo(title);
        byte[] answer = [1, 2, 3, 1, .. title, 4, 5, 6, 0, 7];
        await using var stream = new IcyStream(new MemoryStream(answer), 3, block => blocks.Add(Encoding.UTF8.GetString(block).TrimEnd('\0')));

        var sound = new MemoryStream();
        await stream.CopyToAsync(sound);

        Assert.That(sound.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6, 7 }));
        Assert.That(blocks, Is.EqualTo(new[] { "Title" }));
    }

    [Test]
    public void TheKeys_BelongToAFieldWhileSomebodyWrites_AndToASliderInFocus()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Shortcuts.Of(Key.Space, KeyModifiers.None, writing: false, onSlider: false), Is.EqualTo(Shortcut.PlayPause));
            Assert.That(Shortcuts.Of(Key.Space, KeyModifiers.None, writing: true, onSlider: false), Is.Null);
            Assert.That(Shortcuts.Of(Key.F, KeyModifiers.Control, writing: true, onSlider: false), Is.EqualTo(Shortcut.Search));
            Assert.That(Shortcuts.Of(Key.Right, KeyModifiers.None, writing: false, onSlider: false), Is.EqualTo(Shortcut.Forward));
            Assert.That(Shortcuts.Of(Key.Right, KeyModifiers.None, writing: false, onSlider: true), Is.Null);
            Assert.That(Shortcuts.Of(Key.Right, KeyModifiers.Control, writing: false, onSlider: false), Is.EqualTo(Shortcut.Next));
            Assert.That(Shortcuts.Of(Key.A, KeyModifiers.None, writing: false, onSlider: false), Is.Null);
        });
    }

    [Test]
    public void TheWindow_StaysInTheTrayUnlessTheOwnerSaysOtherwise()
    {
        var path = Path.Combine(_folder, "settings.json");
        var behavior = new WindowBehavior(new FileSettings(path), NullLogger<WindowBehavior>.Instance, _folder, "/opt/app");
        Assert.That(behavior.StaysInTray, Is.True);

        behavior.StaysInTray = false;
        Assert.That(new WindowBehavior(new FileSettings(path), NullLogger<WindowBehavior>.Instance, _folder, "/opt/app").StaysInTray, Is.False);
    }

    [Test]
    public void TheIconInTheTray_IsMonochromeUnlessTheOwnerSaysOtherwise()
    {
        var path = Path.Combine(_folder, "settings.json");
        var behavior = new WindowBehavior(new FileSettings(path), NullLogger<WindowBehavior>.Instance, _folder, "/opt/app");
        var asked = 0;
        behavior.TrayIconChanged += () => asked++;
        Assert.That(behavior.HasPlainTrayIcon, Is.True);

        behavior.HasPlainTrayIcon = false;
        Assert.That((asked, new WindowBehavior(new FileSettings(path), NullLogger<WindowBehavior>.Instance, _folder, "/opt/app").HasPlainTrayIcon), Is.EqualTo((1, false)));
        behavior.HasPlainTrayIcon = true;
        Assert.That((asked, behavior.HasPlainTrayIcon), Is.EqualTo((2, true)));
    }

    [TestCase("KDE", "[Wallpapers]\nusersWallpapers=", true, true)]
    [TestCase("KDE", "", false, false)]
    [TestCase("KDE", "[Theme]\nname=breeze-dark", false, true)]
    [TestCase("KDE", "[Theme]\nname=breeze-light", true, false)]
    [TestCase("KDE", "[Other]\nname=dark\n[Theme]\nname=default", false, false)]
    [TestCase("ubuntu:GNOME", "", false, true)]
    [TestCase("XFCE", "", true, true)]
    [TestCase(null, "", false, false)]
    public void ThePanel_IsDarkWhereItsThemeSaysSo(string? desktop, string plasma, bool darkApps, bool dark)
    {
        Assert.That(PanelTone.IsDark(desktop, plasma.Split('\n'), darkApps), Is.EqualTo(dark));
    }

    [Test]
    [Platform("Linux")]
    public void TheStartWithTheSystem_IsAnEntryThatStartsHidden()
    {
        var folder = Path.Combine(_folder, "autostart");
        var behavior = new WindowBehavior(new FileSettings(Path.Combine(_folder, "settings.json")), NullLogger<WindowBehavior>.Instance, folder, "/opt/My 100% $app/PocketMusic");
        Assert.That(behavior.StartsWithSystem, Is.False);

        Assert.That((behavior.StartWithSystem(true), behavior.StartsWithSystem), Is.EqualTo((true, true)));
        Assert.That(File.ReadAllLines(Path.Combine(folder, "pocket-music.desktop")), Does.Contain(@"Exec=""/opt/My 100%% \\$app/PocketMusic"" --hidden"));

        Assert.That((behavior.StartWithSystem(false), behavior.StartsWithSystem), Is.EqualTo((true, false)));
        File.WriteAllText(Path.Combine(_folder, "file"), "");
        var blocked = new WindowBehavior(new FileSettings(Path.Combine(_folder, "settings.json")), NullLogger<WindowBehavior>.Instance, Path.Combine(_folder, "file"), "/opt/app");
        Assert.That((blocked.StartWithSystem(true), blocked.StartsWithSystem), Is.EqualTo((false, false)));
    }

    [Test]
    public async Task ASecondStart_RaisesTheWindowOfTheFirstOne()
    {
        var path = Path.Combine(_folder, "lock");
        var raised = new SemaphoreSlim(0);
        using (var first = SingleInstance.TryTake(path)!)
        {
            Assert.That(first, Is.Not.Null);
            Assert.That(SingleInstance.TryTake(path), Is.Null);
            _ = first.ListenAsync(() => raised.Release());
            for (var i = 0; i < 2; i++)
            {
                Assert.That(await Task.Run(() => SingleInstance.Raise(path)), Is.True);
                Assert.That(await raised.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            }
        }

        using var next = SingleInstance.TryTake(path);
        Assert.That(next, Is.Not.Null, "the place is free after the end of the first one");
    }

    [Test]
    public void TheCommandLineAndTheSizeOfTheWindow_AreReadBack()
    {
        Assert.That(DesktopOptions.Read(["--music-folder", _folder, "--audio-output", "null", "--verbose", "--hidden"]),
            Is.EqualTo(new DesktopOptions(_folder, "null", Verbose: true, Hidden: true)));
        Assert.That(DesktopOptions.Read(["--what"]).Unknown, Is.EqualTo("--what"));
        Assert.That(DesktopOptions.Read(["--music-folder"]).Unknown, Is.EqualTo("--music-folder"));

        var place = new WindowPlace(1280, 800, true);
        Assert.That(WindowPlace.Read(place.ToString()), Is.EqualTo(place));
        Assert.That(WindowPlace.Read("5 5 normal"), Is.Null);
        Assert.That(WindowPlace.Read(null), Is.Null);
    }

    private sealed class Keyring : IKeyPlace
    {
        public byte[]? Key { get; private set; }
        public bool Locked { get; set; }
        public bool Missing { get; init; }

        public byte[]? Read() => Missing ? throw new NoKeyPlaceException() : Locked ? throw new CryptographicException("locked") : Key;

        public bool Write(byte[] key)
        {
            if (Missing)
                return false;
            Key = key;
            return true;
        }

        public void Delete() => Key = null;
    }
}
