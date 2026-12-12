using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Playback;
using PocketMusic.Tests.Settings;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The choice of the curve the effect plays: per output, shared, off, unavailable and after another app gave the effect back.
/// </summary>
public sealed class EqualizerControllerTests
{
    private static readonly EqualizerCurve Bass = EqualizerCurve.Of(EqualizerPreset.BassBoost);
    private static readonly EqualizerCurve Voice = EqualizerCurve.Of(EqualizerPreset.Voice);

    private sealed class FakeEffect : IEqualizerEffect
    {
        internal EqualizerEffectResult Opens { get; set; } = EqualizerEffectResult.Done;
        internal EqualizerEffectResult Accepts { get; set; } = EqualizerEffectResult.Done;
        internal bool IsOpen { get; private set; }
        internal int OpenCount { get; private set; }
        internal List<EqualizerCurve> Applied { get; } = [];

        public event Action? ControlRegained;

        public EqualizerEffectResult Open()
        {
            OpenCount++;
            IsOpen = Opens != EqualizerEffectResult.Failed;
            return Opens;
        }

        public EqualizerEffectResult Apply(EqualizerCurve curve)
        {
            Assert.That(IsOpen, Is.True, "a curve goes only to an open effect");
            if (Accepts == EqualizerEffectResult.Done)
                Applied.Add(curve);
            return Accepts;
        }

        public void Close() => IsOpen = false;

        internal void Regain() => ControlRegained?.Invoke();
    }

    // The monitor of the output, as the service calls the controller after the route changed.
    private sealed class Rig : IDisposable
    {
        internal TestSettingsStore Settings { get; } = new();
        internal FakeEffect Effect { get; } = new();
        internal EqualizerStatus Status { get; } = new();
        internal Queue<Action> Posted { get; } = new();
        internal EqualizerController Controller { get; }

        internal Rig() => Controller = new(Settings, Effect, Status, Posted.Enqueue, NullLogger.Instance);

        internal void Route(OutputKind output)
        {
            Controller.SetOutput(output);
            Run();
        }

        internal async Task SetAsync<T>(Core.Settings.SettingKey<T> key, T value)
        {
            await Settings.SetAsync(key, value);
            Run();
        }

        internal void Run()
        {
            while (Posted.TryDequeue(out var action))
                action();
        }

        public void Dispose() => Controller.Dispose();
    }

    [Test]
    public async Task ConnectingHeadphonesSwitchesToTheirCurve()
    {
        using var rig = new Rig();
        await rig.SetAsync(EqualizerSettings.Enabled, true);
        await rig.SetAsync(EqualizerSettings.Wired, Bass);
        rig.Controller.SetOutput(OutputKind.Speaker);
        rig.Controller.Start();
        Assert.That(rig.Controller.Applied, Is.EqualTo(EqualizerCurve.Flat));

        rig.Route(OutputKind.Wired);
        Assert.That(rig.Controller.Applied, Is.EqualTo(Bass));
        Assert.That(rig.Effect.Applied.Last().InputGain, Is.EqualTo(-6m));
        Assert.That(rig.Status.Output, Is.EqualTo(OutputKind.Wired));

        rig.Route(OutputKind.Speaker);
        Assert.That(rig.Controller.Applied, Is.EqualTo(EqualizerCurve.Flat));
        rig.Route(OutputKind.Speaker);
        Assert.That(rig.Effect.Applied, Has.Count.EqualTo(3), "the same output sends nothing again");
        Assert.That(rig.Effect.OpenCount, Is.EqualTo(1), "the effect stays one for the player");
    }

    [Test]
    public async Task OneSettingForAllKeepsTheCurveOnAnotherOutput()
    {
        using var rig = new Rig();
        await rig.SetAsync(EqualizerSettings.Enabled, true);
        await rig.SetAsync(EqualizerSettings.Wired, Bass);
        await rig.SetAsync(EqualizerSettings.Shared, Voice);
        rig.Controller.SetOutput(OutputKind.Wired);
        rig.Controller.Start();
        Assert.That(rig.Controller.Applied, Is.EqualTo(Voice));

        rig.Route(OutputKind.Bluetooth);
        Assert.That(rig.Controller.Applied, Is.EqualTo(Voice));
        Assert.That(rig.Effect.Applied, Has.Count.EqualTo(1));

        await rig.SetAsync(EqualizerSettings.Shared, (EqualizerCurve?)null);
        Assert.That(rig.Controller.Applied, Is.EqualTo(EqualizerCurve.Flat), "Bluetooth has its own curve again");
    }

    [Test]
    public async Task ChangesOfTheCurrentCurveReachTheEffectAndOthersDoNot()
    {
        using var rig = new Rig();
        await rig.SetAsync(EqualizerSettings.Enabled, true);
        rig.Controller.SetOutput(OutputKind.Bluetooth);
        rig.Controller.Start();

        await rig.Settings.SetAsync(EqualizerSettings.Bluetooth, Bass);
        Assert.That(rig.Controller.Applied, Is.EqualTo(EqualizerCurve.Flat), "the update runs on the thread of the service");
        rig.Run();
        Assert.That(rig.Controller.Applied, Is.EqualTo(Bass));

        await rig.SetAsync(EqualizerSettings.Speaker, Voice);
        await rig.SetAsync(Core.Settings.SettingsKeys.Preamp, 2m);
        Assert.That(rig.Effect.Applied, Is.EqualTo(new[] { EqualizerCurve.Flat, Bass }));
    }

