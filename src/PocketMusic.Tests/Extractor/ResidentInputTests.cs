using System.Text;
using PocketMusic.Core.Extractor;

namespace PocketMusic.Tests.Extractor;

/// <summary>
/// The standard input of the resident extractor: a large answer that Python does not read blocks its write, ending the process must not
/// wait for that write, and the handle of the process is let go only after it.
/// </summary>
public sealed class ResidentInputTests
{
    [Test]
    public async Task EndingTheProcessDoesNotWaitForAWriteThatBlocks()
    {
        using var writing = new ManualResetEventSlim();
        using var ended = new ManualResetEventSlim();
        var input = new ResidentInput(_ =>
        {
            // A full pipe: the write returns only when the process has ended, with a broken pipe.
            writing.Set();
            ended.Wait();
            throw new IOException("Broken pipe.");
        }, ended.Set);
        var answer = Task.Run(() => input.Send(new string('x', 3_000_000)));
        Assert.That(writing.Wait(TimeSpan.FromSeconds(20)), Is.True);

        var killing = Task.Run(input.Kill);

        Assert.That(killing.Wait(TimeSpan.FromSeconds(5)), Is.True, "the end of the process does not wait for the write");
        Assert.That(ended.IsSet, Is.True);
        Assert.ThrowsAsync<IOException>(() => answer.WaitAsync(TimeSpan.FromSeconds(20)));
        await killing;
    }

    [Test]
    public async Task TheHandleOfTheProcessIsLetGoOnlyAfterTheWriteThatUsesIt()
    {
        using var writing = new ManualResetEventSlim();
        using var flushed = new ManualResetEventSlim();
        var handle = "open";
        var input = new ResidentInput(_ =>
        {
            writing.Set();
            flushed.Wait();
            Assert.That(handle, Is.EqualTo("open"), "the write still has the handle");
        }, () => { });
        var answer = Task.Run(() => input.Send("{\"output\": \"…\"}"));
        Assert.That(writing.Wait(TimeSpan.FromSeconds(20)), Is.True);

        input.Kill();
        input.Release(() => handle = "released");
        Assert.That(handle, Is.EqualTo("open"));
        flushed.Set();
        await answer.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.That(handle, Is.EqualTo("released"));
        Assert.Throws<IOException>(() => input.Send("{\"args\": []}"));
    }

    [Test]
    public void AHandleNotInUseIsLetGoAtOnceAndADisposedOneEndsTheWriteLikeABrokenPipe()
    {
        var released = false;
        var idle = new ResidentInput(_ => { }, () => { });
        idle.Release(() => released = true);
        Assert.That(released, Is.True);

        var disposed = new ResidentInput(_ => throw new ObjectDisposedException("Java.Lang.Process"), () => { });

        Assert.That(Assert.Throws<IOException>(() => disposed.Send("{\"args\": []}"))!.InnerException, Is.InstanceOf<ObjectDisposedException>());
    }

    [Test]
    public void AnEndedProcessTakesNoLineAndEndsOnce()
    {
        var written = new List<string>();
        var kills = 0;
        var input = new ResidentInput(bytes => written.Add(Encoding.UTF8.GetString(bytes)), () => kills++);

        input.Send("{\"args\": []}");
        input.Kill();
        input.Kill();

        Assert.Throws<IOException>(() => input.Send("{\"output\": \"\"}"));
        Assert.That((written.Single(), kills), Is.EqualTo(("{\"args\": []}\n", 1)));
    }
}
