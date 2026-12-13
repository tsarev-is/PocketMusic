using System.Net;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Analysis.Sound;

/// <summary>
/// «Скачать модель»: the files, their hashes, every way a download can end, and what stays on the phone after each.
/// </summary>
public sealed class SoundModelInstallerTests
{
    private TempLibrary _library = null!;
    private ModelServer _server = null!;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        _server = new(_library);
    }

    [TearDown]
    public async Task TearDown()
    {
        _server.Dispose();
        await _library.DisposeAsync();
    }

    private string[] Files() => Directory.Exists(_server.Root)
        ? [.. Directory.GetFiles(_server.Root, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)!).Order()] : [];

    [Test]
    public async Task APressInstallsEveryFileAndTheJournalNamesTheOperation()
    {
        using var installer = _server.Installer();
        var states = new List<(SoundModelState State, long Received)>();
        installer.Changed += () => states.Add((installer.State, installer.Received));
        Assert.That(installer.State, Is.EqualTo(SoundModelState.Missing));

        await installer.DownloadAsync();

        Assert.That(installer.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(await installer.VerifyAsync(default), Is.EqualTo(Path.Combine(_server.Root, "test-1")));
        Assert.That(Files(), Is.EquivalentTo(_server.Spec.Files.Select(f => f.Name).Append("installed")), "no part is left");
        Assert.That(states.Count(s => s.State == SoundModelState.Downloading), Is.GreaterThan(20), "the bar moves");
        Assert.That(states.Select(s => s.Received), Is.Ordered);
        Assert.That(states[^1], Is.EqualTo((SoundModelState.Installed, 600_000L)));
        var journal = await _server.Journal.ReadAsync();
        Assert.That(journal.Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.SoundModelDownload));
        Assert.That(journal.Select(e => e.Provider).Distinct(), Is.EquivalentTo(new OutboundProvider?[] { OutboundProvider.Essentia, OutboundProvider.HuggingFace }));
        Assert.That(journal.Select(e => e.Ok), Is.All.True);

        using var afterRestart = _server.Installer();
        Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Installed));
        var requests = _server.Requests.Count;
        await afterRestart.DownloadAsync();
        Assert.That(_server.Requests, Has.Count.EqualTo(requests), "an installed model is not asked for again");
    }

    [Test]
    public async Task NothingIsRequestedWithoutThePressAndABuildWithoutThePermissionOffersNothing()
    {
        using var installer = _server.Installer();
        Assert.That(installer.IsOffered, Is.True);
        Assert.That(await installer.VerifyAsync(default), Is.Null);
        Assert.That(_server.Requests, Is.Empty);

        using var closed = _server.Installer(mayDownload: false);
        await closed.DownloadAsync();

        Assert.That(closed.IsOffered, Is.False);
        Assert.That(closed.State, Is.EqualTo(SoundModelState.Missing));
        Assert.That(_server.Requests, Is.Empty);
    }

    [Test]
    public async Task CancelDeletesWhatCame()
    {
        _server.HangsAfter = 50_000;
        using var installer = _server.Installer();

        var download = installer.DownloadAsync();
        await _server.Hanging.Task;
        Assert.That(Files(), Is.Not.Empty);
        installer.Cancel();
        await download;

        Assert.That(installer.State, Is.EqualTo(SoundModelState.Missing));
        Assert.That(Files(), Is.Empty);
        Assert.That((await _server.Journal.ReadAsync()).Single().Cancelled, Is.True);
    }

    [Test]
    public async Task AFileWithAnotherHashIsDeletedAndNeverUsed()
    {
        _server.Changed = 1;
        using var installer = _server.Installer();

        await installer.DownloadAsync();

        Assert.That(installer.State, Is.EqualTo(SoundModelState.Damaged));
        Assert.That(File.Exists(_server.PathOf(1)) || File.Exists(_server.PathOf(1, ".part")), Is.False);
        Assert.That(await installer.VerifyAsync(default), Is.Null);
        using (var afterRestart = _server.Installer()) Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Damaged));

        // «Скачать снова» takes only what is missing.
        _server.Changed = null;
        _server.Requests.Clear();
        await installer.DownloadAsync();
        Assert.That(installer.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(_server.Requests.Select(r => r.Host), Is.EqualTo(new[] { "essentia.upf.edu", "huggingface.co", "us.aws.cdn.hf.co" }));
    }

    [Test]
    public async Task AFileChangedOnTheDiskIsFoundBeforeTheNextUse()
    {
        using var installer = _server.Installer();
        await installer.DownloadAsync();
        var bytes = await File.ReadAllBytesAsync(_server.PathOf(0));
        bytes[1000] ^= 1;
        await File.WriteAllBytesAsync(_server.PathOf(0), bytes);

        Assert.That(await installer.VerifyAsync(default), Is.Null);

        Assert.That(installer.State, Is.EqualTo(SoundModelState.Damaged));
        Assert.That(File.Exists(_server.PathOf(0)), Is.False);
        await installer.DownloadAsync();
        Assert.That(await installer.VerifyAsync(default), Is.Not.Null);
    }

    [Test]
    public async Task AFileCutWhileTheAppWasClosedIsADamagedModelAndNoInterruptedDownload()
    {
        using (var installer = _server.Installer()) await installer.DownloadAsync();
        await File.WriteAllBytesAsync(_server.PathOf(1), new byte[1000]);
        _server.Requests.Clear();

        using (var afterRestart = _server.Installer())
        {
            Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Damaged));
            Assert.That(File.Exists(_server.PathOf(1)), Is.False, "deleted at once");
            Assert.That(await afterRestart.VerifyAsync(default), Is.Null);
        }
        using var later = _server.Installer();
        Assert.That(later.State, Is.EqualTo(SoundModelState.Damaged), "a second start says the same");

        await later.DownloadAsync();
        Assert.That(later.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(_server.Requests, Has.Count.EqualTo(1), "the other files are right");
        Assert.That(await later.VerifyAsync(default), Is.Not.Null);
    }

    [Test]
    public async Task AFileReplacedDuringAnInterruptedDownloadIsTakenAgainBeforeTheModelIsInstalled()
    {
        _server.Refuses = HttpStatusCode.ServiceUnavailable;
        _server.RefusesFile = 2;
        using (var installer = _server.Installer()) await installer.DownloadAsync();
        // The size is the pinned one, the bytes are not.
        await File.WriteAllBytesAsync(_server.PathOf(0), new byte[300_000]);
        _server.Refuses = null;
        _server.Requests.Clear();

        using var afterRestart = _server.Installer();
        Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Interrupted));
        await afterRestart.DownloadAsync();

        Assert.That(_server.Requests.Select(r => r.Host), Is.EqualTo(new[] { "essentia.upf.edu", "huggingface.co", "us.aws.cdn.hf.co" }), "the replaced file and the missing one");
        Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(await afterRestart.VerifyAsync(default), Is.Not.Null);
    }

    [Test]
    public async Task FilesWithoutTheMarkOfAFinishedInstallationAreCheckedWithoutARequest()
    {
        using (var installer = _server.Installer()) await installer.DownloadAsync();
        File.Delete(Path.Combine(_server.Root, "test-1", "installed"));
        _server.Requests.Clear();
        _server.Network.IsConnected = false;

        using var afterRestart = _server.Installer();
        Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Interrupted), "the process ended before the last check");
        await afterRestart.DownloadAsync();

        Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(_server.Requests, Is.Empty);
    }

    [Test]
    public async Task AServerThatRefusesALaterFileIsUnavailableAndTheFirstOneIsKept()
    {
        _server.Refuses = HttpStatusCode.ServiceUnavailable;
        _server.RefusesFile = 1;
        using var installer = _server.Installer();

        await installer.DownloadAsync();

        Assert.That(installer.State, Is.EqualTo(SoundModelState.ServerUnavailable), "nothing of the second file was on its way");
        Assert.That(installer.Received, Is.EqualTo(300_000));
        _server.Refuses = null;
        _server.Requests.Clear();
        await installer.DownloadAsync();
        Assert.That(installer.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(_server.Requests, Has.Count.EqualTo(3), "the first file is not taken again");
    }

    [Test]
    public async Task TheAppAsksOnlyTheAddressesOfTheSetItPins()
    {
        using var other = new ModelServer(_library, "test-22");
        Assert.That(other.Spec.Files.Select(f => f.Source).Intersect(_server.Spec.Files.Select(f => f.Source)), Is.Empty);
        using (var stranger = other.Installer(pinned: _server.Spec))
        {
            await stranger.DownloadAsync();
            Assert.That(stranger.State, Is.EqualTo(SoundModelState.ServerUnavailable));
            Assert.That(other.Requests, Is.Empty, "the boundary lets nothing through to a set the app does not pin");
        }

        using var installer = other.Installer();
        await installer.DownloadAsync();

        Assert.That(installer.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(other.Requests.Select(r => r.Host), Is.EqualTo(new[] { "essentia.upf.edu", "essentia.upf.edu", "huggingface.co", "us.aws.cdn.hf.co" }));
    }

    [Test]
    public async Task WithoutANetworkNothingIsTaken()
    {
        _server.Network.IsConnected = false;
        using var installer = _server.Installer();

        await installer.DownloadAsync();

        Assert.That(installer.State, Is.EqualTo(SoundModelState.NoNetwork));
        Assert.That(_server.Requests, Is.Empty);
        Assert.That(Files(), Is.Empty);
        _server.Network.IsConnected = true;
        await installer.DownloadAsync();
        Assert.That(installer.State, Is.EqualTo(SoundModelState.Installed));
    }

    [Test]
    public async Task AServerThatRefusesOrCannotBeReachedIsUnavailable()
    {
        using var installer = _server.Installer();
        _server.Refuses = HttpStatusCode.ServiceUnavailable;
        await installer.DownloadAsync();
        Assert.That(installer.State, Is.EqualTo(SoundModelState.ServerUnavailable));

        _server.Refuses = null;
        _server.Unreachable = true;
        await installer.DownloadAsync();
        Assert.That(installer.State, Is.EqualTo(SoundModelState.ServerUnavailable));
        Assert.That(_library.Log.Entries.Select(e => e.Message), Has.None.Contains(_library.Root), "no folder of the phone in the log");
    }

    [Test]
    public async Task AFullPhoneIsToldBeforeTheFirstRequest()
    {
        _server.FreeSpace = SoundModelInstaller.SpaceReserve + 599_999;
        using var installer = _server.Installer();

        await installer.DownloadAsync();

        Assert.That(installer.State, Is.EqualTo(SoundModelState.NoSpace));
        Assert.That(installer.HasSpace, Is.False);
        Assert.That(_server.Requests, Is.Empty);
        _server.FreeSpace += 1;
        Assert.That(installer.HasSpace, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ABrokenDownloadGoesOnFromWhereItStopped(bool serverIgnoresRanges)
    {
        _server.BreaksAfter = 120_000;
        _server.IgnoresRanges = serverIgnoresRanges;
        using (var installer = _server.Installer())
        {
            await installer.DownloadAsync();
            Assert.That(installer.State, Is.EqualTo(SoundModelState.Interrupted));
            Assert.That(await installer.VerifyAsync(default), Is.Null, "a part is not used");
        }

        _server.BreaksAfter = null;
        _server.Requests.Clear();
        using var afterRestart = _server.Installer();
        Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Interrupted));
        await afterRestart.DownloadAsync();

        Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(_server.Requests[0], Is.EqualTo(("essentia.upf.edu", (long?)120_000)));
        Assert.That(await afterRestart.VerifyAsync(default), Is.Not.Null);
    }

    [Test]
    public async Task TheRestOfAFileIsAskedOfTheStorageBehindARedirectToo()
    {
        using var installer = _server.Installer();
        await installer.DownloadAsync();
        var bytes = await File.ReadAllBytesAsync(_server.PathOf(2));
        File.Delete(_server.PathOf(2));
        await File.WriteAllBytesAsync(_server.PathOf(2, ".part"), bytes[..40_000]);
        _server.Requests.Clear();

        using var afterRestart = _server.Installer();
        await afterRestart.DownloadAsync();

        Assert.That(_server.Requests, Is.EqualTo(new[] { ("huggingface.co", (long?)40_000), ("us.aws.cdn.hf.co", 40_000) }));
        Assert.That(afterRestart.State, Is.EqualTo(SoundModelState.Installed));
    }

    [Test]
    public async Task AServerThatFallsSilentInterruptsTheDownload()
    {
        _server.HangsAfter = 70_000;
        using var installer = _server.Installer();

        var download = installer.DownloadAsync();
        await _server.Hanging.Task;
        _library.Time.Advance(TimeSpan.FromSeconds(31));
        await download.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(installer.State, Is.EqualTo(SoundModelState.Interrupted));
    }

    [Test]
    public async Task DeleteFreesTheSpaceAndEndsTheWorkThatUsesTheModel()
    {
        using var installer = _server.Installer();
        await installer.DownloadAsync();
        var life = installer.Life;

        await installer.DeleteAsync();

        Assert.That(life.IsCancellationRequested, Is.True);
        Assert.That(installer.State, Is.EqualTo(SoundModelState.Missing));
        Assert.That(Directory.Exists(_server.Root), Is.False);
        await installer.DownloadAsync();
        Assert.That(installer.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(installer.Life.IsCancellationRequested, Is.False);
    }

    [Test]
    public async Task AnAppThatPinsAnotherVersionOffersItAndDeletesTheOldFilesAfterTheNewOnesAreChecked()
    {
        using (var old = _server.Installer()) await old.DownloadAsync();
        using var next = new ModelServer(_library, "test-22");
        using var installer = next.Installer();
        Assert.That(installer.State, Is.EqualTo(SoundModelState.Outdated));
        Assert.That(Directory.Exists(Path.Combine(_server.Root, "test-1")), Is.True);

        await installer.DownloadAsync();

        Assert.That(installer.State, Is.EqualTo(SoundModelState.Installed));
        Assert.That(Directory.GetDirectories(_server.Root).Select(Path.GetFileName), Is.EqualTo(new[] { "test-22" }));
    }
}