    [Test]
    public async Task TheEffectIsKeptOnlyWhileTheEqualizerIsOn()
    {
        using var rig = new Rig();
        rig.Controller.Start();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Effect.OpenCount, Is.EqualTo(1), "the start learns whether the effect is there");
            Assert.That(rig.Effect.IsOpen, Is.False);
            Assert.That(rig.Status.Availability, Is.EqualTo(EqualizerAvailability.Available));
            Assert.That(rig.Controller.Applied, Is.Null);
        });

        await rig.SetAsync(EqualizerSettings.Enabled, true);
        Assert.That(rig.Effect.IsOpen, Is.True);
        Assert.That(rig.Controller.Applied, Is.EqualTo(EqualizerCurve.Flat));

        await rig.SetAsync(EqualizerSettings.Enabled, false);
        Assert.That(rig.Effect.IsOpen, Is.False);
        Assert.That(rig.Controller.Applied, Is.Null);

        await rig.SetAsync(EqualizerSettings.Enabled, true);
        rig.Dispose();
        Assert.That(rig.Effect.IsOpen, Is.False, "released with the service");
        await rig.SetAsync(EqualizerSettings.Speaker, Bass);
        Assert.That(rig.Effect.IsOpen, Is.False);
    }

    [Test]
    public async Task AnEffectThatCannotBeCreatedLeavesThePlaybackAlone()
    {
        using var rig = new Rig();
        rig.Effect.Opens = EqualizerEffectResult.Failed;
        await rig.SetAsync(EqualizerSettings.Enabled, true);
        rig.Controller.Start();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Status.Availability, Is.EqualTo(EqualizerAvailability.Unavailable));
            Assert.That(rig.Effect.Applied, Is.Empty);
            Assert.That(rig.Controller.Applied, Is.Null);
        });

        await rig.SetAsync(EqualizerSettings.Speaker, Bass);
        rig.Route(OutputKind.Wired);
        Assert.That(rig.Effect.OpenCount, Is.EqualTo(1), "tried again only with the next player");
    }

    [Test]
    public async Task ARefusedCurveMakesTheEqualizerUnavailable()
    {
        using var rig = new Rig();
        rig.Effect.Accepts = EqualizerEffectResult.Failed;
        await rig.SetAsync(EqualizerSettings.Enabled, true);
        rig.Controller.Start();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Status.Availability, Is.EqualTo(EqualizerAvailability.Unavailable));
            Assert.That(rig.Effect.IsOpen, Is.False);
        });
    }

    [Test]
    public async Task TheWholeEffectIsSetAgainWhenAnotherAppGivesItBack()
    {
        using var rig = new Rig();
        await rig.SetAsync(EqualizerSettings.Enabled, true);
        await rig.SetAsync(EqualizerSettings.Speaker, Voice);
        rig.Controller.Start();
        Assert.That(rig.Effect.Applied, Has.Count.EqualTo(1));

        // The other app may have changed the bands and stages: the effect is created again with the configuration of the app.
        rig.Effect.Regain();
        rig.Run();
        Assert.Multiple(() =>
        {
            Assert.That(rig.Effect.OpenCount, Is.EqualTo(2));
            Assert.That(rig.Effect.Applied, Is.EqualTo(new[] { Voice, Voice }));
            Assert.That(rig.Status.Availability, Is.EqualTo(EqualizerAvailability.Available));
        });
    }

    [Test]
    public async Task ControlLostWhileTheCurveIsSentIsWaitedOut()
    {
        using var rig = new Rig();
        await rig.SetAsync(EqualizerSettings.Enabled, true);
        rig.Controller.Start();
        rig.Effect.Accepts = EqualizerEffectResult.NoControl;
        await rig.SetAsync(EqualizerSettings.Speaker, Voice);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Status.Availability, Is.EqualTo(EqualizerAvailability.Available), "losing control is not a failure");
            Assert.That(rig.Effect.IsOpen, Is.True, "the effect is kept to hear when control returns");
            Assert.That(rig.Controller.Applied, Is.Null);
        });

        // Control returns while another app still holds a stronger effect: the app waits for the next return.
        rig.Effect.Opens = EqualizerEffectResult.NoControl;
        rig.Effect.Regain();
        rig.Run();
        Assert.That(rig.Status.Availability, Is.EqualTo(EqualizerAvailability.Available));
        Assert.That(rig.Effect.IsOpen, Is.True);

        rig.Effect.Opens = EqualizerEffectResult.Done;
        rig.Effect.Accepts = EqualizerEffectResult.Done;
        rig.Effect.Regain();
        rig.Run();
        Assert.That(rig.Controller.Applied, Is.EqualTo(Voice));
        Assert.That(rig.Effect.Applied.Last(), Is.EqualTo(Voice));
    }

    [Test]
    public async Task AnEffectHeldByAnotherAppAtTheStartIsUnavailable()
    {
        using var rig = new Rig();
        rig.Effect.Opens = EqualizerEffectResult.NoControl;
        await rig.SetAsync(EqualizerSettings.Enabled, true);
        rig.Controller.Start();
        Assert.That(rig.Status.Availability, Is.EqualTo(EqualizerAvailability.Unavailable));
        Assert.That(rig.Effect.IsOpen, Is.False);
    }
}
