using System.Diagnostics;
using System.Net.NetworkInformation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Background;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Upgrades;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// The window of the app, for the ports that open a dialog or use the clipboard.
/// </summary>
internal sealed class WindowPorts(ILogger<WindowPorts> logger) : IShareText, ICopyText, IShareImage, ISourceLinkLauncher, IImagePicker, IAppLifecycle
{
    /// <summary>
    /// The window; set when it is made.
    /// </summary>
    public Window? Window { get; set; }

    /// <inheritdoc />
    public bool Share(string text)
    {
        // A desktop has no share sheet: the text goes to the clipboard.
        if (Window?.Clipboard is null)
            return false;
        _ = CopyAsync(text);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> CopyAsync(string text)
    {
        if (Window?.Clipboard is not { } clipboard)
            return false;
        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Another program may hold the clipboard.
            logger.LogWarning($"The text could not be copied ({exception.GetType().Name}).");
            return false;
        }
    }

    bool IShareImage.Share(string path)
    {
        if (Window is null)
            return false;
        _ = SaveAsync(path, "image/png");
        return true;
    }

    /// <inheritdoc />
    public void Open(Uri address)
    {
        if (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogWarning($"The browser could not be opened ({exception.GetType().Name}).");
        }
    }

    /// <summary>
    /// Asks where to put a file and copies it there.
    /// </summary>
    /// <param name="path">
    /// The file the app has made.
    /// </param>
    /// <param name="type">
    /// Its kind.
    /// </param>
    /// <returns>
    /// Whether the file was saved.
    /// </returns>
    public async Task<bool> SaveAsync(string path, string type)
    {
        if (Window?.StorageProvider is not { CanSave: true } storage)
            return false;
        try
        {
            using var target = await storage.SaveFilePickerAsync(new()
            {
                SuggestedFileName = Path.GetFileName(path),
                DefaultExtension = Path.GetExtension(path).TrimStart('.'),
                FileTypeChoices = [new(Path.GetExtension(path)) { MimeTypes = [type], Patterns = ["*" + Path.GetExtension(path)] }],
            }).ConfigureAwait(false);
            if (target is null)
                return false;
            await using var output = await target.OpenWriteAsync().ConfigureAwait(false);
            await using var input = File.OpenRead(path);
            await input.CopyToAsync(output).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The file could not be saved.");
            return false;
        }
    }

    /// <summary>
    /// Asks for the folder with the music.
    /// </summary>
    /// <param name="current">
    /// The folder chosen before.
    /// </param>
    /// <returns>
    /// The path, or <c>null</c> when nothing was chosen.
    /// </returns>
    public async Task<string?> PickFolderAsync(string? current)
    {
        if (Window?.StorageProvider is not { CanPickFolder: true } storage)
            return null;
        var start = current is not null && Directory.Exists(current)
            ? await storage.TryGetFolderFromPathAsync(current).ConfigureAwait(true)
            : await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Music).ConfigureAwait(true);
        var folders = await storage.OpenFolderPickerAsync(new() { SuggestedStartLocation = start }).ConfigureAwait(true);
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    /// <inheritdoc />
    public async Task<string?> PickCoverAsync(long playlist)
    {
        using var file = await PickImageAsync().ConfigureAwait(true);
        if (file is null)
            return null;
        var folder = Path.Combine(DesktopFolders.Find().Data, "playlist-covers");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{playlist}-{Guid.NewGuid():N}.jpg");
        await using var input = await file.OpenReadAsync().ConfigureAwait(false);
        using var bytes = new MemoryStream();
        await input.CopyToAsync(bytes).ConfigureAwait(false);
        return new SkiaThumbnailRenderer().TryRender(bytes.ToArray(), 1024, path) ? path : null;
    }

