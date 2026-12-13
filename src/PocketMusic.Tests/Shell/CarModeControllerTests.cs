using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Tests.Settings;

namespace PocketMusic.Tests.Shell;

internal sealed class CarHost : ICarMonitor, ICarAccess, IDisposable
{
    internal TestSettingsStore Settings { get; } = new();
    internal SnackbarQueue Messages { get; } = new(TimeProvider.System, new DesignBehaviorTests.Timeout());
    internal CarDevices Devices { get; }
    internal CarModeController Mode { get; }
    internal bool GrantOnRequest { get; set; }
    internal int Requests { get; private set; }
    internal bool SettingsOpened { get; private set; }
    internal bool Awake { get; private set; }
    private int? _type;
    public bool Granted { get; set; }
    public CarDevice? Connected { get; private set; }
    public event Action? Changed;

    internal CarHost()
    {
        Devices = new(Settings, new MemorySettings());
        Mode = new(Devices, this, this, NullLogger<CarModeController>.Instance, Messages);
    }

    public Task<bool> RequestAsync()
    {
        Requests++;
        Granted = GrantOnRequest;
        return Task.FromResult(Granted);
    }

    public void OpenSettings() => SettingsOpened = true;
    public void KeepScreenOn(bool keep) => Awake = keep;
    internal void Connect(int? type = 0x420)
    {
        _type = type;
        Refresh();
    }

    public void Refresh()
    {
        var next = _type is { } type ? Devices.Identify(Granted, "12:34:56:78:9A:BC", "Stereo", type) : null;
        if (next == Connected) return;
        Connected = next;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        Mode.Dispose();
        Messages.Dispose();
    }
}

