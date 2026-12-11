using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// A downloaded file the app died on while it checked it: the job keeps the file and checks it again only on «Повторить».
/// </summary>
public sealed class DownloadCheckInterruptedTests
{
    [Test]
    public async Task AProcessKilledDuringTheCheckKeepsTheFileAndChecksItOnlyOnRetry()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var marks = Path.Combine(h.Library.Root, "decode-guard");
        var dead = Path.Combine(h.Library.Root, "decode-guard-at-death");

        // First process: it dies inside the decoder check. The disk at that moment is what the next process finds.
        h.Verifier.Probe = _ =>
        {
            CopyDirectory(marks, dead);
            h.Runner.RequestStop(StopCause.System);
            throw new OperationCanceledException("the process is killed");
        };
        h.BuildRunner(verifier: new GuardedMediaVerifier(Guard(marks), h.Verifier));
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        var staged = (await h.JobAsync(id)).StagedFile;
        Assert.That(staged, Is.Not.Null);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state = 'verifying' WHERE id = @id", ("@id", id)));

        // Second process: the file is held back; the job ends «Проверка прервалась» and keeps the file.
        h.Verifier.Probe = _ => new MediaProbe(true, null);
        var guard = Guard(dead);
        h.BuildRunner(verifier: new GuardedMediaVerifier(guard, h.Verifier), decodes: guard);
        h.Work.IsDownloadJobPending = true;
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();
        var held = await h.JobAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(held.State, Is.EqualTo(DownloadState.Failed));
            Assert.That(held.Reason, Is.EqualTo(DownloadReason.CheckInterrupted));
            Assert.That(DownloadTexts.Reason(held.Reason, "YouTube"), Is.EqualTo("Проверка прервалась: приложение закрылось"));
            Assert.That(DownloadActions.For(held)[0], Is.EqualTo(DownloadAction.Retry));
            Assert.That(held.StagedFile, Is.EqualTo(staged));
            Assert.That(File.Exists(staged), Is.True, "the downloaded file is kept");
            Assert.That(h.Verifier.Calls, Is.EqualTo(1), "the held file is not decoded again by itself");
            Assert.That(h.Publishing.Requests, Is.Empty);
        });

        // A third start does not take it either.
        var later = Guard(dead);
        h.BuildRunner(verifier: new GuardedMediaVerifier(later, h.Verifier), decodes: later);
        await h.Coordinator.ReconcileAtStartAsync();
        await h.RunAsync();
        Assert.That(h.Verifier.Calls, Is.EqualTo(1));
        Assert.That((await h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.CheckInterrupted));

        // «Повторить» checks the kept file, without downloading it again.
        await h.Coordinator.RetryAsync(id);
        await h.RunAsync();
        Assert.Multiple(async () =>
        {
            Assert.That((await h.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
            Assert.That(h.Verifier.Calls, Is.EqualTo(2));
            Assert.That(h.Engine.Units, Has.Count.EqualTo(1), "nothing is downloaded again");
            Assert.That(later.IsHeld(staged!), Is.False);
            Assert.That(Guard(dead).IsHeld(staged!), Is.False);
        });
    }

    internal static DecodeGuard Guard(string directory) => new(directory, NullLogger<DecodeGuard>.Instance);

    internal static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
    }
}
