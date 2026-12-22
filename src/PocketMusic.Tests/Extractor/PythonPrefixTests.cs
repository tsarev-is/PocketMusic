using System.IO.Compression;
using System.Text;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Tests.Extractor;

public sealed class PythonPrefixTests
{
    private static readonly string Root = Path.GetFullPath("python");
    private static readonly string First = Path.Combine(Root, "10-100");
    private static readonly string Second = Path.Combine(Root, "10-200");

    [Test]
    public void EveryInterruptedWriteRecoversOnTheNextAttempt()
    {
        var complete = new PrefixFiles();
        Install(complete, "10-100");
        Assert.That(complete.Mutations, Is.GreaterThan(6));

        for (var failure = 1; failure <= complete.Mutations; failure++)
        {
            var files = new PrefixFiles { FailAt = failure };
            Assert.That(() => Install(files, "10-100"), Throws.TypeOf<IOException>(), $"mutation {failure}");
            files.FailAt = null;
            Install(files, "10-100");

            Assert.Multiple(() =>
            {
                Assert.That(files.Data.Keys, Is.EquivalentTo(complete.Data.Keys), $"mutation {failure}");
                Assert.That(files.Folders, Is.EquivalentTo(complete.Folders));
                Assert.That(files.Links, Is.EquivalentTo(complete.Links));
            });
        }
    }

    [Test]
    public void ReinstallWithSameVersionCodeReplacesPrefixAndOmitsStaticLibrary()
    {
        var files = new PrefixFiles();
        Install(files, "10-100");
        Install(files, "10-200");

        Assert.Multiple(() =>
        {
            Assert.That(files.Folders, Does.Not.Contain(First));
            Assert.That(files.Data.Keys, Does.Contain(Path.Combine(Second, "complete")));
            Assert.That(files.Data.Keys.Any(path => path.EndsWith("libquickjs.a", StringComparison.Ordinal)), Is.False);
            Assert.That(files.Links[Path.Combine(Second, "usr", "lib", "libpython.so")], Is.EqualTo("libpython.so.1"));
        });
    }

    [Test]
    public void CompleteMarkerDoesNotHideDamagedFilesOrLinks()
    {
        var files = new PrefixFiles();
        Install(files, "10-100");
        var library = Path.Combine(First, "usr", "lib", "libpython.so.1");
        var link = Path.Combine(First, "usr", "lib", "libpython.so");
        files.Data[library] = Encoding.UTF8.GetBytes("broken");
        files.Links.Remove(link);
        Install(files, "10-100");

        Assert.Multiple(() =>
        {
            Assert.That(Encoding.UTF8.GetString(files.Data[library]), Is.EqualTo("python"));
            Assert.That(files.Links[link], Is.EqualTo("libpython.so.1"));
        });
    }

    [Test]
    public void APrefixThatWasWholeAMomentAgoIsNotReadAgainAfterTheNextFailure()
    {
        var files = new PrefixFiles();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var installer = new PythonPrefixInstaller(files, Root, "10-100", MakeArchive, time);
        installer.EnsureReady(default);
        Assert.That(installer.IsIntact(default), Is.True);
        files.OpenedFiles.Clear();

        Assert.That(installer.IsIntact(default), Is.True);
        Assert.That(files.OpenedFiles, Is.EqualTo(new[] { Path.Combine(First, "complete") }));

        // The same length, so only the hash tells the difference.
        files.Data[Path.Combine(First, "usr", "lib", "libpython.so.1")] = Encoding.UTF8.GetBytes("nohtyp");
        time.Advance(TimeSpan.FromHours(1));
        Assert.That(installer.IsIntact(default), Is.False);
    }

    [Test]
    public void CompletePrefixUsesOnlyInventoryAndMetadataUntilAFullIntegrityCheck()
    {
        var files = new PrefixFiles();
        var installer = new PythonPrefixInstaller(files, Root, "10-100", MakeArchive);
        installer.EnsureReady(default);
        files.OpenedFiles.Clear();

        new PythonPrefixInstaller(files, Root, "10-100", () => throw new InvalidOperationException("Archive reopened."))
            .EnsureReady(default);
        Assert.That(files.OpenedFiles, Is.EqualTo(new[] { Path.Combine(First, "complete") }));

        var library = Path.Combine(First, "usr", "lib", "libpython.so.1");
        files.Data[library] = Encoding.UTF8.GetBytes("broken");
        Assert.That(installer.IsIntact(default), Is.False);
        installer.Invalidate();
        installer.EnsureReady(default);
        Assert.That(installer.IsIntact(default), Is.True);
        Assert.That(Encoding.UTF8.GetString(files.Data[library]), Is.EqualTo("python"));
    }

    [Test]
    public void LowSpaceStopsBeforeCreatingTemporaryDirectory()
    {
        var files = new PrefixFiles { FreeBytes = 2 };
        Assert.That(() => Install(files, "10-100"), Throws.TypeOf<ExtractorInsufficientStorageException>());
        Assert.That(files.Folders, Is.EquivalentTo(new[] { Root }));
    }

    [Test]
    public void SpaceThatRunsOutWhileExtractingIsGivenBackAtOnce()
    {
        var files = new PrefixFiles { FailAt = 5, Error = new IOException("No space left on device.", 28) };

        Assert.That(() => Install(files, "10-100"), Throws.TypeOf<ExtractorInsufficientStorageException>());

        Assert.That(files.Folders, Is.EquivalentTo(new[] { Root }));
        Assert.That(files.Data, Is.Empty);
    }

