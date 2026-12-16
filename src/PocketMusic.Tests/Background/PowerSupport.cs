using PocketMusic.Core.Background;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Background;

/// <summary>
/// A phone on the charger whose battery is too low for work of its own, until a test says otherwise.
/// </summary>
internal sealed class FakePower : IPowerStatus
{
    private bool _charging = true;
    private int? _level = 20;
    private bool _saving;

    public event Action? Changed;

    /// <summary>
    /// The system has not told of the changes yet.
    /// </summary>
    internal bool IsQuiet { get; set; }

    public bool IsCharging
    {
        get => _charging;
        set => Set(ref _charging, value);
    }

    public int? BatteryLevel
    {
        get => _level;
        set => Set(ref _level, value);
    }

    public bool IsSaving
    {
        get => _saving;
        set => Set(ref _saving, value);
    }

    private void Set<T>(ref T field, T value)
    {
        field = value;
        if (!IsQuiet)
        {
            Changed?.Invoke();
        }
    }
}

/// <summary>
/// The power of a phone with the switch «Работать от батареи», the screen, the player and the network around it.
/// </summary>
internal sealed class PowerRig
{
    internal PowerRig()
    {
        Switches = new BackgroundSwitches(new MemorySettings());
        Power = new BackgroundPower(Phone, Switches);
        Calm = new BackgroundCalm(Presence, Playing, Network, Power);
    }

    internal FakePower Phone { get; } = new();

    internal BackgroundSwitches Switches { get; }

    internal BackgroundPower Power { get; }

    internal AppPresence Presence { get; } = new();

    internal FakePlaying Playing { get; } = new();

    internal FakeNetwork Network { get; } = new();

    internal BackgroundCalm Calm { get; }

    /// <summary>
    /// Takes the phone off the charger.
    /// </summary>
    /// <param name="level">
    /// The charge in percent.
    /// </param>
    internal void Unplug(int level)
    {
        Phone.BatteryLevel = level;
        Phone.IsCharging = false;
    }
}
