using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.Settings;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Settings;

[Category("Smoke")]
public sealed class SettingsStoreTests
{
    [Test]
    public async Task DefaultsAreImplicitAndChangeIsDeliveredBeforeTheDatabaseWrite()
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = Create(library);
        store.Reload();
        Assert.Multiple(() =>
        {
            Assert.That(store.Get(SettingsKeys.LoudnessMode), Is.EqualTo(LoudnessMode.Auto));
            Assert.That(store.Get(SettingsKeys.Preamp), Is.Zero);
            Assert.That(store.Get(SettingsKeys.Theme), Is.EqualTo(ThemeChoice.System));
            Assert.That(store.Get(SettingsKeys.CoverAccent), Is.True);
            Assert.That(store.Get(SettingsKeys.ScrubExport), Is.True);
        });

        var observed = new List<(string Key, ThemeChoice Theme, long Rows)>();
        store.Changed += key => observed.Add((key, store.Get(SettingsKeys.Theme), library.Count("SELECT count(*) FROM app_setting")));
        await store.SetAsync(SettingsKeys.Theme, ThemeChoice.Light);
        Assert.That(observed, Is.EqualTo(new[] { (SettingsKeys.Theme.Name, ThemeChoice.Light, 0L) }));
        Assert.That(library.Read(c => c.Scalar<string>("SELECT value FROM app_setting")), Is.EqualTo("light"));

        var restarted = Create(library);
        restarted.Reload();
        Assert.That(restarted.Get(SettingsKeys.Theme), Is.EqualTo(ThemeChoice.Light));
        await restarted.SetAsync(SettingsKeys.Theme, ThemeChoice.System);
        Assert.That(library.Count("SELECT count(*) FROM app_setting"), Is.Zero);

