using System.Globalization;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// «Новое из сети»: where the radio and the mixes may play tracks outside the collection.
/// </summary>
public enum NetworkTrackMode
{
    /// <summary>
    /// «Wi-Fi и мобильные».
    /// </summary>
    WifiAndMobile,

    /// <summary>
    /// «Только Wi-Fi».
    /// </summary>
    WifiOnly,

    /// <summary>
    /// «Выключено».
    /// </summary>
    Off,
}

/// <summary>
/// The settings of the network tracks.
/// </summary>
public static class NetworkTrackSettings
{
    /// <summary>
    /// «Новое из сети». The name belongs to the recommendations: a change chooses the tracks of a radio anew.
    /// </summary>
    public static readonly SettingKey<NetworkTrackMode> Mode = new("recommendations.network-tracks", NetworkTrackMode.WifiAndMobile,
        value => value switch { "wifi_only" => NetworkTrackMode.WifiOnly, "off" => NetworkTrackMode.Off, _ => NetworkTrackMode.WifiAndMobile },
        value => value switch { NetworkTrackMode.WifiOnly => "wifi_only", NetworkTrackMode.Off => "off", _ => "wifi_and_mobile" });

    /// <summary>
    /// «Добавлять в коллекцию, если переслушали».
    /// </summary>
    public static readonly SettingKey<bool> KeepRelistened = new("library.keep_relistened", true,
        value => !bool.TryParse(value, out var keep) || keep, value => value ? "true" : "false");

    /// <summary>
    /// The limits «Запас новой музыки» offers, megabytes.
    /// </summary>
    public static IReadOnlyList<int> CacheLimits { get; } = [250, 500, 1024, 2048];

    /// <summary>
    /// The limit of a new installation, megabytes.
    /// </summary>
    public const int DefaultCacheLimit = 500;

    /// <summary>
    /// «Запас новой музыки», megabytes: the streams received ahead and the ones that have played.
    /// </summary>
    public static readonly SettingKey<int> CacheLimit = new("playback.network_cache_mb", DefaultCacheLimit,
        value => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && CacheLimits.Contains(size) ? size : DefaultCacheLimit,
        value => value.ToString(CultureInfo.InvariantCulture));
}

/// <summary>
/// Why a network track cannot play now.
/// </summary>
public enum NetworkTrackRefusal
{
    /// <summary>
    /// It can.
    /// </summary>
    None,

    /// <summary>
    /// «Новое из сети» or its source is switched off.
    /// </summary>
    Off,

    /// <summary>
    /// The phone has no network the setting allows.
    /// </summary>
    NoNetwork,
}

/// <summary>
/// Tells whether the radio and the mixes may offer and play network tracks at this moment.
/// </summary>
public interface INetworkTrackAccess
{
    /// <summary>
    /// Raised on any thread when the answer may be another.
    /// </summary>
    event Action? Changed;

    /// <summary>
    /// What stands in the way now.
    /// </summary>
    NetworkTrackRefusal Refusal { get; }
}

/// <summary>
/// The answer from the setting, the switch of YouTube Music and the state of the network.
/// </summary>
public sealed class NetworkTrackAccess : INetworkTrackAccess, IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly ExternalServices _services;
    private readonly INetworkStatus _network;
    private NetworkTrackRefusal _last;

    /// <summary>
    /// Begins to follow the setting, the switch and the network.
    /// </summary>
    /// <param name="settings">
    /// The store of «Новое из сети».
    /// </param>
    /// <param name="services">
    /// The switches of «Внешние сервисы».
    /// </param>
    /// <param name="network">
    /// The network; «Только Wi-Fi» means its transport, as for the downloads.
    /// </param>
    public NetworkTrackAccess(ISettingsStore settings, ExternalServices services, INetworkStatus network)
    {
        (_settings, _services, _network) = (settings, services, network);

        // The operation is switched by the setting of the recommendations: the outbound boundary asks the same question.
        services.NetworkTracksAllowed = () => settings.Get(NetworkTrackSettings.Mode) != NetworkTrackMode.Off;
        _last = Refusal;
        settings.Changed += OnSetting;
        services.Toggled += OnToggled;
        network.Changed += OnNetwork;
    }

    /// <inheritdoc />
    public event Action? Changed;

    /// <summary>
    /// Whether the streams may use Wi-Fi only.
    /// </summary>
    public bool WifiOnly => _settings.Get(NetworkTrackSettings.Mode) == NetworkTrackMode.WifiOnly;

    /// <inheritdoc />
    public NetworkTrackRefusal Refusal => !_services.IsOperationEnabled(OutboundOperation.NetworkTrackStream) || !_services.IsEnabled(OutboundProvider.YouTubeMusic) ? NetworkTrackRefusal.Off
        : !_network.IsConnected || WifiOnly && !_network.IsUnmetered ? NetworkTrackRefusal.NoNetwork : NetworkTrackRefusal.None;

    /// <inheritdoc />
    public void Dispose()
    {
        _settings.Changed -= OnSetting;
        _services.Toggled -= OnToggled;
        _network.Changed -= OnNetwork;
    }

    private void OnSetting(string key)
    {
        if (key == NetworkTrackSettings.Mode.Name)
        {
            Look();
        }
    }

    private void OnToggled(object? sender, ServiceToggledEventArgs e) => Look();

    private void OnNetwork(object? sender, EventArgs e) => Look();

    private void Look()
    {
        var now = Refusal;
        if (now != _last)
        {
            _last = now;
            Changed?.Invoke();
        }
    }
}
