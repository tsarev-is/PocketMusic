using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Composition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// The phases of the start both heads share.
/// </summary>
public sealed class SharedStartTests
{
    [Test]
    public async Task WhatAnInterruptedUndoLeftInTheTrash_GoesBackAtTheNextStart_WhateverElseFails()
    {
        await using var library = await TempLibrary.CreateAsync();
        var directories = new AppDirectories(Path.Combine(library.Root, "files"), Path.Combine(library.Root, "no-backup"));
        var path = library.Lib("Folder", "song.mp3");
        var kept = Directory.CreateDirectory(Path.Combine(directories.NoBackupDirectory, "health-trash", "1")).FullName;
        AudioFiles.Copy("truncated.mp3", Path.Combine(kept, "file"));
        File.WriteAllText(Path.Combine(kept, "return-to"), path);

        // The other services of the phase are not there: each of its steps fails by itself.
        await using var services = new ServiceCollection().AddSingleton(new HealthFixes(library.Writer, library.Commands, null, null, null, new FakeNetwork(), library.Time,
            scanner: library.Scanner, files: new LocalFileSystem(), directories: directories)).BuildServiceProvider();
        await AppStart.StartEnrichmentAsync(new StartSteps(library.Log.For<StartSteps>()), services);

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
