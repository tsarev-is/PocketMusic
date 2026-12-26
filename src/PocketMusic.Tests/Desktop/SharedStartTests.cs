using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Composition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sync;
using PocketMusic.Desktop;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// The phases of the start both heads share.
/// </summary>
public sealed class SharedStartTests
{
    [Test]
    public async Task WhatAnInterruptedUndoLeftInTheTrash_GoesBackAtTheNextStartOfTheComputer_AfterTheReconciliation_WhateverElseFails()
    {
        await using var safety = await DataSafetyFixture.CreateAsync();
        var library = safety.Library;
        var directories = new AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "no-backup"));
        var path = library.Lib("Folder", "song.mp3");
        var kept = Directory.CreateDirectory(Path.Combine(directories.NoBackupDirectory, "health-trash", "1")).FullName;
        AudioFiles.Copy("truncated.mp3", Path.Combine(kept, "file"));
        File.WriteAllText(Path.Combine(kept, "return-to"), path);

        // The other services of the start are not there: each of its steps fails by itself.
        await using var services = new ServiceCollection().AddSingleton(new HealthFixes(library.Writer, library.Commands, null, null, null, new FakeNetwork(), library.Time,
            scanner: library.Scanner, files: new LocalFileSystem(), directories: directories))
            .AddSingleton(safety.Reconciler).BuildServiceProvider();
        using var lifetime = new CancellationTokenSource();
        var steps = new StartSteps(library.Log.For<StartSteps>(), lifetime.Token);
        await DesktopStart.RunAsync(services, () => null, steps);
        Assert.That(library.Log.Entries.Where(entry => entry.Message.Contains("the enrichment", StringComparison.Ordinal)), Is.Empty, "the scan has not ended");
        Assert.That(File.Exists(path), Is.False);

        await safety.Reconciler.ReconcileAsync(default);
        Assert.That(() => library.Log.Entries.Any(entry => entry.Message.Contains("the maintenance", StringComparison.Ordinal)), Is.True.After(10_000, 20));
        lifetime.Cancel();
        await steps.WhenOverAsync();
        Assert.That(File.Exists(path), Is.True);
        Assert.That(Directory.Exists(kept), Is.False);
        Assert.That(library.Log.Entries.Count(entry => entry.Message.Contains("the enrichment", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public async Task TheLibraryOpens_WithoutWaitingForTheDownloads_WhateverElseFails()
    {
        await using var library = await TempLibrary.CreateAsync();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var order = new List<string>();
        var never = new TaskCompletionSource();
        await AppStart.OpenLibraryAsync(new StartSteps(library.Log.For<StartSteps>()), services, () => order.Add("the watcher"), () => null, () =>
        {
            order.Add("the downloads");
            return never.Task;
        }).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(order, Is.EqualTo(new[] { "the watcher", "the downloads" }));
        Assert.That(library.Log.Entries.Count(entry => entry.Message.EndsWith("failed: the library.", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public async Task TheMusicOfThePairedDevices_IsListenedFor_BeforeTheyMayCome()
    {
        var order = new List<string>();
        void Asked(string what)
        {
            lock (order)
                order.Add(what);
            throw new InvalidOperationException("not here");
        }

        await using var services = new ServiceCollection()
            .AddSingleton<RemoteFollow>(_ =>
            {
                Thread.Sleep(200);
                Asked("the music");
                return null!;
            })
            .AddSingleton<DeviceLink>(_ =>
            {
                Asked("the devices");
                return null!;
            }).BuildServiceProvider();
        var steps = new StartSteps(NullLogger.Instance);
        await AppStart.MeetDevicesAsync(steps, services, isComputer: true);
        await steps.WhenOverAsync();

        Assert.That(order, Is.EqualTo(new[] { "the music", "the devices" }));
    }

    [Test]
    public async Task NothingBegins_OnceTheAppIsBeingClosed()
    {
        await using var library = await TempLibrary.CreateAsync();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var began = false;
        var opening = AppStart.OpenLibraryAsync(new StartSteps(library.Log.For<StartSteps>(), new CancellationToken(true)), services, () => began = true, () => null,
            () => Task.CompletedTask);

        Assert.That(async () => await opening, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(began, Is.False);
        Assert.That(library.Log.Entries.Where(entry => entry.Message.Contains("step of the start", StringComparison.Ordinal)), Is.Empty);
    }
}
