using Android.Content;
using Android.Net;
using Android.OS;
using PocketMusic.Core.Platform;

namespace PocketMusic.Android.Downloads;

/// <summary>
/// The connection of the phone, followed through the default network callback.
/// </summary>
internal sealed class AndroidNetworkStatus : ConnectivityManager.NetworkCallback, INetworkStatus
{
    private readonly ConnectivityManager? _manager;

    /// <summary>
    /// Creates the status and starts following the default network.
    /// </summary>
    /// <param name="context">
    /// The application.
    /// </param>
    public AndroidNetworkStatus(Context context)
    {
        _manager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        _manager?.RegisterDefaultNetworkCallback(this);
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool IsConnected => Capabilities()?.HasCapability(NetCapability.Internet) == true;

    /// <inheritdoc />
    /// <remarks>
    /// The transport, not the meter: «Только по Wi-Fi» is the same condition for the job scheduler, the outbound boundary at the start of
    /// every request and a transfer that runs (an unmetered mobile network is not Wi-Fi, a metered Wi-Fi is).
    /// </remarks>
    public bool IsUnmetered => Capabilities()?.HasTransport(TransportType.Wifi) == true;

    /// <inheritdoc />
    public bool IsTariffFree => Capabilities()?.HasCapability(NetCapability.NotMetered) == true;

    /// <inheritdoc />
    public override void OnAvailable(Network network) => Changed?.Invoke(this, EventArgs.Empty);

    /// <inheritdoc />
    public override void OnLost(Network network) => Changed?.Invoke(this, EventArgs.Empty);

    /// <inheritdoc />
    public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities) =>
        Changed?.Invoke(this, EventArgs.Empty);

    private NetworkCapabilities? Capabilities()
    {
        using var network = _manager?.ActiveNetwork;
        return network is null ? null : _manager?.GetNetworkCapabilities(network);
    }
}

/// <summary>
/// The thermal headroom of the phone: 1.0 is the start of throttling.
/// </summary>
internal sealed class AndroidThermalStatus(Context context) : IThermalStatus
{
#if DEBUG
    /// <summary>
    /// Gets or sets the headroom a debug build reports instead of the phone's (<c>--ef pm.thermal-headroom 0.5</c>), until the process ends.
    /// </summary>
    internal static float? DebugHeadroom { get; set; }
#endif

    private readonly Lock _sampleLock = new();
    private long _nextSample;
    private float? _headroom;

    /// <inheritdoc />
    public float? Headroom(TimeSpan forecast)
    {
#if DEBUG
        if (DebugHeadroom is { } overridden)
        {
            return overridden;
        }
#endif
        if (context.GetSystemService(Context.PowerService) is not PowerManager power)
        {
            return null;
        }

        lock (_sampleLock)
        {
            long now = SystemClock.ElapsedRealtime();
            if (now >= _nextSample)
            {
                var value = power.GetThermalHeadroom((int)Math.Clamp(forecast.TotalSeconds, 0, 60));
                _headroom = float.IsNaN(value) ? null : value;
                _nextSample = now + 10_000;
            }
            return _headroom;
        }
    }
}

/// <summary>
/// System panels: «Настройки сети» opens the connectivity panel over the app.
/// </summary>
internal sealed class AndroidSystemPanels(Context context) : ISystemPanels
{
    /// <inheritdoc />
    public void OpenNetworkSettings()
    {
        using var intent = new Intent(global::Android.Provider.Settings.Panel.ActionInternetConnectivity);
        intent.AddFlags(ActivityFlags.NewTask);
        (MainActivity.Current as Context ?? context).StartActivity(intent);
    }
}
