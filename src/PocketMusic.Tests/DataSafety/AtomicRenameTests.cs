using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.DataSafety;

public sealed class AtomicRenameTests
{
    [TestCase(13)]
    [TestCase(1)]
    [TestCase(18)]
    [TestCase(95)]
    public void RefusedNoReplaceAndLinkUseCheckedRename(int linkError)
    {
        var root = Directory.CreateTempSubdirectory("pocketmusic-rename-");
        try
        {
            var source = Path.Combine(root.FullName, ".part");
            var target = Path.Combine(root.FullName, "track.mp3");
            File.WriteAllText(source, "source");
            var renameCalls = 0;
            int Rename(string from, string to)
            {
                renameCalls++;
                File.Move(from, to, overwrite: true);
                return 0;
            }

            AtomicRename.MoveUnix(source, target, (_, _) => 38, (_, _) => linkError, Rename);
            Assert.That(renameCalls, Is.EqualTo(1));
            Assert.That(File.Exists(source), Is.False);
            Assert.That(File.ReadAllText(target), Is.EqualTo("source"));

            File.WriteAllText(source, "retry");
            Assert.Throws<IOException>(() => AtomicRename.MoveUnix(source, target, (_, _) => 38, (_, _) => linkError, Rename));
            Assert.That(renameCalls, Is.EqualTo(1));
            Assert.That(File.ReadAllText(target), Is.EqualTo("source"));
            Assert.That(File.ReadAllText(source), Is.EqualTo("retry"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public void CheckedRenameRefusesAnExistingDanglingSymlink()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("This test exercises Linux lstat semantics.");
        var root = Directory.CreateTempSubdirectory("pocketmusic-rename-symlink-");
        try
        {
            var source = Path.Combine(root.FullName, ".part");
            var target = Path.Combine(root.FullName, "track.mp3");
            File.WriteAllText(source, "source");
            var missing = Path.Combine(root.FullName, "missing");
            File.CreateSymbolicLink(target, missing);
            Assert.Throws<IOException>(() => AtomicRename.MoveUnix(source, target, (_, _) => 38, (_, _) => 13,
                (_, _) => throw new AssertionException("The symlink must prevent the rename.")));
            Assert.That(new FileInfo(target).LinkTarget, Is.EqualTo(missing));
            Assert.That(File.Exists(source), Is.True);
        }
        finally { root.Delete(recursive: true); }
    }
}
