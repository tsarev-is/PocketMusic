using Android.Content;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Import;

/// <summary>
/// Opens what the import was given: a <c>content://</c> address of another app through the content resolver, a path of the
/// phone's own storage as a file.
/// </summary>
public sealed class AndroidImportStreams : IImportStreams
{
    private readonly Context _context;
    private readonly IPublishFileSystem _local;

    /// <summary>
    /// Creates the opener.
    /// </summary>
    /// <param name="context">
    /// The application context.
    /// </param>
    public AndroidImportStreams(Context context, IPublishFileSystem files)
    {
        _context = context;
        _local = files;
    }

    /// <inheritdoc />
    public Stream OpenRead(string reference)
    {
        if (!reference.StartsWith("content://", StringComparison.Ordinal))
        {
            return _local.OpenRead(reference);
        }

        var uri = global::Android.Net.Uri.Parse(reference)
            ?? throw new IOException("The address is not valid.");
        return _context.ContentResolver?.OpenInputStream(uri)
            ?? throw new IOException("The sender gave no data.");
    }
}