        var secret = new SettingKey<string>("test.value", "", value => value, value => value, IsSecret: true);
        Assert.ThrowsAsync<ArgumentException>(() => store.SetAsync(secret, "secret"));
        var password = secret with { Name = "backup.password", IsSecret = false };
        Assert.Throws<ArgumentException>(() => store.Get(password));
    }

    [Test]
    public async Task OpenSnapshotRestoresSettingsAndOnlyNotifiesForDifferentEffectiveValues()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var library = fixture.Data.Library;
        var store = Create(library);
        await store.SetAsync(SettingsKeys.Theme, ThemeChoice.Dark);
        await store.SetAsync(SettingsKeys.Preamp, -2);
        await library.Writer.ExecuteAsync(db => db.Execute(
            "INSERT INTO app_setting(key, value, updated_at) VALUES('legacy.token', 'legacy secret value', 0)"));
        Assert.That((await fixture.Service.RunNowAsync()).Open.Written, Is.True);

        var snapshot = SnapshotCatalog.Preferred(fixture.Catalog.Scan(fixture.BackupDirectory))!;
        var label = SettingsText.SnapshotLabel(snapshot, TimeZoneInfo.Utc);
        Assert.That(label, Does.Contain("12:00").And.Contain("0 треков").And.Contain("Б"));
        Assert.That(snapshot.Open!.SizeBytes, Is.EqualTo(new FileInfo(snapshot.Open.Path).Length));

        await store.SetAsync(SettingsKeys.Theme, ThemeChoice.Light);
        await store.SetAsync(SettingsKeys.CoverAccent, false);
        var changed = new List<string>();
        store.Changed += changed.Add;

        var rig = RestoreRig.For(fixture);
        var switcher = new RestoreSwitcher(library.Writer, fixture.Data.Directories, fixture.Keys, [store],
            new NoCrashPoint(), NullLogger<RestoreSwitcher>.Instance);
        var restore = new RestoreService(fixture.Catalog, rig.Builder, switcher, library.Storage, fixture.Data.Directories,
            fixture.Data.Files, library.Database);
        Assert.That(await restore.RestoreAsync(snapshot, null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.EquivalentTo(new[] { SettingsKeys.Theme.Name, SettingsKeys.CoverAccent.Name }));
            Assert.That(store.Get(SettingsKeys.Theme), Is.EqualTo(ThemeChoice.Dark));
            Assert.That(store.Get(SettingsKeys.Preamp), Is.EqualTo(-2m));
            Assert.That(store.Get(SettingsKeys.CoverAccent), Is.True);
            Assert.That(library.Count("SELECT count(*) FROM app_setting WHERE key = 'legacy.token'"), Is.Zero);
        });

        changed.Clear();
        store.Reload();
        Assert.That(changed, Is.Empty);
    }

    [Test]
    public async Task AChoiceOfAnotherDeviceIsTakenWithItsTime_UnlessALaterOneWasMadeHere()
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = Create(library);
        await store.SetAsync(SettingsKeys.Crossfade, 4);
        var key = SettingsKeys.Crossfade.Name;
        long At() => library.Count("SELECT at FROM sync_setting");
        var mine = At();
        var heard = new List<string>();
        store.Changed += heard.Add;

        await store.TakeAsync(key, "9", mine - 1);
        Assert.That((store.Get(SettingsKeys.Crossfade), At(), heard.Count), Is.EqualTo((4, mine, 0)));
        await store.TakeAsync(key, "6", mine + 5_000);
        Assert.That((store.Get(SettingsKeys.Crossfade), At(), heard.Count), Is.EqualTo((6, mine + 5_000, 1)));
        await store.TakeAsync(key, null, mine + 9_000);
        Assert.That((store.Get(SettingsKeys.Crossfade), At(), library.Count("SELECT count(*) FROM app_setting")), Is.EqualTo((SettingsKeys.Crossfade.Default, mine + 9_000, 0L)));

        // A choice that is on its way into the database while the other one comes.
        using var hold = new ManualResetEventSlim();
        var busy = library.Writer.ExecuteAsync(_ => hold.Wait());
        var taken = store.TakeAsync(key, "8", mine + 60_000);
        var chosen = store.SetAsync(SettingsKeys.Crossfade, 3);
        hold.Set();
        await Task.WhenAll(busy, taken, chosen);
        Assert.That((store.Get(SettingsKeys.Crossfade), library.Count("SELECT CAST(value AS INTEGER) FROM app_setting")), Is.EqualTo((3, 3L)));
    }

    [Test]
    public async Task TheTimesOfTheSharedPreferencesAreInTheOpenBackup()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var library = fixture.Data.Library;
        var store = Create(library);
        await store.SetAsync(SettingsKeys.Crossfade, 4);
        await store.SetAsync(SettingsKeys.Crossfade, SettingsKeys.Crossfade.Default);

        var snapshot = await fixture.Service.RunNowAsync();
        var part = Path.Combine(library.Root, "verified-open.db");
        PartBuilder.ReadOpenPart(snapshot.Open.Path!, part, new Core.Platform.LocalFileSystem());

        Assert.That(BackupFixture.Text(part, "SELECT key FROM sync_setting"), Is.EqualTo(SettingsKeys.Crossfade.Name), "a return to the default has no other trace");
    }

    [Test]
    public async Task KeyboardPreferencesPersistAndRemainEligibleForOpenBackups()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0, password: false);
        var library = fixture.Data.Library;
        var key = new SettingKey<string>("ui.keyboard_layout", "system", value => value, value => value);
        var store = Create(library);
        await store.SetAsync(key, "russian");
        var reloaded = Create(library);
        reloaded.Reload();
        Assert.That(reloaded.Get(key), Is.EqualTo("russian"));

        var snapshot = await fixture.Service.RunNowAsync();
        Assert.That(snapshot.Open.Written, Is.True);
        var part = Path.Combine(library.Root, "verified-open.db");
        PartBuilder.ReadOpenPart(snapshot.Open.Path!, part, new Core.Platform.LocalFileSystem());
        Assert.That(BackupFixture.Text(part, "SELECT value FROM app_setting WHERE key = 'ui.keyboard_layout'"), Is.EqualTo("russian"));
    }

    [Test]
    public async Task LoudnessModeIsSentImmediatelyAndTheLastPreampIsSentAfterTheInterval()
    {
        var playback = new CoordinatorPlayback(1);
        playback.StartAlbum();
        var settings = new TestSettingsStore();
        using var bridge = new PlaybackSettingsBridge(settings, playback, playback.Clock, NullLogger<PlaybackSettingsBridge>.Instance);
        await settings.SetAsync(SettingsKeys.Preamp, 1);
        await settings.SetAsync(SettingsKeys.Preamp, 1.5m);
        await settings.SetAsync(SettingsKeys.Preamp, -2);
        playback.Clock.Advance(TimeSpan.FromMilliseconds(99));
        Assert.That(playback.Calls, Has.Count.EqualTo(1));
        playback.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(playback.Calls, Has.Count.EqualTo(2));
        Assert.That(playback.LoudnessCalls.Last(), Is.EqualTo((LoudnessMode.Auto, -2d)));

        await settings.SetAsync(SettingsKeys.LoudnessMode, LoudnessMode.Off);
        Assert.That(playback.State.LoudnessMode, Is.EqualTo(LoudnessMode.Off));
        Assert.That(playback.LoudnessCalls.Last(), Is.EqualTo((LoudnessMode.Off, -2d)));
        await settings.SetAsync(SettingsKeys.LoudnessMode, LoudnessMode.Auto);
        Assert.That(playback.LoudnessCalls.Last(), Is.EqualTo((LoudnessMode.Auto, -2d)));
        Assert.That(playback.Player.IsPlaying, Is.True);
    }

    [TestCase(1.5, "+1,5\u00A0дБ")]
    [TestCase(-2, "−2\u00A0дБ")]
    [TestCase(0, "0\u00A0дБ")]
    [TestCase(6.5, "+6\u00A0дБ")]
    [TestCase(-6.5, "−6\u00A0дБ")]
    public void PreampUsesRussianFormattingAndHonoursLimits(double value, string text)
    {
        Assert.That(SettingsText.Preamp(SettingsKeys.ClampPreamp((decimal)value)), Is.EqualTo(text));
    }

    private static SettingsStore Create(TempLibrary library) =>
        new(library.Writer, library.Time, NullLogger<SettingsStore>.Instance);
}
