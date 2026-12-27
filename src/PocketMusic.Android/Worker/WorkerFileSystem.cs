using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Microsoft.Win32.SafeHandles;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using Environment = Android.OS.Environment;

namespace PocketMusic.Android.Worker;

/// <summary>
/// Opens files for reading in the worker. It knows only the plain ways: a file that needs another one is read by the app, through
/// <see cref="Storage.AndroidPublishFileSystem"/>.
/// </summary>
internal sealed class WorkerFileSystem(Context context) : LocalFileSystem
{
    private readonly string _root = Path.Combine(Environment.GetExternalStoragePublicDirectory(Environment.DirectoryMusic)!.AbsolutePath, "PocketMusic");
    private readonly global::Android.Net.Uri _tree = DocumentsContract.BuildTreeDocumentUri(DocumentPath.Authority, DocumentPath.RootId)!;

    public override FileStream OpenRead(string path)
    {
        if (!CollectionPaths.IsInside(Path.GetFullPath(path), _root))
        {
            return base.OpenRead(path);
        }

        if (context.CheckSelfPermission(global::Android.Manifest.Permission.ReadMediaAudio) == Permission.Granted)
        {
            try
            {
                return base.OpenRead(path);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
            {
            }
        }

        using var document = DocumentsContract.BuildDocumentUriUsingTree(_tree, DocumentPath.DirectId(_root, path))!;
        using var parcel = context.ContentResolver!.OpenFileDescriptor(document, "r") ?? throw new IOException("Cannot open the document.");
        return new FileStream(new SafeFileHandle(parcel.DetachFd(), ownsHandle: true), FileAccess.Read);
    }
}