public sealed class CarModeControllerTests
{
    [Test]
    public async Task AFirstConnectionDuringManualModeAsksOnExitAndDismissalLastsUntilDisconnect()
    {
        using var host = new CarHost { Granted = true };
        var mode = host.Mode;
        mode.SetVisible(true);
        await mode.ToggleAsync();
        mode.OpenManually();
        host.Connect();
        Assert.That(mode.Question, Is.Null);
        mode.Exit();
        Assert.That(mode.IsOpen, Is.False);
        Assert.That(mode.Question?.Name, Is.EqualTo("Stereo"));
        mode.Exit();
        mode.OpenManually();
        mode.Exit();
        Assert.That(mode.Question, Is.Null);
        host.Connect(null);
        host.Connect();
        await mode.AnswerAsync(mode.Question!, true);
        Assert.That(mode.IsOpen, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AnswerWaitsForTogglePersistenceAndRepeatedToggleIsIgnored(bool answer)
    {
        using var host = new CarHost { Granted = true };
        var mode = host.Mode;
        mode.SetVisible(true);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Settings.Persist = key => key == "car.automatic" ? pending.Task : Task.CompletedTask;
        var enabling = mode.ToggleAsync();
        host.Connect();
        Assert.That(mode.Question, Is.Not.Null);
        var repeat = mode.ToggleAsync();
        var answering = mode.AnswerAsync(mode.Question!, answer);
        Assert.That(answering.IsCompleted, Is.False);
        pending.SetResult();
        await Task.WhenAll(enabling, answering, repeat);
        Assert.That(mode.Enabled, Is.True);
        Assert.That(host.Connected?.IsCar, Is.EqualTo(answer));
        Assert.That(mode.IsOpen, Is.EqualTo(answer));
    }

    [TestCase("car.automatic")]
    [TestCase("playback.eq.car")]
    [TestCase("car.profile_created")]
    [TestCase("car.devices")]
    public async Task AFailedSaveRollsBackTheCacheAndTellsTheOwner(string failedKey)
    {
        using var host = new CarHost { Granted = true };
        var mode = host.Mode;
        mode.SetVisible(true);
        await host.Settings.SetAsync(EqualizerSettings.Bluetooth, EqualizerCurve.Of(EqualizerPreset.BassBoost));
        host.Settings.Persist = key => key == failedKey ? Task.FromException(new IOException("Disk full")) : Task.CompletedTask;
        await mode.ToggleAsync();
        host.Connect();
        if (failedKey != "car.automatic") await mode.AnswerAsync(mode.Question!, true);
        Assert.That(mode.Enabled, Is.EqualTo(failedKey != "car.automatic"));
        Assert.That(mode.Cars, Is.Empty);
        Assert.That(mode.IsOpen, Is.False);
        Assert.That(host.Connected?.IsCar, Is.Null);
        Assert.That(host.Settings.Get(EqualizerSettings.Car), Is.EqualTo(EqualizerCurve.Flat));
        Assert.That(host.Messages.Current?.Text, Is.EqualTo(Strings.SettingsFailed));

        host.Settings.Persist = null;
        if (!mode.Enabled) await mode.ToggleAsync();
        await mode.AnswerAsync(mode.Question!, true);
        Assert.That(mode.IsOpen, Is.True);
        Assert.That(host.Settings.Get(EqualizerSettings.Car), Is.EqualTo(host.Settings.Get(EqualizerSettings.Bluetooth)));
    }

    [Test]
    public async Task FailedRemovalKeepsTheCarAndCurrentTrip()
    {
        using var host = new CarHost { Granted = true };
        var mode = host.Mode;
        mode.SetVisible(true);
        await mode.ToggleAsync();
        host.Connect();
        await mode.AnswerAsync(mode.Question!, true);
        host.Settings.Persist = _ => Task.FromException(new IOException("Disk full"));
        await mode.RemoveAsync(mode.Cars.Single().Id);
        Assert.That(mode.Cars, Has.Count.EqualTo(1));
        Assert.That(mode.IsOpen, Is.True);
        Assert.That(host.Messages.Current?.Text, Is.EqualTo(Strings.SettingsFailed));
    }

    [Test]
    public async Task AutomaticModeFollowsVisibilityAndConnectionWithoutReopeningAfterExit()
    {
        using var host = new CarHost { Granted = true };
        var mode = host.Mode;
        await mode.ToggleAsync();
        host.Connect();
        Assert.That(mode.Question, Is.Null);
        mode.SetVisible(true);
        Assert.That(mode.Question?.Name, Is.EqualTo("Stereo"));
        await mode.AnswerAsync(mode.Question!, true);
        Assert.That(mode.Question, Is.Null);
        Assert.That(mode.IsOpen && host.Awake, Is.True);
        mode.Exit();
        mode.SetVisible(false);
        mode.SetVisible(true);
        Assert.That(mode.IsOpen || host.Awake, Is.False);
        host.Connect(null);
        host.Connect();
        Assert.That(mode.IsOpen && host.Awake, Is.True);
        host.Connect(null);
        Assert.That(mode.IsOpen || host.Awake, Is.False);
        mode.SetVisible(false);
        host.Connect();
        Assert.That(mode.IsOpen || host.Awake, Is.False);
        mode.SetVisible(true);
        Assert.That(mode.IsOpen && host.Awake, Is.True);
        mode.SetVisible(false);
        Assert.That(host.Awake, Is.False);
    }

    [Test]
    public async Task GrantOnEnableRecognisesAnAlreadyConnectedDeviceAndDismissalDoesNotSaveAnAnswer()
    {
        using var host = new CarHost { GrantOnRequest = true };
        var mode = host.Mode;
        host.Connect();
        mode.SetVisible(true);
        Assert.That(mode.Connected, Is.Null);
        Assert.That(host.Requests, Is.Zero);
        await mode.ToggleAsync();
        Assert.That(host.Requests, Is.EqualTo(1));
        Assert.That(mode.Enabled, Is.True);
        Assert.That(mode.Question, Is.Not.Null);
        mode.Exit();
        mode.SetVisible(false);
        mode.SetVisible(true);
        Assert.That(mode.Question, Is.Null);
        host.Connect(null);
        host.Connect();
        Assert.That(mode.Question, Is.Not.Null);
        await mode.ToggleAsync();
        Assert.That(mode.Question, Is.Null);
        Assert.That(host.Requests, Is.EqualTo(1));
    }

    [Test]
    public async Task NegativeAnswerSurvivesReconnectionAndRemovalMakesTheNextConnectionAskAgain()
    {
        using var host = new CarHost { Granted = true };
        var mode = host.Mode;
        mode.SetVisible(true);
        host.Connect(0x408);
        Assert.That(mode.Question, Is.Null);
        await mode.ToggleAsync();
        await mode.AnswerAsync(mode.Question!, false);
        host.Connect(null);
        host.Connect(0x408);
        Assert.That(mode.Question, Is.Null);
        Assert.That(mode.IsOpen, Is.False);
        Assert.That(mode.Cars, Is.Empty);
        await mode.AnswerAsync(mode.Connected!, true);
        Assert.That(mode.IsOpen, Is.True);
        await mode.RemoveAsync(mode.Cars.Single().Id);
        Assert.That(mode.IsOpen, Is.False);
        Assert.That(mode.Question, Is.Null);
        host.Connect(null);
        host.Connect(0x408);
        Assert.That(mode.Question, Is.Not.Null);
    }

    [Test]
    public async Task RevocationDisablesAutomaticModeAndManualModeSurvivesDisconnect()
    {
        using var host = new CarHost { Granted = true };
        var mode = host.Mode;
        mode.SetVisible(true);
        await mode.ToggleAsync();
        host.Connect(0);
        Assert.That(mode.Question, Is.Null);
        await mode.AnswerAsync(mode.Connected!, true);
        Assert.That(mode.IsOpen, Is.True);
        host.Granted = false;
        host.Refresh();
        Assert.That(host.Devices.Enabled || mode.IsOpen, Is.False);
        Assert.That(mode.Denied, Is.True);
        mode.OpenManually();
        host.Granted = true;
        host.Connect();
        host.Connect(null);
        Assert.That(mode.IsOpen && host.Awake, Is.True);
        Assert.That(host.Requests, Is.Zero);
    }
}