    [Test]
    public void CommandIsIsolatedAndLeavesArgumentsAndStagingIntact()
    {
        var command = ExtractorCommand.Create("/native", "/python/usr", "/extractor/home", "/staging with spaces",
            "/versions/current", compiled: true, ["--progress", "--print", "%(id)s"]);
        Assert.Multiple(() =>
        {
            Assert.That(command.Arguments.Skip(5), Is.EqualTo(new[]
            {
                "--ignore-config", "--no-plugin-dirs", "--no-js-runtimes", "--js-runtimes", "quickjs:/native/libqjs.so",
                "--no-remote-components", "--cache-dir", "/extractor/home/cache/yt-dlp", "--progress", "--print", "%(id)s",
            }));
            Assert.That(command.Arguments.Take(2), Is.EqualTo(new[] { "-P", "-s" }));
            Assert.That(command.Environment["LD_LIBRARY_PATH"], Is.EqualTo("/python/usr/lib:/native"));
            Assert.That(command.Environment["PYTHONHOME"], Is.EqualTo("/python/usr"));
            Assert.That(command.Environment["TMPDIR"], Is.EqualTo("/staging with spaces"));
            Assert.That(command.Environment["HOME"], Is.EqualTo("/extractor/home"));
            Assert.That(command.Environment["XDG_CONFIG_HOME"], Is.EqualTo("/extractor/home/config"));
            Assert.That(command.Environment["SSL_CERT_FILE"], Is.EqualTo("/python/usr/etc/tls/cert.pem"));
            Assert.That(command.Environment.ContainsKey("PYTHONPATH"), Is.False);
        });
    }

    private static void Install(PrefixFiles files, string apk) => new PythonPrefixInstaller(files, Root, apk, MakeArchive).EnsureReady(default);

    private static Stream MakeArchive()
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("usr/lib/libpython.so.1", "python");
            Add("usr/etc/tls/cert.pem", "certificates");
            Add("usr/lib/libpython.so", "libpython.so.1").ExternalAttributes = unchecked((int)0xA0000000);
            Add("usr/lib/quickjs/libquickjs.a", "skipped");

            ZipArchiveEntry Add(string name, string content)
            {
                var entry = zip.CreateEntry(name);
                using var output = new StreamWriter(entry.Open());
                output.Write(content);
                return entry;
            }
        }

        bytes.Position = 0;
        return bytes;
    }

    private sealed class PrefixFiles : IPythonPrefixFiles
    {
        public HashSet<string> Folders { get; } = [];
        public Dictionary<string, byte[]> Data { get; } = [];
        public Dictionary<string, string> Links { get; } = [];
        public List<string> OpenedFiles { get; } = [];
        public int Mutations { get; private set; }
        public int? FailAt { get; set; }
        public IOException Error { get; init; } = new("Simulated interruption.");
        public long FreeBytes { get; init; } = long.MaxValue;

        public IEnumerable<string> Directories(string path) => Folders.Where(folder => Path.GetDirectoryName(folder) == path).ToArray();
        public void CreateDirectory(string path)
        {
            if (Folders.Add(path))
                Mutate();
        }

        public void DeleteDirectory(string path)
        {
            Folders.RemoveWhere(folder => IsUnder(path, folder));
            foreach (var file in Data.Keys.Where(file => IsUnder(path, file)).ToArray())
                Data.Remove(file);
            foreach (var link in Links.Keys.Where(link => IsUnder(path, link)).ToArray())
                Links.Remove(link);
            Mutate();
        }

        public void MoveDirectory(string source, string destination)
        {
            foreach (var folder in Folders.Where(folder => IsUnder(source, folder)).ToArray())
            {
                Folders.Add(destination + folder[source.Length..]);
                Folders.Remove(folder);
            }

            foreach (var file in Data.Keys.Where(file => IsUnder(source, file)).ToArray())
            {
                Data[destination + file[source.Length..]] = Data[file];
                Data.Remove(file);
            }

            foreach (var link in Links.Keys.Where(link => IsUnder(source, link)).ToArray())
            {
                Links[destination + link[source.Length..]] = Links[link];
                Links.Remove(link);
            }

            Mutate();
        }

        public void DeleteFile(string path) => Data.Remove(path);
        public long FileLength(string path) => Data.TryGetValue(path, out var bytes) ? bytes.Length : throw new FileNotFoundException();
        public Stream Read(string path)
        {
            OpenedFiles.Add(path);
            return Data.TryGetValue(path, out var bytes) ? new MemoryStream(bytes) : throw new FileNotFoundException();
        }
        public Stream Create(string path) => new SavedStream(bytes =>
        {
            Data[path] = bytes;
            Mutate();
        });
        public string? ReadLink(string path) => Links.GetValueOrDefault(path);
        public void CreateLink(string path, string target)
        {
            Links[path] = target;
            Mutate();
        }

        public long AvailableBytes() => FreeBytes;

        private static bool IsUnder(string folder, string path) =>
            path == folder || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        private void Mutate()
        {
            if (++Mutations == FailAt)
                throw Error;
        }

        private sealed class SavedStream(Action<byte[]> save) : MemoryStream
        {
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    save(ToArray());
                base.Dispose(disposing);
            }
        }
    }
}
