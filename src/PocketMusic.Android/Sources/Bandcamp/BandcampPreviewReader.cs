using Com.Pocketmusic.Playback;
using Java.Util.Concurrent;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Sources.Bandcamp;

namespace PocketMusic.Android.Sources.Bandcamp;

internal sealed class BandcampPreviewFactory(BandcampClient client, ILogger<BandcampPreviewFactory> logger) : Java.Lang.Object, PlaybackSources.IPreviewFactory
{
    public PlaybackSources.IPreviewReader? CreateFor(global::Android.Net.Uri? uri) =>
        PreviewStreamPolicy.IsBandcamp(uri?.ToString()) ? new BandcampPreviewReader(client, logger) : null;
}

internal sealed class BandcampPreviewReader(BandcampClient client, ILogger logger) : Java.Lang.Object, PlaybackSources.IPreviewReader
{
    private readonly BandcampPreviewStream _stream = new(client);

    public long Open(string? address, long position, long length)
    {
        if (address is null)
            return -500;
        try { return WaitFor(_stream.OpenAsync(address, position, length)); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or Java.IO.InterruptedIOException))
        {
            logger.LogInformation("Bandcamp preview stream could not be opened ({Error}).", ex.GetType().Name);
            return -500;
        }
    }

    public int Read(byte[]? buffer, int offset, int length)
    {
        if (buffer is null)
            return -1;
        try { return WaitFor(_stream.ReadAsync(buffer.AsMemory(offset, length))); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            throw new Java.IO.IOException("Bandcamp preview stream interrupted.");
        }
    }

    public void Close() => _stream.Dispose();

    private T WaitFor<T>(Task<T> operation)
    {
        if (operation.IsCompleted)
            return operation.GetAwaiter().GetResult();

        // Media3 interrupts its Java loader on a seek or release. A managed wait would miss that interruption.
        var finished = new CountDownLatch(1);
        _ = operation.ContinueWith(task =>
        {
            _ = task.Exception;
            finished.CountDown();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            finished.Await();
            return operation.GetAwaiter().GetResult();
        }
        catch (Java.Lang.InterruptedException)
        {
            Close();
            throw new Java.IO.InterruptedIOException("Bandcamp preview load was cancelled.");
        }
    }
}
