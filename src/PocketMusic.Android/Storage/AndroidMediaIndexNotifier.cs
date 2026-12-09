using Android.Content;
using Android.Media;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Tells the system media index that files were deleted, so other apps stop listing them.
/// </summary>
internal sealed class AndroidMediaIndexNotifier : IMediaIndexNotifier
{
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
}
