using Android.Content;
using Android.OS;
using Android.OS.Storage;
using Android.Provider;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Migrations;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// The persisted collection tree grant and the shared storage state; <see cref="Refresh"/> is called
/// whenever the activity resumes, so a return from the system screen is noticed without a tap.
/// </summary>
internal sealed class AndroidStorageAccess : IStorageAccess
{
    internal const int TreeRequest = 5101;
    private const ActivityFlags GrantFlags = ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission;

    private volatile bool _awaitingUpgradeGrant;
    private readonly Context _context;
    private readonly ILogger<AndroidStorageAccess> _logger;
    private readonly Lock _lock = new();
    private volatile bool _access;
    private volatile bool _mounted;

    public AndroidStorageAccess(Context context, LibraryDatabase database, ILogger<AndroidStorageAccess> logger)
    {
        _context = context;
        _logger = logger;
        var music = global::Android.OS.Environment.GetExternalStoragePublicDirectory(global::Android.OS.Environment.DirectoryMusic)!;
        CollectionRoot = Path.Combine(music.AbsolutePath, "PocketMusic");
        EnsureFolders();
        _access = ReadAccess();
        // Android resolves and stats the primary storage path when asked for its
        // state. Playback reads this property on the main looper every second.
        var manager = (StorageManager)context.GetSystemService(Context.StorageService)!;
        manager.RegisterStorageVolumeCallback(context.MainExecutor!, new VolumeCallback(this));
        lock (_lock) _mounted = ReadMounted();
        if (!_access)
        {
            try
            {
                _awaitingUpgradeGrant = UpgradeDatabasePreview.RequiresFolderGrant(database);
            }
            catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
            {
                _awaitingUpgradeGrant = true;
                _logger.LogWarning(exception, "Could not read the library version before the collection folder grant.");
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool HasCollectionAccess => _access;

    /// <inheritdoc />
    public bool IsMounted => _mounted;

    /// <inheritdoc />
    public string CollectionRoot { get; }

    /// <inheritdoc />
    public bool AwaitingUpgradeGrant => _awaitingUpgradeGrant;

    /// <inheritdoc />
    public bool WrongFolderSelected { get; private set; }

    /// <inheritdoc />
    public bool HasAudioPermission => _context.CheckSelfPermission(global::Android.Manifest.Permission.ReadMediaAudio)
        == global::Android.Content.PM.Permission.Granted;

    /// <inheritdoc />
    public void RequestAccess()
    {
        EnsureFolders();
        WrongFolderSelected = false;
        using var intent = new Intent(Intent.ActionOpenDocumentTree);
        intent.PutExtra(DocumentsContract.ExtraInitialUri, DocumentsContract.BuildDocumentUri(DocumentPath.Authority, DocumentPath.RootId));
        intent.AddFlags(GrantFlags | ActivityFlags.GrantPersistableUriPermission | ActivityFlags.GrantPrefixUriPermission);
        try
        {
            if (MainActivity.Current is { } activity)
            {
                activity.StartActivityForResult(intent, TreeRequest);
                return;
            }
            _logger.LogWarning("No activity is available to request the collection folder.");
        }
        catch (ActivityNotFoundException exception)
        {
            _logger.LogWarning(exception, "The system folder picker is unavailable.");
        }
        Refresh();
    }

    internal void Complete(Intent? result)
    {
        if (result?.Data is { } tree)
        {
            WrongFolderSelected = !DocumentPath.IsCollectionTree(tree.ToString());
            var resolver = _context.ContentResolver!;
            var flags = result.Flags & GrantFlags;
            try
            {
                if (!WrongFolderSelected && flags == GrantFlags)
                    resolver.TakePersistableUriPermission(tree, flags);
                else if (WrongFolderSelected && resolver.PersistedUriPermissions.Any(p => tree.Equals(p.Uri)))
                    resolver.ReleasePersistableUriPermission(tree, flags);
            }
            catch (Java.Lang.SecurityException exception)
            {
                _logger.LogWarning(exception, "The folder grant could not be saved.");
            }
        }
        Refresh();
    }

    private void EnsureFolders()
    {
        try
        {
            foreach (var name in new[] { "Library", "Inbox", "Playlists", ".backup" })
                Directory.CreateDirectory(Path.Combine(CollectionRoot, name));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Could not prepare the collection folders for the picker.");
        }
    }

    /// <summary>
    /// Re-reads the permission and the storage state and raises <see cref="Changed"/>.
    /// </summary>
    public void Refresh()
    {
        var access = ReadAccess();
        lock (_lock)
        {
            var mounted = ReadMounted();
            if (access != _access || mounted != _mounted)
            {
                _logger.LogInformation("Storage access {Access}, mounted {Mounted}.", access, mounted);
            }

            if (access) _awaitingUpgradeGrant = false;
            _access = access;
            _mounted = mounted;
        }

        // Raised on every resume: a return from the system screen must be answered even when nothing changed.
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void CheckRejectedGrant()
    {
        if (!HasCollectionAccess || ReadAccess()) return;
        Refresh();
    }

    private bool ReadAccess()
    {
        return _context.ContentResolver!.PersistedUriPermissions.Any(p => p.IsReadPermission && p.IsWritePermission && DocumentPath.IsCollectionTree(p.Uri?.ToString()));
    }

    private sealed class VolumeCallback(AndroidStorageAccess owner) : StorageManager.StorageVolumeCallback
    {
        public override void OnStateChanged(StorageVolume volume)
        {
            if (!volume.IsPrimary) return;
            var mounted = IsReadable(volume.State);
            lock (owner._lock)
            {
                if (owner._mounted == mounted) return;
                owner._mounted = mounted;
            }
            owner.Changed?.Invoke(owner, EventArgs.Empty);
        }
    }

    private static bool IsReadable(string? state) =>
        state is global::Android.OS.Environment.MediaMounted or global::Android.OS.Environment.MediaMountedReadOnly;

    private static bool ReadMounted()
    {
        var state = global::Android.OS.Environment.ExternalStorageState;
        return IsReadable(state);
    }
}
