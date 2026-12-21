using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.Content;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Networking;
using PocketMusic.Settings;

namespace PocketMusic.Android.Diagnostics;

/// <summary>
/// Creates a local diagnostics archive and offers it through Android's share sheet.
/// </summary>
internal sealed class AndroidSettingsDiagnostics(Context context, LibraryDbWriter writer, IBackupService backups,
    DiagnosticsArchive archive, InstalledVersion version, TimeProvider clock, ILogger<AndroidSettingsDiagnostics> logger,
    ProcessExitLog exits, ConnectionRouteLog routes) : ISettingsDiagnostics
{
    /// <inheritdoc />
    public IReadOnlyList<ProcessExit> RecentExits() => exits.Recent();

    /// <inheritdoc />
    public event Action? ExitsChanged
    {
        add => exits.Changed += value;
        remove => exits.Changed -= value;
    }

    // A chooser result cannot reliably distinguish cancellation from handing the URI to a recipient.
    // Keep both for a bounded grace period so a recipient can open the URI after its activity starts.
    private static readonly TimeSpan ShareGracePeriod = TimeSpan.FromMinutes(30);
    private readonly SemaphoreSlim _export = new(1, 1);

    /// <inheritdoc />
    public async Task ExportAsync(bool scrub, string? databaseReport = null)
    {
        if (!await _export.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var schema = await ReadMetadataAsync(() => writer.Database.ReadAsync(MigrationRunner.GetVersion), 0).ConfigureAwait(false);
            var status = await ReadMetadataAsync(backups.GetStatusAsync, Array.Empty<BackupPartStatus>()).ConfigureAwait(false);
            var info = new DiagnosticInfo(version.Name, version.Code, schema, Build.VERSION.Release ?? "",
                (int)Build.VERSION.SdkInt, Build.Manufacturer ?? "", Build.Model ?? "", Build.SupportedAbis?.ToArray() ?? [],
                status.FirstOrDefault(part => part.Part == SnapshotPart.Open)?.ErrorCode,
                status.FirstOrDefault(part => part.Part == SnapshotPart.Private)?.ErrorCode, databaseReport, version.Commit);
            routes.Write();
            var path = await archive.BuildAsync(info, scrub).ConfigureAwait(false);
            try
            {
                await LaunchOnMainThreadAsync(path).ConfigureAwait(false);
                _ = CleanAfterGracePeriodAsync();
            }
            catch
            {
                Delete(() => File.Delete(path));
                throw;
            }
        }
        finally
        {
            _export.Release();
        }
    }

    private async Task LaunchOnMainThreadAsync(string path)
    {
        using var handler = new Handler(Looper.MainLooper!);
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!handler.Post(() =>
        {
            try
            {
                using var file = new Java.IO.File(path);
                using var uri = FileProvider.GetUriForFile(context, context.PackageName + ".diagnostics", file);
                using var send = new Intent(Intent.ActionSend);
                send.SetType("application/zip");
                send.PutExtra(Intent.ExtraStream, uri);
                send.ClipData = ClipData.NewRawUri("PocketMusic", uri);
                send.AddFlags(ActivityFlags.GrantReadUriPermission);
                using var chooser = Intent.CreateChooser(send, (string?)null)!;
                chooser.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
                context.StartActivity(chooser);
                launched.SetResult();
            }
            catch (Exception exception)
            {
                launched.SetException(exception);
            }
        }))
        {
            throw new InvalidOperationException("The Android main looper could not launch the diagnostics share sheet.");
        }
        await launched.Task.ConfigureAwait(false);
    }

    private async Task<T> ReadMetadataAsync<T>(Func<Task<T>> read, T fallback)
    {
        try { return await read().ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Some diagnostic metadata could not be read.");
            return fallback;
        }
    }

    /// <summary>
    /// Prunes expired archives at startup and revisits any still within their grace period.
    /// </summary>
    internal void CleanAtStartup()
    {
        CleanExpired();
        _ = CleanAfterGracePeriodAsync();
    }

    private async Task CleanAfterGracePeriodAsync()
    {
        await Task.Delay(ShareGracePeriod, clock).ConfigureAwait(false);
        CleanExpired();
    }

    private void CleanExpired() => Delete(() => archive.Clean(clock.GetUtcNow() - ShareGracePeriod));

    private void Delete(Action action)
    {
        try { action(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "A temporary diagnostics export could not be removed.");
        }
    }

    /// <summary>
    /// Reads the version and version code of the installed package and the commit the build wrote into the assembly.
    /// </summary>
    internal static InstalledVersion ReadVersion(Context context)
    {
        using var info = context.PackageManager!.GetPackageInfo(context.PackageName!, PackageManager.PackageInfoFlags.Of(0L));
        return new InstalledVersion(info?.VersionName ?? "", info?.LongVersionCode ?? 0,
            System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(typeof(MainApplication).Assembly)
                .FirstOrDefault(a => a.Key == "Commit")?.Value);
    }
}
