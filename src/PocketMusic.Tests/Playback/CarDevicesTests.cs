using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Settings;

namespace PocketMusic.Tests.Playback;

public sealed class CarDevicesTests
{
    private const string Address = "A1:23:45:67:89:AB";

    [Test]
    public void ConnectedCarRemainsStableAcrossA2dpListReorderingUntilDisconnect()
    {
        var car = new CarDevice("car", "Stereo", true, true);
        var other = new CarDevice("other", "Other", true, true);
        var candidate = new CarDevice("unknown", "Hands-free", true, null);
        var headphones = new CarDevice("headphones", "Headphones", false, null);
        Assert.That(CarDevices.SelectConnected([headphones, candidate], headphones), Is.EqualTo(candidate));
        Assert.That(CarDevices.SelectConnected([candidate, car], candidate), Is.EqualTo(car));
        Assert.That(CarDevices.SelectConnected([other, car], car), Is.EqualTo(car));
        Assert.That(CarDevices.SelectConnected([other], car), Is.EqualTo(other));
        Assert.That(CarDevices.SelectConnected([], other), Is.Null);
    }

    [TestCase(0x420, true)]
    [TestCase(0x408, true)]
    [TestCase(0x414, false)]
    [TestCase(0, false)]
    public void OnlyCarAudioAndHandsFreeAreCandidates(int type, bool candidate)
    {
        var devices = new CarDevices(new TestSettingsStore(), new MemorySettings());
        var device = devices.Identify(true, Address, "Audio", type)!;
        Assert.That(device.Candidate, Is.EqualTo(candidate));
        Assert.That(device.IsCar, Is.Null);
        Assert.That(devices.Identify(true, Address.ToLowerInvariant(), "Audio", type), Is.EqualTo(device));
    }

    [Test]
    public async Task OnlyTheSaltedIdentifierIsSavedAndOnlyThisInstallationRecognisesIt()
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = new SettingsStore(library.Writer, library.Time, NullLogger<SettingsStore>.Instance);
        var installation = new MemorySettings();
        var devices = new CarDevices(store, installation);
        var device = devices.Identify(true, Address, "Audio " + Address, 0x420)!;
        await devices.AnswerAsync(device, true);
        store.Reload();
        var json = store.Get(new SettingKey<string>("car.devices", "", value => value, value => value));
        Assert.That(json, Does.Contain(device.Id).And.Not.Contain(Address).And.Not.Contain(installation.Get("car.salt")!));
        var restarted = new CarDevices(store, installation);
        Assert.That(restarted.Cars.Single().Name, Is.EqualTo("Bluetooth"));
        var car = restarted.Identify(true, Address, "Renamed", 0);
        Assert.That(car?.IsCar, Is.True);
        Assert.That(new CarDevices(store, new MemorySettings()).Identify(true, Address, "Renamed", 0)?.IsCar, Is.Null);
        Assert.That(JournalCodes.MapOutput(CarDevices.Output("Stereo", car)).Route.ToCode(), Is.EqualTo("bt_car"));

        var denied = restarted.Identify(false, Address, "Stereo", 0x420);
        Assert.That(denied, Is.Null);
        var fallback = JournalCodes.MapOutput(CarDevices.Output(Address, denied));
        Assert.That(fallback.Route.ToCode(), Is.EqualTo("bt_headphones"));
        Assert.That(fallback.RouteName, Does.Not.Contain(Address));
        Assert.That(restarted.Identify(true, "02:00:00:00:00:00", null, 0x420), Is.Null);
    }

    [TestCase(EqualizerPreset.Flat)]
    [TestCase(EqualizerPreset.Voice)]
    public async Task BackupOmitsInstallationSpecificAnswersAndRestoresAnIndependentCarCurve(EqualizerPreset preset)
    {
        await using var library = await TempLibrary.CreateAsync();
        var settings = new SettingsStore(library.Writer, library.Time, NullLogger<SettingsStore>.Instance);
        var cars = new CarDevices(settings, new MemorySettings());
        await cars.SetEnabledAsync(true);
        await settings.SetAsync(EqualizerSettings.Bluetooth, EqualizerCurve.Of(EqualizerPreset.BassBoost));
        await cars.AnswerAsync(cars.Identify(true, Address, "PrivateStereoName", 0x420)!, true);
        await settings.SetAsync(EqualizerSettings.Car, EqualizerCurve.Of(preset));
        var open = Path.Combine(library.Root, "open.db");
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, open);
        Assert.That(System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(open)), Does.Not.Contain("PrivateStereoName"));
        await using var writer = new LibraryDbWriter(new LibraryDatabase(open), NullLogger<LibraryDbWriter>.Instance);
        await writer.MigrateAsync(new MigrationRunner());
        var restored = new SettingsStore(writer, library.Time, NullLogger<SettingsStore>.Instance);
        restored.Reload();
        var next = new CarDevices(restored, new MemorySettings());
        Assert.That(next.Enabled, Is.False);
        Assert.That(next.Cars, Is.Empty);
        await next.AnswerAsync(next.Identify(true, Address, "Stereo", 0x420)!, true);
        Assert.That(next.Cars, Has.Count.EqualTo(1));
        Assert.That(restored.Get(EqualizerSettings.Car), Is.EqualTo(EqualizerCurve.Of(preset)));
        Assert.That(restored.Get(EqualizerSettings.Bluetooth), Is.EqualTo(EqualizerCurve.Of(EqualizerPreset.BassBoost)));
    }

    [Test]
    public async Task FirstConfirmationCopiesBluetoothOnlyOnceEvenAfterRemovingEveryCar()
    {
        var store = new TestSettingsStore();
        var devices = new CarDevices(store, new MemorySettings());
        var first = devices.Identify(true, Address, "One", 0x408)!;
        await store.SetAsync(EqualizerSettings.Enabled, true);
        await devices.AnswerAsync(first, false);
        var bass = EqualizerCurve.Of(EqualizerPreset.BassBoost);
        await store.SetAsync(EqualizerSettings.Bluetooth, bass);
        await devices.AnswerAsync(first, true);
        Assert.That(EqualizerSettings.Effective(store, OutputKind.Car), Is.EqualTo(bass));
        await EqualizerSettings.SaveCurveAsync(store, EqualizerProfile.Car, EqualizerCurve.Flat);
        await devices.RemoveAsync(first.Id);
        await devices.AnswerAsync(devices.Identify(true, "BA:98:76:54:32:10", "Two", 0)!, true);
        Assert.That(EqualizerSettings.Effective(store, OutputKind.Car), Is.EqualTo(EqualizerCurve.Flat));
        Assert.That(EqualizerSettings.Effective(store, OutputKind.Bluetooth), Is.EqualTo(bass));
    }
}