    /// <inheritdoc />
    public async Task<byte[]?> PickImageBytesAsync(int maxBytes)
    {
        using var file = await PickImageAsync().ConfigureAwait(true);
        if (file is null)
            return null;
        await using var input = await file.OpenReadAsync().ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        // One byte over the limit is enough for the caller to tell that the picture is too large.
        while (bytes.Length <= maxBytes && (read = await input.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            bytes.Write(buffer, 0, read);
        return bytes.ToArray();
    }

    /// <inheritdoc />
    public void MoveToBack()
    {
        // The window stays: it is closed by its own button.
    }

    private async Task<IStorageFile?> PickImageAsync()
    {
        if (Window?.StorageProvider is not { CanOpen: true } storage)
            return null;
        var files = await storage.OpenFilePickerAsync(new() { FileTypeFilter = [FilePickerFileTypes.ImageAll] }).ConfigureAwait(true);
        return files.Count > 0 ? files[0] : null;
    }
}

/// <summary>
/// The network of this computer. Whether it is paid by the volume is not known, so only a cable or Wi-Fi counts as free.
/// </summary>
internal sealed class DesktopNetwork : INetworkStatus, IDisposable
{
    private volatile bool _connected;
    private volatile bool _free;

    /// <summary>
    /// Begins to follow the network.
    /// </summary>
    public DesktopNetwork()
    {
        Read();
        NetworkChange.NetworkAddressChanged += OnChanged;
    }

    /// <inheritdoc />
    public bool IsConnected => _connected;

    /// <inheritdoc />
    public bool IsUnmetered => _connected && _free;

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public void Dispose() => NetworkChange.NetworkAddressChanged -= OnChanged;

    private void OnChanged(object? sender, EventArgs args)
    {
        var before = (_connected, _free);
        Read();
        if (before != (_connected, _free))
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Read()
    {
        // An interface without a gateway leads nowhere: the bridges of containers and virtual machines.
        var active = NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && item.GetIPProperties().GatewayAddresses.Count > 0)
            .Select(item => item.NetworkInterfaceType).ToList();
        _connected = active.Count > 0;
        _free = active.Any(type => type is not (NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 or NetworkInterfaceType.Ppp));
    }
}

/// <summary>
/// The conditions of background work on a computer: it has power and does not say how hot it is.
/// </summary>
/// <param name="storage">
/// The folder with the music.
/// </param>
/// <param name="playback">
/// The player.
/// </param>
/// <param name="network">
/// The network.
/// </param>
internal sealed class DesktopConditions(IStorageAccess storage, Lazy<Core.Playback.IPlaybackService> playback, INetworkStatus network)
    : IAnalysisConditions, IUpgradeConditions, IPowerStatus, IThermalStatus, ITrafficMeter
{
    /// <inheritdoc />
    public bool CanRead => storage is { HasCollectionAccess: true, IsMounted: true };

    /// <inheritdoc />
    public bool Hot => false;

    /// <inheritdoc />
    public bool Playing => playback.Value.State.IsPlaying;

    /// <inheritdoc />
    public bool Metered => !network.IsUnmetered;

    /// <inheritdoc />
    public UpgradeBlocker Blocker => !CanRead ? UpgradeBlocker.Access : !network.IsUnmetered ? UpgradeBlocker.Network : Playing ? UpgradeBlocker.Music : UpgradeBlocker.None;

    /// <inheritdoc />
    public event Action? Changed
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public bool IsCharging => true;

    /// <inheritdoc />
    public int? BatteryLevel => null;

    /// <inheritdoc />
    public bool IsSaving => false;

    /// <inheritdoc />
    public long? TotalBytes => null;

    /// <inheritdoc />
    public float? Headroom(TimeSpan forecast) => null;
}

/// <summary>
/// The analysis of the sound needs a native library that is built only for the phone. Its work is never started here; whoever
/// still asks gets a clear refusal.
/// </summary>
internal sealed class NoSoundAnalysis : IAudioAnalyzer, ICopyAudioAnalyzer, ISoundDecoder, IFragmentDecoder, IEmbeddingModel
{
    /// <inheritdoc />
    public SoundModelSpec Spec => DiscogsEffNet.Spec;

    /// <inheritdoc />
    public AudioMeasurements Analyze(string path, CancellationToken token) => throw Refused();

    /// <inheritdoc />
    public ComparedCopies Compare(string current, string candidate, CopyComparison comparison, DecodedCopy? decoded, Action checkpoint, CancellationToken token) =>
        throw Refused();

    /// <inheritdoc />
    public SoundPass Decode(string path, IReadOnlyList<SpectrogramRecipe> inputs, SoundMeasurements measure, SoundWindows? windows, CancellationToken token) =>
        throw Refused();

    /// <inheritdoc />
    public SoundPass Decode(FragmentMedia media, IReadOnlyList<SpectrogramRecipe> inputs, CancellationToken token) => throw Refused();

    /// <inheritdoc />
    public IEmbeddingSession Open(string directory) => throw Refused();

    private static NotSupportedException Refused() => new("The sound is not analysed on this device.");
}

/// <summary>
/// The tracks outside the collection without yt-dlp, which finds their streams: none of them plays, and nothing of them is kept.
/// </summary>
internal sealed class NoNetworkTracks : INetworkTrackCache, INetworkPrefetcher, INetworkStockFiller, INetworkTrackAccess
{
    /// <inheritdoc />
    public event Action? Changed
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public NetworkTrackRefusal Refusal => NetworkTrackRefusal.Off;

    /// <inheritdoc />
    public long CachedBytes(string id) => 0;

    /// <inheritdoc />
    public long? Length(string id) => null;

    /// <inheritdoc />
    public long? Missing(string id) => null;

    /// <inheritdoc />
    public bool IsWhole(string id) => false;

    /// <inheritdoc />
    public Task<bool> CopyAsync(string id, string path, CancellationToken token) => Task.FromResult(false);

    /// <inheritdoc />
    public void Remove(string id)
    {
    }

    /// <inheritdoc />
    public IReadOnlySet<string> Whole() => new HashSet<string>();

    /// <inheritdoc />
    public void Keep(IReadOnlyCollection<string> ids)
    {
    }

    /// <inheritdoc />
    public void Hold(string? current, string? next)
    {
    }

    /// <inheritdoc />
    public long Size() => 0;

    /// <inheritdoc />
    public long Clear() => 0;

    /// <inheritdoc />
    public void SetLimit(long bytes)
    {
    }

    /// <inheritdoc />
    public void Start(string id, long bytes)
    {
    }

    /// <inheritdoc />
    public void Stop()
    {
    }

    /// <inheritdoc />
    public Task<bool> FillAsync(string id, CancellationToken token, Func<bool> holds) => Task.FromResult(false);
}

/// <summary>
/// The things of a phone the shared code asks about and a computer does not have.
/// </summary>
internal sealed class NothingOfAPhone : IHaptics, IMediaIndexNotifier, IAccessibilityAnnouncer, IAccessibilityTimeouts, ISystemGestureInsets, ISystemPanels,
    IBackgroundRunner, IUpgradeScheduler, Core.Acquisition.IMaintenanceScheduler, Core.Acquisition.WishlistRecheck.IRecheckScheduler, IMotionPreferences
{
    /// <inheritdoc />
    public bool AnimationsEnabled => true;

    /// <inheritdoc />
    event Action? IMotionPreferences.Changed
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public GestureInsets Current => default;

    /// <inheritdoc />
    event EventHandler? ISystemGestureInsets.Changed
    {
        add { }
        remove { }
    }

    /// <inheritdoc />
    public bool IsScheduled => false;

    /// <inheritdoc />
    public void Perform(Haptic feedback)
    {
    }

    /// <inheritdoc />
    public void NotifyChanged(IReadOnlyList<string> paths)
    {
    }

    /// <inheritdoc />
    public void Announce(string message)
    {
    }

    /// <inheritdoc />
    public TimeSpan Recommended(TimeSpan normal) => normal;

    /// <inheritdoc />
    public void OpenNetworkSettings()
    {
    }

    /// <inheritdoc />
    public bool Run(BackgroundProcess process) => false;

    /// <inheritdoc />
    public void Schedule(TimeSpan delay)
    {
    }

    /// <inheritdoc />
    public void Schedule(Core.Acquisition.IMaintenanceWork work)
    {
    }

    /// <inheritdoc />
    public void Cancel()
    {
    }
}

/// <summary>
/// Reads the files the owner chose in a dialog, which come as addresses.
/// </summary>
internal sealed class DesktopImportStreams : IImportStreams
{
    private readonly LocalImportStreams _files = new();

    /// <inheritdoc />
    public Stream OpenRead(string reference) =>
        _files.OpenRead(Uri.TryCreate(reference, UriKind.Absolute, out var address) && address.IsFile ? address.LocalPath : reference);
}

/// <summary>
/// The diagnostics: the archive is saved where the owner says, never sent.
/// </summary>
internal sealed class DesktopDiagnostics(LibraryDbWriter writer, IBackupService backups, DiagnosticsArchive archive, InstalledVersion version,
    WindowPorts window, ILogger<DesktopDiagnostics> logger) : ISettingsDiagnostics, IDiagnosticsExport
{
    private readonly SemaphoreSlim _export = new(1, 1);

    /// <inheritdoc />
    public async Task ExportAsync(bool scrub, string? databaseReport = null)
    {
        if (!await _export.WaitAsync(0).ConfigureAwait(false))
            return;
        try
        {
            var schema = 0;
            IReadOnlyList<BackupPartStatus> status = [];
            try
            {
                schema = await writer.Database.ReadAsync(MigrationRunner.GetVersion).ConfigureAwait(false);
                status = await backups.GetStatusAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                logger.LogWarning(exception, "Some diagnostic metadata could not be read.");
            }

            // The report has the fields of a phone: the name of the system stands in the place of the maker.
            var info = new DiagnosticInfo(version.Name, version.Code, schema, Environment.OSVersion.VersionString, 0,
                System.Runtime.InteropServices.RuntimeInformation.OSDescription, "", [System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier],
                status.FirstOrDefault(part => part.Part == SnapshotPart.Open)?.ErrorCode,
                status.FirstOrDefault(part => part.Part == SnapshotPart.Private)?.ErrorCode, databaseReport, version.Commit);
            var path = await archive.BuildAsync(info, scrub).ConfigureAwait(false);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => window.SaveAsync(path, "application/zip")).ConfigureAwait(false);
            archive.Clean();
        }
        finally
        {
            _export.Release();
        }
    }

    /// <inheritdoc />
    public void Export(string report, bool hidePathsAndChannels = true) => _ = ExportAsync(hidePathsAndChannels, report);
}
