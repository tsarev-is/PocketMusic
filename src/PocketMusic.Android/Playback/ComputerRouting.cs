using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Sync;

namespace PocketMusic.Android.Playback;

/// <summary>
/// The paired computers in the output switcher of the system: this class says that the app looks for them, <see cref="ComputerRouteService"/> offers them.
/// </summary>
/// <remarks>
/// Without a paired computer the service is off and the system never starts it.
/// </remarks>
internal sealed class ComputerRouting
{
    /// <summary>
    /// What only the computers can do, so that no cast device of another app gets into the list.
    /// </summary>
    internal const string Feature = "com.pocketmusic.feature.COMPUTER";

    private readonly Context _context;
    private readonly RemotePlayback _remote;
    private readonly ILogger<ComputerRouting> _logger;
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly Transfers _transfers;
    private readonly Routes _routes;
    private MediaRouter2? _router;

    // The computer the app itself has asked the system to route to.
    private string? _asked;

    // The owner has chosen this phone, and the way to the computer is about to be closed.
    private bool _returns;

    /// <summary>
    /// Initializes a new instance of the <see cref="ComputerRouting"/> class.
    /// </summary>
    /// <param name="context">
    /// The app.
    /// </param>
    /// <param name="remote">
    /// The remote control.
    /// </param>
    /// <param name="logger">
    /// Logger.
    /// </param>
    public ComputerRouting(Context context, RemotePlayback remote, ILogger<ComputerRouting> logger)
    {
        (_context, _remote, _logger) = (context, remote, logger);
        (_transfers, _routes) = (new(this), new(this));
        remote.Changed += Match;
    }

    /// <summary>
    /// Raised on the main thread when the computers are others.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Raised on the main thread when <see cref="ControllerId"/> changed.
    /// </summary>
    public event Action? Transferred;

    /// <summary>
    /// Gets the paired computers.
    /// </summary>
    public IReadOnlyList<SyncDevice> Computers { get; private set; } = [];

    /// <summary>
    /// Gets the ID under which the system knows the way to the chosen computer; the notification names the computer by it.
    /// </summary>
    public string? ControllerId { get; private set; }

    /// <summary>
    /// Reads the paired computers anew.
    /// </summary>
    public async void Refresh()
    {
        try
        {
            var computers = await _remote.DevicesAsync().ConfigureAwait(false);
            _handler.Post(() => Offer(computers));
        }
        catch (Exception exception) when (exception is not System.OutOfMemoryException)
        {
            _logger.LogWarning(exception, "The paired computers could not be read.");
        }
    }

    private void Offer(IReadOnlyList<SyncDevice> computers)
    {
        if (computers.Select(c => (c.Id, c.Name)).SequenceEqual(Computers.Select(c => (c.Id, c.Name))))
            return;
        Computers = computers;
        try
        {
            using var service = new ComponentName(_context, Java.Lang.Class.FromType(typeof(ComputerRouteService)));
            _context.PackageManager!.SetComponentEnabledSetting(service, computers.Count > 0 ? ComponentEnabledState.Enabled : ComponentEnabledState.Default,
                ComponentEnableOption.DontKillApp);
            if (computers.Count > 0 && _router is null && MediaRouter2.GetInstance(_context) is { } router)
            {
                // The speaker of the phone must be wanted too: without it the switcher offers no way back from a computer.
                using var wanted = new RouteDiscoveryPreference.Builder([Feature, MediaRoute2Info.FeatureLiveAudio], false).Build();
                router.RegisterRouteCallback(_context.MainExecutor!, _routes, wanted);
                router.RegisterTransferCallback(_context.MainExecutor!, _transfers);
                _router = router;
            }
            else if (computers.Count == 0 && _router is { } former)
            {
                former.UnregisterRouteCallback(_routes);
                former.UnregisterTransferCallback(_transfers);
                _router = null;
            }
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _logger.LogWarning(exception, "The computers could not be offered to the system.");
        }

        Changed?.Invoke();
    }

    private void Follow(string? controller)
    {
        if (ControllerId == controller)
            return;
        ControllerId = controller;
        Transferred?.Invoke();
    }

    /// <summary>
    /// Tells whether a way to a computer was asked for by the app, because that computer is shown already. It is told once.
    /// </summary>
    /// <param name="computer">
    /// The computer.
    /// </param>
    /// <returns>
    /// Whether no music is to be moved for it.
    /// </returns>
    internal bool TakeAsked(string computer)
    {
        var isAsked = _asked == computer;
        _asked = null;
        return isAsked;
    }

    /// <summary>
    /// Tells whether the way to a computer is closed because the owner chose this phone, and not only because it was stopped. It is told once.
    /// </summary>
    /// <returns>
    /// Whether the music goes on here.
    /// </returns>
    internal bool TakeReturn()
    {
        var returns = _returns;
        _returns = false;
        return returns;
    }

    // A computer that is shown because it plays must be the output for the system too: its switcher is the way back to the phone.
    private void Match()
    {
        if (!_remote.IsFollowing || _remote.Chosen is not { } computer)
        {
            _asked = null;
            return;
        }

        // Paired a moment ago: the system does not know it yet.
        if (!Computers.Any(known => known.Id == computer.Id))
            Refresh();
        if (ControllerId is not null || _asked is not null || _router is null)
            return;
        try
        {
            // The system puts the name of the service before the ID.
            if (_router.Routes.FirstOrDefault(route => route.Id.EndsWith(computer.Id, StringComparison.Ordinal)) is not { } way)
                return;
            _asked = computer.Id;
            _router.TransferTo(way);
        }
        catch (Java.Lang.RuntimeException exception)
        {
            _asked = null;
            _logger.LogWarning(exception, "The system could not be told of the computer that plays.");
        }
    }

    private sealed class Routes(ComputerRouting owner) : MediaRouter2.RouteCallback
    {
        public override void OnRoutesUpdated(IList<MediaRoute2Info> routes) => owner.Match();
    }

    private sealed class Transfers(ComputerRouting owner) : MediaRouter2.TransferCallback
    {
        public override void OnTransfer(MediaRouter2.RoutingController oldController, MediaRouter2.RoutingController newController)
        {
            owner._returns = !IsHere(oldController) && IsHere(newController);
            // Left alone the way to the computer would be closed only half a minute later, and the computer would play on until then.
            if (!IsHere(oldController) && !oldController.IsReleased)
                oldController.Release();
            owner.Follow(IsHere(newController) ? null : newController.Id);
        }

        private static bool IsHere(MediaRouter2.RoutingController controller) => controller.SelectedRoutes.Any(route => route.IsSystemRoute);

        public override void OnStop(MediaRouter2.RoutingController controller)
        {
            if (controller.Id == owner.ControllerId)
                owner.Follow(null);
        }
    }
}
