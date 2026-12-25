using Android.App;
using Android.Media;
using Android.OS;
using Com.Pocketmusic.Playback;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Sync;

namespace PocketMusic.Android.Playback;

/// <summary>
/// The paired computers as outputs of the system: they stand in its output switcher beside the speaker and the headphones, each with a volume of its own.
/// </summary>
[Service(Name = "com.pocketmusic.playback.ComputerRouteService", Exported = true, Enabled = false)]
[IntentFilter([ServiceInterface], Categories = ["android.media.MediaRoute2ProviderService.SELF_SCAN_ONLY"])]
internal sealed class ComputerRouteService : MediaRoute2ProviderService
{
    private ComputerRouting _routing = null!;
    private RemotePlayback _remote = null!;
    private ILogger _logger = null!;
    private (string Id, string Computer)? _session;
    private int _volume;

    // The app itself may let go of a computer; what the system asks for is told to it by the answer.
    private bool _isAsked;

    /// <inheritdoc/>
    public override void OnCreate()
    {
        base.OnCreate();
        var services = MainApplication.Services;
        _routing = services.GetRequiredService<ComputerRouting>();
        _remote = services.GetRequiredService<RemotePlayback>();
        _logger = services.GetRequiredService<ILogger<ComputerRouteService>>();
        _routing.Changed += Offer;
        _remote.Changed += Follow;
        Offer();
        _routing.Refresh();
    }

    /// <inheritdoc/>
    public override void OnDestroy()
    {
        _routing.Changed -= Offer;
        _remote.Changed -= Follow;
        base.OnDestroy();
    }

    private void Offer() => NotifyRoutes([.. _routing.Computers.Select(computer =>
    {
        using var builder = new MediaRoute2Info.Builder(computer.Id, computer.Name);
        return builder.AddFeature(ComputerRouting.Feature)
            .SetType(OperatingSystem.IsAndroidVersionAtLeast(35) ? MediaRoute2Type.RemoteComputer : MediaRoute2Type.RemoteSpeaker)
            .SetDescription("Pocket Music").SetVisibilityRestricted([PackageName!])
            .SetVolumeHandling((int)MediaRoute2InfoPlaybackVolume.Variable).SetVolumeMax(RemotePlayer.MaxVolume).SetVolume(_remote.Chosen?.Id == computer.Id ? Volume : 0).Build();
    })]);

    private int Volume => (int)System.Math.Round(_remote.Volume * RemotePlayer.MaxVolume);

    private RoutingSessionInfo Describe(string id, string computer)
    {
        using var builder = new RoutingSessionInfo.Builder(id, PackageName!);
        builder.AddSelectedRoute(computer).SetName(_routing.Computers.FirstOrDefault(c => c.Id == computer)?.Name)
            .SetVolumeHandling((int)MediaRoute2InfoPlaybackVolume.Variable).SetVolumeMax(RemotePlayer.MaxVolume).SetVolume(_volume = Volume);
        foreach (var other in _routing.Computers.Where(c => c.Id != computer))
            builder.AddTransferableRoute(other.Id);
        return builder.Build();
    }

    // What happened elsewhere: the volume was turned there, or the phone let go of the computer.
    private void Follow()
    {
        if (_isAsked || _session is not { } session)
            return;
        if (_remote.Chosen?.Id != session.Computer)
        {
            _session = null;
            NotifySessionReleased(session.Id);
        }
        else if (_volume != Volume)
        {
            // The switcher reads the volume of the device, the volume keys the one of the session.
            Offer();
            NotifySessionUpdated(Describe(session.Id, session.Computer));
        }
    }

    /// <inheritdoc/>
    public override async void OnCreateSession(long requestId, string packageName, string routeId, Bundle? sessionHints)
    {
        // A way the app asked for itself moves no music: the computer plays already, or it was let go of meanwhile.
        if (packageName != PackageName || !(_routing.TakeAsked(routeId) ? _remote.Chosen?.Id == routeId : await ChooseAsync(routeId)))
        {
            NotifyRequestFailed(requestId, (int)(packageName == PackageName ? MediaRoute2ProviderServiceReason.NetworkError : MediaRoute2ProviderServiceReason.Rejected));
            return;
        }

        var former = _session;
        var id = Guid.NewGuid().ToString("N");
        _session = (id, routeId);
        Offer();
        NotifySessionCreated(requestId, Describe(id, routeId));
        if (former is { } old)
            NotifySessionReleased(old.Id);
    }

    /// <inheritdoc/>
    public override async void OnTransferToRoute(long requestId, string sessionId, string routeId)
    {
        if (_session?.Id != sessionId || !await ChooseAsync(routeId))
        {
            NotifyRequestFailed(requestId, (int)MediaRoute2ProviderServiceReason.NetworkError);
            Follow();
            return;
        }

        _session = (sessionId, routeId);
        Offer();
        NotifySessionUpdated(Describe(sessionId, routeId));
    }

    /// <inheritdoc/>
    public override async void OnReleaseSession(long requestId, string sessionId)
    {
        if (_session?.Id != sessionId)
            return;
        _session = null;
        NotifySessionReleased(sessionId);
        // Whoever only stops the music does not want it from the speaker of the phone.
        await ChooseAsync(null, _routing.TakeReturn());
    }

    private async Task<bool> ChooseAsync(string? computer, bool goesOn = true)
    {
        _isAsked = true;
        try
        {
            // It goes on on the main thread, like every call of the system here.
            return await _remote.ChooseAsync(computer, goesOn) && _remote.Chosen?.Id == computer;
        }
        catch (System.Exception exception) when (exception is not System.OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The music could not go to another device.");
            return false;
        }
        finally
        {
            _isAsked = false;
        }
    }

    /// <inheritdoc/>
    public override void OnSelectRoute(long requestId, string sessionId, string routeId) => NotifyRequestFailed(requestId, (int)MediaRoute2ProviderServiceReason.InvalidCommand);

    /// <inheritdoc/>
    public override void OnDeselectRoute(long requestId, string sessionId, string routeId) => NotifyRequestFailed(requestId, (int)MediaRoute2ProviderServiceReason.InvalidCommand);

    /// <inheritdoc/>
    public override void OnSetRouteVolume(long requestId, string routeId, int volume) => Turn(volume);

    /// <inheritdoc/>
    public override void OnSetSessionVolume(long requestId, string sessionId, int volume) => Turn(volume);

    private void Turn(int volume) => _ = _remote.SetVolumeAsync((double)volume / RemotePlayer.MaxVolume);
}
