using Android.Content;
using PocketMusic.Core.DataSafety.Publishing;
using Android.OS;
using Android.Provider;
using Microsoft.Win32.SafeHandles;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using Uri = Android.Net.Uri;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Routes collection paths through the persisted document tree and private staging paths through the local file system.
/// </summary>
internal sealed class AndroidPublishFileSystem(Context context, AndroidStorageAccess storage, ReplacementJournal replacements, DocumentRenameJournal renames) : LocalFileSystem, IDocumentRenames
{
    private static readonly string[] Columns = ["document_id", "_display_name", "mime_type", "_size", "last_modified"];
    private readonly ContentResolver _resolver = context.ContentResolver!;
    private readonly Uri _tree = DocumentsContract.BuildTreeDocumentUri(DocumentPath.Authority, DocumentPath.RootId)!;

    private bool InTree(string path) => CollectionPaths.IsInside(Path.GetFullPath(path), storage.CollectionRoot);

    private string PrivatePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!CollectionPaths.IsInside(full, context.ApplicationInfo!.DataDir!))
            throw new UnauthorizedAccessException("Path writes are restricted to private app storage.");
        return full;
    }

    private Uri Document(string id) => DocumentsContract.BuildDocumentUriUsingTree(_tree, id)!;
    private readonly AsyncLocal<DocumentPath?> _pass = new();

    public override IDisposable BeginReadPass()
    {
        var previous = _pass.Value;
        _pass.Value = Walk();
        return new ReadPass(() => _pass.Value = previous);
    }

    private sealed class ReadPass(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    private DocumentPath Walk() => new(storage.CollectionRoot, QueryDirect, Children);
    private DocumentEntry? QueryDirect(string id)
    {
        try
        {
            using var uri = Document(id);
            return Query(uri, allowMissing: true).SingleOrDefault();
        }
        catch (Exception e) when ((e is UnauthorizedAccessException or DocumentIdRejectedException) && id != DocumentPath.RootId && storage.HasCollectionAccess)
        {
            // Some providers only accept IDs returned by listing their tree.
            throw new DocumentIdRejectedException(e);
        }
    }

    private DocumentEntry? Find(string path) => (_pass.Value ?? Walk()).Resolve(path);
    private DocumentEntry Require(string path) => Find(path) ?? throw new FileNotFoundException("Missing collection document.", path);
    public Uri MediaUri(string path) => Document(DocumentPath.DirectId(storage.CollectionRoot, path));

    internal Uri? ResolvePlaybackUri(Uri direct)
    {
        if (direct.Authority != DocumentPath.Authority || !DocumentsContract.IsDocumentUri(context, direct)) return null;
        var id = DocumentsContract.GetDocumentId(direct);
        var prefix = DocumentPath.RootId + "/";
        if (id?.StartsWith(prefix, StringComparison.Ordinal) != true) return null;
        var path = Path.Combine(storage.CollectionRoot, id[prefix.Length..]);
        try { return Walk().WalkTo(path) is { } entry ? Document(entry.Id) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private IReadOnlyList<DocumentEntry> Children(string id)
    {
        using var uri = DocumentsContract.BuildChildDocumentsUriUsingTree(_tree, id)!;
        return Query(uri);
    }

    private IReadOnlyList<DocumentEntry> Query(Uri uri, bool allowMissing = false)
    {
        try
        {
            using var cursor = _resolver.Query(uri, Columns, null, null, null);
            if (cursor is null)
            {
                if (allowMissing) return [];
                throw new IOException("Document listing failed.");
            }
            try
            {
                var rows = new List<DocumentEntry>();
                while (cursor.MoveToNext())
                    rows.Add(new DocumentEntry(cursor.GetString(0)!, cursor.GetString(1)!, cursor.GetString(2) == DocumentsContract.Document.MimeTypeDir,
                        cursor.GetLong(3), cursor.GetLong(4)));
                return rows;
            }
            finally
            {
                cursor.Close();
            }
        }
        catch (Java.IO.FileNotFoundException) when (allowMissing) { return []; }
        catch (Java.Lang.IllegalArgumentException e) when (allowMissing) { throw new DocumentIdRejectedException(e); }
        catch (Java.Lang.IllegalArgumentException e) { throw new IOException("The provider rejected the query.", e); }
        catch (Exception e) when (e is Java.Lang.IllegalStateException or Java.Lang.UnsupportedOperationException)
        {
            throw new IOException("The provider could not complete the document operation.", e);
        }
        catch (Java.IO.IOException e) { throw new IOException("The document could not be accessed.", e); }
        catch (Java.Lang.SecurityException e)
        {
            storage.CheckRejectedGrant();
            throw new UnauthorizedAccessException("Collection access was denied.", e);
        }
    }

    private T Provider<T>(Func<T> operation)
    {
        try { return operation(); }
        catch (Exception e) when (e is Java.Lang.IllegalStateException or Java.Lang.UnsupportedOperationException)
        {
            throw new IOException("The provider could not complete the document operation.", e);
        }
        catch (Java.IO.IOException e) { throw new IOException("The document could not be accessed.", e); }
        catch (Java.Lang.SecurityException e)
        {
            storage.CheckRejectedGrant();
            throw new UnauthorizedAccessException("Collection access was denied.", e);
        }
        catch (Java.Lang.IllegalArgumentException e) { throw new IOException("The provider rejected the document.", e); }
    }

    private string DisplayName(Uri document)
    {
        var rows = Provider(() => Query(document));
        return rows.Count == 1 ? rows[0].Name : throw new IOException("The provider did not return one document.");
    }

    private Uri Create(string path, string mime)
    {
        var parent = Document(Require(Path.GetDirectoryName(path)!).Id);
        var name = Path.GetFileName(path);
        var created = Provider(() => DocumentsContract.CreateDocument(_resolver, parent, mime, name)) ?? throw new IOException("Document creation failed.");
        var actual = DisplayName(created);
        if (actual == name) return created;
        Provider(() => DocumentsContract.DeleteDocument(_resolver, created));
        if (!DocumentRenameJournal.IsSuffixed(actual, name)) throw new DocumentNameRejectedException(name);
        throw new IOException("The document name is already in use.");
    }

    // A row whose file is nowhere has a path no storage can have.
    public override bool FileExists(string path) => !path.Contains('\0') && (InTree(path) ? Find(path) is { Directory: false } : base.FileExists(path));
    public override bool DirectoryExists(string path) => InTree(path) ? Find(path) is { Directory: true } : base.DirectoryExists(path);
    public override FileStamp? GetStamp(string path)
    {
        if (path.Contains('\0')) return null;
        if (!InTree(path)) return base.GetStamp(path);
        return Find(path) is { Directory: false } file ? new FileStamp(file.Size, file.Modified) : null;
    }

    public override IReadOnlyList<StorageEntry> List(string folder)
    {
        if (!InTree(folder)) return base.List(folder);
        return (_pass.Value ?? Walk()).ListDirectory(folder)
            .Where(d => d.Name is not ("." or "..") && Path.GetFileName(d.Name) == d.Name)
            .Select(d => new StorageEntry(Path.Combine(folder, d.Name), d.Directory, new FileStamp(d.Size, d.Modified))).ToList();
    }

    public override IEnumerable<string> EnumerateFiles(string folder)
    {
        if (!InTree(folder)) return base.EnumerateFiles(folder);
        return DirectoryExists(folder) ? Descendants(folder) : [];
    }

    private IEnumerable<string> Descendants(string folder)
    {
        foreach (var child in List(folder))
        {
            if (!child.IsDirectory) yield return child.Path;
            else foreach (var path in Descendants(child.Path)) yield return path;
        }
    }

    public override void CreateDirectory(string path)
    {
        if (!InTree(path)) { base.CreateDirectory(PrivatePath(path)); return; }
        if (DirectoryExists(path)) return;
        if (path == storage.CollectionRoot) throw new DirectoryNotFoundException(path);
        CreateDirectory(Path.GetDirectoryName(path)!);
        try { Create(path, DocumentsContract.Document.MimeTypeDir); }
        catch (IOException) when (DirectoryExists(path))
        {
            // Another publication created this level after our existence check.
        }
    }

    public override FileStream OpenRead(string path)
    {
        if (!InTree(path)) return base.OpenRead(path);
        if (storage.HasAudioPermission && Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".flac" or ".m4a" or ".ogg" or ".opus" or ".wav")
        {
            try { return base.OpenRead(path); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        }
        return Open(Document(Require(path).Id), "r", FileAccess.Read);
    }

    public override FileStream OpenWrite(string path, bool truncate = true)
    {
        if (!InTree(path)) return base.OpenWrite(PrivatePath(path), truncate);
        renames.BeforeMutation(this, path);
        replacements.BeforeMutation(this, path);
        var uri = Find(path) is { } file ? Document(file.Id)
            : truncate ? Create(path, "application/octet-stream") : throw new FileNotFoundException(null, path);
        return Open(uri, truncate ? "rwt" : "rw", FileAccess.ReadWrite);
    }

    public override FileStream OpenNew(string path)
    {
        if (!InTree(path)) return base.OpenNew(PrivatePath(path));
        renames.BeforeMutation(this, path);
        replacements.BeforeMutation(this, path);
        if (FileExists(path)) throw new IOException("The document already exists.");

        // When it cannot be opened, the empty document stays: nothing but its name would tell that it is ours.
        return Open(Create(path, "application/octet-stream"), "rw", FileAccess.ReadWrite);
    }

    public override void CopyNew(string source, string destination, Action created, CancellationToken cancellationToken)
    {
        if (!InTree(destination))
        {
            base.CopyNew(source, destination, created, cancellationToken);
            return;
        }

        using var input = OpenRead(source);
        using var output = OpenNew(destination);

        // Before the first byte goes into it. The document stays open until it is removed, so no other one can get its number.
        var own = IdentityOf(output);
        try
        {
            created();
            Pump(input, output, null, cancellationToken);
        }
        catch (Exception exception) when (own is not null && exception is IOException or UnauthorizedAccessException or System.OperationCanceledException)
        {
            RemoveOwn(destination, own!.Value);
            throw;
        }
    }

    private static DocumentIdentity? IdentityOf(FileStream created)
    {
        try
        {
            using var parcel = ParcelFileDescriptor.FromFd((int)created.SafeFileHandle.DangerousGetHandle());
            using var stat = global::Android.Systems.Os.Fstat(parcel!.FileDescriptor!)!;
            return new DocumentIdentity(stat.StDev, stat.StIno, stat.StSize);
        }
        catch (Exception exception) when (exception is global::Android.Systems.ErrnoException or Java.IO.IOException)
        {
            // Without its identity an unfinished copy stays.
            return null;
        }
    }

    // The document at this path goes only when it is the very one this process created there: a document ID is made of the path, so it does not tell.
    private void RemoveOwn(string path, DocumentIdentity own)
    {
        try
        {
            if (((IDocumentRenames)this).Identify(path) is { } now && now.Device == own.Device && now.Inode == own.Inode)
            {
                Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // It stays: nothing tells whose it is now.
        }
    }

    /// <summary>
    /// Opens a seekable collection document for a native decoder through the granted tree.
    /// The caller owns the returned descriptor.
    /// </summary>
    internal ParcelFileDescriptor OpenAudioDocument(string path)
    {
        if (InTree(path)) return OpenDescriptor(Document(Require(path).Id), "r");
        using var privateFile = new Java.IO.File(PrivatePath(path));
        return ParcelFileDescriptor.Open(privateFile, ParcelFileMode.ReadOnly) ?? throw new IOException("Cannot open staged audio.");
    }

    private ParcelFileDescriptor OpenDescriptor(Uri uri, string mode) =>
        Provider(() => _resolver.OpenFileDescriptor(uri, mode)) ?? throw new IOException("Cannot open the document.");

    private FileStream Open(Uri uri, string mode, FileAccess access)
    {
        using var parcel = OpenDescriptor(uri, mode);
        return new FileStream(new SafeFileHandle(parcel.DetachFd(), ownsHandle: true), access);
    }

    public override void Delete(string path)
    {
        if (!InTree(path)) { base.Delete(PrivatePath(path)); return; }
        renames.BeforeMutation(this, path);
        replacements.BeforeMutation(this, path);
        if (Find(path) is { Directory: false } entry && !Provider(() => DocumentsContract.DeleteDocument(_resolver, Document(entry.Id))))
            throw new IOException("Document deletion failed.");
    }

    public override void DeleteDirectoryIfEmpty(string path)
    {
        if (!InTree(path)) { base.DeleteDirectoryIfEmpty(PrivatePath(path)); return; }
        // SAF deletes folders recursively. Leave empty folders in place to avoid removing a concurrent Syncthing drop.
    }

    public override void Move(string from, string to)
    {
        if (!InTree(from) && !InTree(to)) { base.Move(PrivatePath(from), PrivatePath(to)); return; }
        if (!InTree(from) || !InTree(to)) throw new IOException("Cannot rename across storage providers.");
        if (Path.GetDirectoryName(from) != Path.GetDirectoryName(to))
            throw new IOException("Collection publication must rename within its destination directory.");
        renames.BeforeMutation(this, from, to);
        replacements.BeforeMutation(this, from, to);
        renames.Move(this, from, to);
    }

    public override void RecoverRename() => renames.Recover(this);

    DocumentIdentity? IDocumentRenames.Identify(string path)
    {
        if (Find(path) is not { Directory: false } entry) return null;
        using var parcel = Provider(() => _resolver.OpenFileDescriptor(Document(entry.Id), "r"))
            ?? throw new IOException("Cannot identify the document.");
        try
        {
            using var stat = global::Android.Systems.Os.Fstat(parcel.FileDescriptor!)!;
            return new DocumentIdentity(stat.StDev, stat.StIno, stat.StSize);
        }
        catch (global::Android.Systems.ErrnoException exception)
        {
            throw new IOException("Cannot identify the document.", exception);
        }
    }

    IEnumerable<string> IDocumentRenames.Siblings(string folder) =>
        DirectoryExists(folder) ? List(folder).Where(entry => !entry.IsDirectory).Select(entry => entry.Path) : [];

    string IDocumentRenames.Rename(string from, string to)
    {
        var doc = Document(Require(from).Id);
        var renamed = Provider(() => DocumentsContract.RenameDocument(_resolver, doc, Path.GetFileName(to)))
            ?? throw new IOException("Document rename failed.");
        return Path.Combine(Path.GetDirectoryName(to)!, DisplayName(renamed));
    }

    public override void Replace(string from, string to)
    {
        if (InTree(to) && InTree(from))
        {
            replacements.Replace(this, from, to);
            return;
        }
        if (InTree(to) || InTree(from)) throw new IOException("Cannot replace across storage providers.");
        base.Replace(PrivatePath(from), PrivatePath(to));
    }

    public override void Replace(string from, string to, string verifiedHash, string originalHash, Func<Action, bool>? exclusively = null)
    {
        if (InTree(from) && InTree(to))
            replacements.Replace(this, from, to, verifiedHash, originalHash, exclusively);
        else
            base.Replace(from, to, verifiedHash, originalHash, exclusively);
    }

    public override long GetFreeSpace(string path)
    {
        var current = Path.GetFullPath(path);
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent) current = parent;
        using var stat = new StatFs(current);
        return stat.AvailableBytes;
    }

    public override long GetTotalSpace(string path)
    {
        var current = Path.GetFullPath(path);
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent) current = parent;
        using var stat = new StatFs(current);
        return stat.TotalBytes;
    }
}
