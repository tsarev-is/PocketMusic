using Android.Content;
using Android.OS;
using AndroidSettingsApi = global::Android.Provider.Settings;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Storage;

/// <summary>
/// "All files access" (<c>MANAGE_EXTERNAL_STORAGE</c>) and the shared storage state; <see cref="Refresh"/> is called
/// whenever the activity resumes, so a return from the system screen is noticed without a tap.
/// </summary>
internal sealed class AndroidStorageAccess : IStorageAccess
{
    private readonly Context _context;
    private readonly ILogger<AndroidStorageAccess> _logger;
    private readonly Lock _lock = new();
    private bool _access;
    private bool _mounted;

    public AndroidStorageAccess(Context context, ILogger<AndroidStorageAccess> logger)
    {
        _context = context;
        _logger = logger;
        var music = global::Android.OS.Environment.GetExternalStoragePublicDirectory(global::Android.OS.Environment.DirectoryMusic)!;
        CollectionRoot = Path.Combine(music.AbsolutePath, "PocketMusic");
        _access = ReadAccess();
        _mounted = ReadMounted();
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    /// <remarks>
    /// Read live, not cached until the next resume: the scanner rechecks it before every write.
    /// </remarks>
    public bool HasAllFilesAccess => ReadAccess();

    /// <inheritdoc />
    public bool IsMounted => ReadMounted();

    /// <inheritdoc />
    public string CollectionRoot { get; }

    /// <inheritdoc />
    public void RequestAccess()
    {
        var uri = global::Android.Net.Uri.Parse("package:" + _context.PackageName);
        var intent = new Intent(AndroidSettingsApi.ActionManageAppAllFilesAccessPermission, uri).AddFlags(ActivityFlags.NewTask);
        try
        {
            _context.StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
            // Some firmware has no per-app screen: the general list of apps with "All files access".
            _logger.LogWarning("The per-app All files access screen is missing; opening the general list.");
            _context.StartActivity(new Intent(AndroidSettingsApi.ActionManageAllFilesAccessPermission).AddFlags(ActivityFlags.NewTask));
        }
    }

    /// <summary>
    /// Re-reads the permission and the storage state and raises <see cref="Changed"/>.
    /// </summary>
    public void Refresh()
    {
        var access = ReadAccess();
        var mounted = ReadMounted();
        lock (_lock)
        {
            if (access != _access || mounted != _mounted)
            {
                _logger.LogInformation("Storage access {Access}, mounted {Mounted}.", access, mounted);
            }

            _access = access;
            _mounted = mounted;
        }

        // Raised on every resume: a return from the system screen must be answered even when nothing changed.
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool ReadAccess()
    {
        return global::Android.OS.Environment.IsExternalStorageManager;
    }

    private static bool ReadMounted()
    {
        var state = global::Android.OS.Environment.ExternalStorageState;
        return state is global::Android.OS.Environment.MediaMounted or global::Android.OS.Environment.MediaMountedReadOnly;
    }
}
