using Android.Content;
using Android.Media;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Tells the system media index that files were added or deleted, so other apps list them right; the awaited form returns
/// when the system reports the scan as done.
/// </summary>
internal sealed class AndroidMediaIndexNotifier : IAcknowledgedMediaIndexNotifier
{
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(30);

    private readonly Context _context;

    public AndroidMediaIndexNotifier(Context context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public void NotifyChanged(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0)
        {
            MediaScannerConnection.ScanFile(_context, paths.ToArray(), null, null);
        }
    }

    /// <inheritdoc />
    public async Task<bool> NotifyChangedAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return true;
        }

        var listener = new ScanListener(paths.Count);
        MediaScannerConnection.ScanFile(_context, paths.ToArray(), null, listener);
        var finished = await Task.WhenAny(listener.Done, Task.Delay(ScanTimeout)).ConfigureAwait(false);
        return finished == listener.Done;
    }

    private sealed class ScanListener : Java.Lang.Object, MediaScannerConnection.IOnScanCompletedListener
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _left;

        public ScanListener(int count)
        {
            _left = count;
        }

        public Task Done => _done.Task;

        public void OnScanCompleted(string? path, global::Android.Net.Uri? uri)
        {
            if (Interlocked.Decrement(ref _left) <= 0)
            {
                _done.TrySetResult();
            }
        }
    }
}
