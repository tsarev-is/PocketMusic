using System.Net.NetworkInformation;
using PocketMusic.Core.Platform;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// The network of this computer. Whether it is paid by the volume is not known, so only a cable or Wi-Fi counts as free.
/// </summary>
internal sealed class DesktopNetwork : INetworkStatus, IDisposable
{
    // An address comes before the way out of it, and nothing tells of the second one.
    internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan Away = TimeSpan.FromSeconds(15);

    private readonly Func<(bool Connected, bool Free)> _read;
    private readonly ITimer _again;
    private volatile bool _connected;
    private volatile bool _free;

    /// <summary>
    /// Begins to follow the network.
    /// </summary>
    public DesktopNetwork()
        : this(Read, TimeProvider.System)
    {
        NetworkChange.NetworkAddressChanged += OnChanged;
    }

    internal DesktopNetwork(Func<(bool Connected, bool Free)> read, TimeProvider time)
    {
        _read = read;
        _again = time.CreateTimer(_ => Look(Timeout.InfiniteTimeSpan), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Look(Timeout.InfiniteTimeSpan);
    }

    /// <inheritdoc />
    public bool IsConnected => _connected;

    /// <inheritdoc />
    public bool IsUnmetered => _connected && _free;

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnChanged;
        _again.Dispose();
    }

    private void OnChanged(object? sender, EventArgs args) => Look(Settle);

    /// <summary>
    /// Looks at the network now and once more a little later; without a network it goes on looking.
    /// </summary>
    /// <param name="next">
    /// When to look again at a network that is there.
    /// </param>
    internal void Look(TimeSpan next)
    {
        var before = (_connected, _free);
        (_connected, _free) = _read();
        _again.Change(_connected || next == Settle ? next : Away, Timeout.InfiniteTimeSpan);
        if (before != (_connected, _free))
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private static (bool Connected, bool Free) Read()
    {
        // An interface without a gateway leads nowhere: the bridges of containers and virtual machines.
        var active = NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && item.GetIPProperties().GatewayAddresses.Count > 0)
            .Select(item => item.NetworkInterfaceType).ToList();
        return (active.Count > 0, active.Any(type => type is not (NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 or NetworkInterfaceType.Ppp)));
    }
}
