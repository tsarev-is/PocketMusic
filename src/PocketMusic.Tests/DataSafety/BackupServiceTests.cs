using System.Text.RegularExpressions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.DataSafety;

public sealed partial class BackupServiceTests
{
    [GeneratedRegex(@"^(library-\d{4}-\d{2}-\d{2}(-\d{4})?\.pmbak|private-\d{4}-\d{2}-\d{2}(-\d{4})?\.pmenc)$")]
    private static partial Regex PartName();

    [Test]
    public async Task Snapshot_WritesBothPartsWithOneIdAndRecordsTheirStatuses()
    {
        await using var fixture = await BackupFixture.CreateAsync();

        var result = await fixture.Service.RunNowAsync();

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        var statuses = await fixture.Service.GetStatusAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.IsGoodPair, Is.True);
            Assert.That(entries, Has.Count.EqualTo(1));
            Assert.That(entries[0].Id, Is.EqualTo(result.SnapshotId));
            Assert.That(entries[0].Open!.Header!.Id, Is.EqualTo(entries[0].Private!.Header!.Id));
            Assert.That(entries[0].IsGoodPair, Is.True);
            Assert.That(entries[0].Open!.Header!.Tracks, Is.EqualTo(3));
            Assert.That(Directory.GetFiles(fixture.BackupDirectory).Select(Path.GetFileName), Has.All.Matches(PartName()));
            Assert.That(statuses[0].LastSuccessAt, Is.Not.Null);
            Assert.That(statuses[0].ErrorCode, Is.Null);
            Assert.That(statuses[1].LastSuccessAt, Is.Not.Null);
            Assert.That(Guid.Parse(result.SnapshotId).Version, Is.EqualTo(7));
        });
    }

    [Test]
    public async Task Snapshot_SecondOneOfTheSameDayGetsTheTimeInTheName()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromMinutes(2));

        await fixture.Service.RunNowAsync();

        var names = Directory.GetFiles(fixture.BackupDirectory).Select(Path.GetFileName).Order().ToList();
        Assert.That(names, Is.EqualTo(new[]
        {
            "library-2026-03-01-1202.pmbak", "library-2026-03-01.pmbak",
            "private-2026-03-01-1202.pmenc", "private-2026-03-01.pmenc",
        }));
    }

    [Test]
    public async Task ASnapshotTakenBeforeARestore_IsNotRecordedForTheRestoredLibraryAndKeepsTheReplacedOne()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var rig = RestoreRig.For(fixture);
        var restored = RestoreStatus.Failed;
        var service = fixture.CreateService(new ActingCrashPoint(CrashSteps.BackupSnapshotTaken, () =>
            restored = rig.Service.RestoreAsync(rig.Latest(), "correct horse", includeHistory: true).GetAwaiter().GetResult()));

        var late = await service.RunNowAsync();

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.EqualTo(RestoreStatus.Ready));
            Assert.That(late.IsGoodPair, Is.True);
            Assert.That(File.Exists(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.BeforeRestoreName)), Is.True);
            Assert.That(BackupFixture.Count(rig.LibraryDb, $"SELECT COUNT(*) FROM backup_status WHERE last_snapshot_id = '{late.SnapshotId}'"), Is.Zero);
        });

        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        await fixture.CreateService(null).RunNowAsync();
        Assert.That(File.Exists(Path.Combine(rig.DatabaseFolder, RestoreSwitcher.BeforeRestoreName)), Is.False, "a good pair of the library in place lets it go");
    }

    // While files change places the library is true only with the journal of the phone, and no backup has it.
    [TestCase("UPDATE enrichment_item SET write_state = 'swapped'", "UPDATE enrichment_item SET write_state = NULL", true)]
    [TestCase("UPDATE enrichment_item SET write_state = 'copying'", "UPDATE enrichment_item SET write_state = NULL", false)]
    [TestCase("INSERT INTO album_change (kind, state, created_at, updated_at) VALUES ('regroup', 'switched', 0, 0)", "UPDATE album_change SET state = 'done'", true)]
    public async Task Snapshot_WaitsUntilFilesHaveChangedPlaces(string begin, string end, bool settles)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var writer = fixture.Data.Library.Writer;
        await writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT OR IGNORE INTO enrichment_item (file_id, outcome, created_at, updated_at) SELECT id, 'kept', 0, 0 FROM file LIMIT 1");
            c.Execute(begin);
        });
        var waits = 0;
        var service = fixture.CreateService(new ActingCrashPoint(CrashSteps.BackupUnsettled, () =>
        {
            Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory), Is.Empty);
            if (++waits == 1 && settles) writer.ExecuteAsync(c => c.Execute(end)).Wait();
        }));
        service.SettlePause = TimeSpan.FromMilliseconds(1);

        Assert.That((await service.RunNowAsync()).IsGoodPair, Is.EqualTo(settles));
        Assert.That(waits, settles ? Is.EqualTo(1) : Is.GreaterThan(1));
        Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory), Has.Count.EqualTo(settles ? 1 : 0));
    }

    [Test]
    public async Task Snapshot_StaleTemporaryFilesAreRemovedAtTheStart()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        Directory.CreateDirectory(fixture.BackupDirectory);
        var stale = Path.Combine(fixture.BackupDirectory, ".library-2026-02-28.pmbak.tmp");
        File.WriteAllText(stale, "half");

        await fixture.Service.RunNowAsync();

        Assert.That(File.Exists(stale), Is.False);
    }

    [TestCase(CrashSteps.BackupTemporary)]
    [TestCase(CrashSteps.BackupPrivateRenamed)]
    [TestCase(CrashSteps.BackupOpenRenamed)]
    public async Task Snapshot_KilledAtAnyStepKeepsThePreviousPairWhole(string step)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var first = await fixture.Service.RunNowAsync();
        var before = Directory.GetFiles(fixture.BackupDirectory).Order().ToList();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var crashing = fixture.CreateService(new ThrowingCrashPoint(step));

        Assert.ThrowsAsync<SimulatedCrash>(() => crashing.RunNowAsync());

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        var good = entries.Where(e => e.IsGoodPair).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(before.All(File.Exists), Is.True, "the previous pair is untouched");
            Assert.That(good.Select(e => e.Id), Does.Contain(first.SnapshotId));
            if (step == CrashSteps.BackupTemporary)
            {
                Assert.That(Directory.GetFiles(fixture.BackupDirectory).Where(f => !Path.GetFileName(f).StartsWith('.')).Order(), Is.EqualTo(before), "no file with a final name");
            }

            if (step != CrashSteps.BackupOpenRenamed)
            {
                Assert.That(good, Has.Count.EqualTo(1), "the interrupted pair is not a good pair");
            }
        });

        // The next run completes the job and removes what the killed one left.
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var next = await fixture.CreateService(null).RunNowAsync();
        Assert.That(next.IsGoodPair, Is.True);
        Assert.That(Directory.GetFiles(fixture.BackupDirectory).Count(f => Path.GetFileName(f).StartsWith('.')), Is.Zero);
    }

    [Test]
    public async Task Retention_EighthPairEvictsTheFirst()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var ids = new List<string>();
        for (var day = 0; day < 8; day++)
        {
            ids.Add((await fixture.Service.RunNowAsync()).SnapshotId);
            fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        }

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);

        Assert.Multiple(() =>
        {
            Assert.That(entries, Has.Count.EqualTo(7));
            Assert.That(entries.Select(e => e.Id), Is.EquivalentTo(ids.Skip(1)));
            Assert.That(Directory.GetFiles(fixture.BackupDirectory), Has.Length.EqualTo(14));
        });
    }

    [Test]
    public async Task Retention_AWeekOfFailedPrivatePartsDeletesNoGoodPair()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var good = new List<string>();
        for (var day = 0; day < 7; day++)
        {
            good.Add((await fixture.Service.RunNowAsync()).SnapshotId);
            fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        }

        fixture.Device.Delete();
        for (var day = 0; day < 7; day++)
        {
            var failed = await fixture.Service.RunNowAsync();
            Assert.That(failed.Private.ErrorCode, Is.EqualTo(BackupCodes.NeedPassword));
            fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        }

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        Assert.That(entries.Where(e => e.IsGoodPair).Select(e => e.Id), Is.EquivalentTo(good));
    }

    [Test]
    public void Retention_PureRule_UnpairedPartsOlderThanTheOldestKeptPairGoNewerOnesStay()
    {
        var t0 = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        SnapshotEntry Good(int day) => new("id" + day, t0.AddDays(day), Part(SnapshotPart.Open, "o" + day, day, true), Part(SnapshotPart.Private, "p" + day, day, true));
        PartInfo Part(SnapshotPart part, string path, int day, bool ok)
        {
            var header = new PartHeader(part, "id" + day, t0.AddDays(day), 1, 0, 0, 0, PrivateExpected: true);
            return new PartInfo(path, part, ok ? PartStatus.Ok : PartStatus.Corrupt, header, t0.AddDays(day));
        }

        var entries = new List<SnapshotEntry>();
        for (var day = 12; day >= 3; day--)
        {
            entries.Add(Good(day));
        }

        entries.Add(new SnapshotEntry("lonely-old", t0.AddDays(2), null, Part(SnapshotPart.Private, "lonely-old.pmenc", 2, true)));
        entries.Add(new SnapshotEntry("lonely-new", t0.AddDays(11) + TimeSpan.FromHours(1), Part(SnapshotPart.Open, "lonely-new.pmbak", 11, true), null));
        entries = [.. entries.OrderByDescending(e => e.CreatedAt)];

        var delete = BackupRetention.FilesToDelete(entries);

        Assert.That(delete, Is.EquivalentTo(new[] { "o3", "p3", "o4", "p4", "o5", "p5", "lonely-old.pmenc" }));
    }

    [Test]
    public void Retention_AWeekOfEmptySnapshotsKeepsTheLastOneWithTracks()
    {
        var t0 = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        SnapshotEntry Good(int day, int tracks) => new("id" + day, t0.AddDays(day),
            new PartInfo("o" + day, SnapshotPart.Open, PartStatus.Ok, new PartHeader(SnapshotPart.Open, "id" + day, t0.AddDays(day), 1, tracks, 0, 0), t0.AddDays(day)), null);
        var entries = Enumerable.Range(3, 9).Select(day => Good(day, 0)).Append(Good(2, 5000)).Append(Good(1, 4000))
            .OrderByDescending(entry => entry.CreatedAt).ToList();

        Assert.That(BackupRetention.FilesToDelete(entries), Is.EquivalentTo(new[] { "o4", "o3", "o1" }));
    }

    [TestCase(null, Description = "the private part is lost")]
    [TestCase(PartStatus.Corrupt)]
    public void Retention_AWeekOfEmptySnapshotsKeepsTheLastOpenPartWithTracksWithoutItsPair(PartStatus? pair)
    {
        var t0 = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        SnapshotEntry Entry(int day, int tracks, PartStatus? secret)
        {
            var header = new PartHeader(SnapshotPart.Open, "id" + day, t0.AddDays(day), 1, tracks, 0, 0, PrivateExpected: true);
            return new("id" + day, t0.AddDays(day), new PartInfo("o-" + day, SnapshotPart.Open, PartStatus.Ok, header, t0.AddDays(day)),
                secret is { } status ? new PartInfo("p-" + day, SnapshotPart.Private, status, header with { Part = SnapshotPart.Private }, t0.AddDays(day)) : null);
        }

        var entries = Enumerable.Range(3, 8).Select(day => Entry(day, 0, PartStatus.Ok)).Append(Entry(2, 5000, pair)).Append(Entry(1, 4000, pair))
            .OrderByDescending(entry => entry.CreatedAt).ToList();

        Assert.That(BackupRetention.FilesToDelete(entries), Is.EquivalentTo(pair is null ? new[] { "o-3", "p-3", "o-1" } : ["o-3", "p-3", "o-1", "p-1"]));
    }

    [TestCase("library-2026-03-01.pmbak")]
    [TestCase("private-2026-03-01.pmenc")]
    public async Task Retention_WhatCannotBeReadNowStaysWithItsPairAndIsNotCalledDamaged(string unreadable)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        for (var day = 0; day < 8; day++)
        {
            // The storage fails on the day the retention would let go of the first pair.
            if (day == 7) fixture.Data.Files.ReadFailure = path => Path.GetFileName(path) == unreadable ? new IOException("the storage is busy") : null;
            Assert.That((await fixture.Service.RunNowAsync()).IsGoodPair, Is.True);
            fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        }

        var names = Directory.GetFiles(fixture.BackupDirectory).Select(Path.GetFileName).ToList();
        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        var parts = entries.SelectMany(SnapshotCatalog.Parts).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(entries, Has.Count.EqualTo(8), "the two parts are still one snapshot");
            Assert.That(names, Does.Contain("library-2026-03-01.pmbak").And.Contain("private-2026-03-01.pmenc"));
            Assert.That(parts.Single(p => Path.GetFileName(p.Path) == unreadable).Status, Is.EqualTo(PartStatus.Unreadable));
        });

        fixture.Data.Files.ReadFailure = null;
        Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory).Count(e => e.IsGoodPair), Is.EqualTo(8), "it was whole all the time");
        await fixture.Service.RunNowAsync();
        Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory), Has.Count.EqualTo(7));
    }

    [Test]
    public async Task ABusyKeyStore_IsAnErrorOfThisTryAndAsksForNoPassword()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        fixture.Device.Busy = true;

        var state = fixture.Service.KeyState;
        var backup = await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var restore = await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: true);

        Assert.Multiple(() =>
        {
            Assert.That(state, Is.EqualTo(BackupKeyState.Unavailable));
            Assert.That(backup.Open.Written, Is.True);
            Assert.That(backup.Private.ErrorCode, Is.EqualTo(BackupCodes.IoError));
            Assert.That(restore, Is.EqualTo(Core.DataSafety.Restore.RestoreStatus.Failed));
        });

        fixture.Device.Busy = false;
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That((await fixture.Service.RunNowAsync()).IsGoodPair, Is.True);
    }

    [Test]
    public async Task Disabled_SnapshotHoldsOnlyTheOpenPartAndThatIsAGoodPair()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var first = await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That(fixture.Service.SetPrivateEnabled(false), Is.True);

        var second = await fixture.Service.RunNowAsync();

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        var statuses = await fixture.Service.GetStatusAsync();
        Assert.Multiple(() =>
        {
            Assert.That(second.Open.Written, Is.True);
            Assert.That(second.Private, Is.EqualTo(new PartOutcome(false, BackupCodes.Disabled)));
            Assert.That(second.IsGoodPair, Is.True);
            Assert.That(entries[0].Id, Is.EqualTo(second.SnapshotId));
            Assert.That(entries[0].Private, Is.Null);
            Assert.That(entries[0].IsGoodPair, Is.True, "the open part alone is a pair while the private part is off");
            Assert.That(entries[1].Private, Is.Not.Null, "the earlier private part stays");
            Assert.That(statuses[1].ErrorCode, Is.EqualTo(BackupCodes.Disabled));
        });

        // The old private part still opens with the old password.
        var restored = Path.Combine(fixture.Data.Directories.WorkDirectory, "old.db");
        Directory.CreateDirectory(fixture.Data.Directories.WorkDirectory);
        PartBuilder.ReadPrivatePart(entries[1].Private!.Path, restored, h => PasswordWrap.Unwrap(h.Wrap!, "correct horse", new BclAeadCipher()), new BclAeadCipher(), new Core.Platform.LocalFileSystem());
        Assert.That(BackupFixture.Count(restored, "SELECT COUNT(*) FROM play_event"), Is.EqualTo(2));
        Assert.That(first.IsGoodPair, Is.True);
    }

    [Test]
    public async Task Disabled_EnablingAgainWritesBothPartsWithoutAPassword()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Service.SetPrivateEnabled(false);
        await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));

        Assert.That(fixture.Service.SetPrivateEnabled(true), Is.True);
        var result = await fixture.Service.RunNowAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Open.Written, Is.True);
            Assert.That(result.Private.Written, Is.True);
            Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory)[0].Open!.Header!.PrivateExpected, Is.True);
        });
    }

    [Test]
    public async Task Disabled_NoPasswordMeansTheOpenPartIsAGoodPairAlone()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);

        var result = await fixture.Service.RunNowAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsGoodPair, Is.True);
            Assert.That(result.Private.ErrorCode, Is.EqualTo(BackupCodes.Disabled));
            Assert.That(fixture.Service.SetPrivateEnabled(true), Is.False, "cannot be switched on without a password");
        });
    }

    [Test]
    public async Task Statuses_OpenWrittenPrivateFailedGiveDifferentStatuses()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        fixture.Device.Delete();

        var result = await fixture.Service.RunNowAsync();

        var statuses = await fixture.Service.GetStatusAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.IsGoodPair, Is.False);
            Assert.That(statuses[0].ErrorCode, Is.Null);
            Assert.That(statuses[0].LastSuccessAt, Is.Not.Null);
            Assert.That(statuses[1].ErrorCode, Is.EqualTo(BackupCodes.NeedPassword));
            Assert.That(statuses[1].LastSuccessAt, Is.Null);
            Assert.That(statuses[1].LastAttemptAt, Is.Not.Null);
            Assert.That(fixture.Service.KeyState, Is.EqualTo(BackupKeyState.NeedPassword));
        });

        Assert.That(fixture.Service.UnlockWithPassword("wrong one"), Is.False);
        Assert.That(fixture.Service.UnlockWithPassword("correct horse"), Is.True);
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That((await fixture.Service.RunNowAsync()).IsGoodPair, Is.True, "the password restored the key");
    }

    [Test]
    public async Task NoAccess_BothPartsSayNoAccessAndPreviousPairsAreIntact()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var before = Directory.GetFiles(fixture.BackupDirectory).Order().ToList();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        fixture.Data.Library.Storage.HasCollectionAccess = false;

        var result = await fixture.Service.RunNowAsync();

        var statuses = await fixture.Service.GetStatusAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Open.ErrorCode, Is.EqualTo(BackupCodes.NoAccess));
            Assert.That(result.Private.ErrorCode, Is.EqualTo(BackupCodes.NoAccess));
            Assert.That(statuses.Select(s => s.ErrorCode), Is.All.EqualTo(BackupCodes.NoAccess));
            Assert.That(Directory.GetFiles(fixture.BackupDirectory).Order(), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task NoSpace_WritesNothingAndKeepsPreviousPairs()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var before = Directory.GetFiles(fixture.BackupDirectory).Order().ToList();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        fixture.Data.Files.FreeSpace = 1000;

        var result = await fixture.Service.RunNowAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Open.ErrorCode, Is.EqualTo(BackupCodes.NoSpace));
            Assert.That(result.Private.ErrorCode, Is.EqualTo(BackupCodes.NoSpace));
            Assert.That(Directory.GetFiles(fixture.BackupDirectory).Order(), Is.EqualTo(before));
        });
    }

    [Test]
    public async Task WriteError_OfThePartsGivesIoErrorAndLeavesNoTemporaryFile()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        fixture.Data.Files.BeforeMove = (_, _) => throw new IOException("disk error");

        var result = await fixture.Service.RunNowAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Open.ErrorCode, Is.EqualTo(BackupCodes.IoError));
            Assert.That(Directory.GetFiles(fixture.BackupDirectory).Count(f => Path.GetFileName(f).StartsWith('.')), Is.Zero);
            Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory).Count(e => e.IsGoodPair), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task CatchUp_IsDueAfter36HoursOrWhenThereWasNoSnapshot()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        Assert.That(await fixture.Service.NeedsCatchUpAsync(), Is.True, "never written");

        await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromHours(35));
        Assert.That(await fixture.Service.NeedsCatchUpAsync(), Is.False);

        fixture.Data.Library.Time.Advance(TimeSpan.FromHours(2));
        Assert.That(await fixture.Service.NeedsCatchUpAsync(), Is.True);

        fixture.Data.Library.Storage.HasCollectionAccess = false;
        Assert.That(await fixture.Service.NeedsCatchUpAsync(), Is.False, "nothing can be written without access");
    }

    [Test]
    public async Task RunNow_WhileRunningJoinsTheSnapshotInsteadOfStartingAnotherOne()
    {
        await using var fixture = await BackupFixture.CreateAsync();

        var first = fixture.Service.RunNowAsync();
        var second = fixture.Service.RunNowAsync();
        await Task.WhenAll(first, second);

        Assert.That((await first).SnapshotId, Is.EqualTo((await second).SnapshotId));
        Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RunNow_ThatJoinedASnapshotTheSystemStoppedMakesItsOwn()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var writer = fixture.Data.Library.Writer;
        await writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT OR IGNORE INTO enrichment_item (file_id, outcome, created_at, updated_at) SELECT id, 'kept', 0, 0 FROM file LIMIT 1");
            c.Execute("UPDATE enrichment_item SET write_state = 'swapped'");
        });
        using var night = new CancellationTokenSource();
        BackupService service = null!;
        Task<SnapshotResult>? owner = null;
        service = fixture.CreateService(new ActingCrashPoint(CrashSteps.BackupUnsettled, () =>
        {
            // «Back up now» comes while the nightly snapshot waits, and then the system stops the nightly job.
            owner = service.RunNowAsync();
            writer.ExecuteAsync(c => c.Execute("UPDATE enrichment_item SET write_state = NULL")).Wait();
            night.Cancel();
        }));

        Assert.CatchAsync<OperationCanceledException>(() => service.RunNowAsync(cancellationToken: night.Token));

        Assert.That((await owner!).IsGoodPair, Is.True);
        Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task RunNow_ReportsProgressThroughTheStages()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var stages = new List<BackupStage>();

        await fixture.Service.RunNowAsync(new SynchronousProgress<BackupProgress>(p => stages.Add(p.Stage)));

        Assert.That(stages, Is.EqualTo(stages.OrderBy(s => s)).And.Contain(BackupStage.OpenPart).And.Contain(BackupStage.Writing).And.Contain(BackupStage.Finishing));
    }

    [Test]
    public async Task GoodPair_RemovesTheDatabaseKeptBeforeARestore()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var kept = Path.Combine(fixture.Data.Directories.DatabaseDirectory, "library.before-restore.db");
        File.WriteAllText(kept, "old library");

        await fixture.Service.RunNowAsync();

        Assert.That(File.Exists(kept), Is.False);
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value)
        {
            handler(value);
        }
    }
}

public sealed class CatalogTests
{
    [Test]
    public async Task Scan_PartsWithDifferentIdsAreNotJoinedAndACorruptPairIsSkipped()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var a = await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var b = await fixture.Service.RunNowAsync();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        var c = await fixture.Service.RunNowAsync();
        var second = fixture.Catalog.Scan(fixture.BackupDirectory).Single(e => e.Id == b.SnapshotId);

        // Swap the private part of the oldest pair with the one of the second: the IDs say they do not belong together.
        File.Copy(second.Private!.Path, fixture.Catalog.Scan(fixture.BackupDirectory).Single(e => e.Id == a.SnapshotId).Private!.Path, overwrite: true);
        // Break the open part of the newest pair.
        var newest = fixture.Catalog.Scan(fixture.BackupDirectory).Single(e => e.Id == c.SnapshotId);
        var bytes = File.ReadAllBytes(newest.Open!.Path);
        bytes[^3] ^= 0xFF;
        File.WriteAllBytes(newest.Open.Path, bytes);

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        var preferred = SnapshotCatalog.Preferred(entries);

        Assert.Multiple(() =>
        {
            Assert.That(entries.Single(e => e.Id == c.SnapshotId).IsGoodPair, Is.False);
            Assert.That(entries.Single(e => e.Id == c.SnapshotId).Open!.Status, Is.EqualTo(PartStatus.Corrupt));
            Assert.That(entries.Single(e => e.Id == b.SnapshotId).IsGoodPair, Is.True);
            Assert.That(entries.Single(e => e.Id == a.SnapshotId).Private, Is.Null, "the swapped part carries another ID and is not joined");
            Assert.That(entries.Single(e => e.Id == a.SnapshotId).IsGoodPair, Is.False);
            Assert.That(preferred!.Id, Is.EqualTo(b.SnapshotId), "the latest good pair");
        });
    }

    [Test]
    public async Task Scan_OpenPartWithoutAPairIsOfferedWhenThereIsNoGoodPair()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var entry = fixture.Catalog.Scan(fixture.BackupDirectory).Single();
        File.Delete(entry.Private!.Path);

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        var preferred = SnapshotCatalog.Preferred(entries);

        Assert.Multiple(() =>
        {
            Assert.That(entries.Single().IsGoodPair, Is.False);
            Assert.That(preferred, Is.Not.Null);
            Assert.That(preferred!.Private, Is.Null);
        });
    }

    [Test]
    public void Check_AHeaderWithNullsIsDamagedAndDoesNotThrow()
    {
        var json = """{"id":"a","created":"2026-03-01T00:00:00Z","schema":1,"tracks":1,"playlists":0,"files":1,"blockSize":1048576,"noncePrefix":null,"wrap":null}"""u8.ToArray();
        byte[] bytes = [.. "PMENC"u8, 1, .. BitConverter.GetBytes(json.Length), .. json];
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            Assert.That(PartFile.Check(path, out _, new Core.Platform.LocalFileSystem()), Is.EqualTo(PartStatus.Corrupt));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Scan_ACopyOfANewerVersionIsMarkedAndNotOffered()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        var entry = fixture.Catalog.Scan(fixture.BackupDirectory).Single();
        var bytes = File.ReadAllBytes(entry.Open!.Path);
        bytes[5] = PartFile.FormatVersion + 1;
        File.WriteAllBytes(entry.Open.Path, bytes);

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);

        Assert.Multiple(() =>
        {
            Assert.That(entries.Single(e => e.Open is not null).Open!.Status, Is.EqualTo(PartStatus.NewerVersion));
            Assert.That(SnapshotCatalog.Preferred(entries), Is.Null);
        });
    }

    [Test]
    public async Task Scan_AnImpossibleTimeInANameHidesNoOtherSnapshot()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var whole = await fixture.Service.RunNowAsync();
        File.WriteAllText(Path.Combine(fixture.BackupDirectory, "library-9999-12-31-9999.pmbak"), "cut");

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);

        Assert.That(entries, Has.Count.EqualTo(2));
        Assert.That(SnapshotCatalog.Preferred(entries)?.Id, Is.EqualTo(whole.SnapshotId));
    }

    [Test]
    public async Task Scan_AReadThatReturnsLessThanAskedIsNoDamage()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await fixture.Service.RunNowAsync();
        fixture.Data.Files.ShortReads = true;

        var entry = fixture.Catalog.Scan(fixture.BackupDirectory).Single();

        Assert.That((entry.Open!.Status, entry.Private!.Status), Is.EqualTo((PartStatus.Ok, PartStatus.Ok)));
    }

    [Test]
    public async Task Scan_FolderThatDoesNotExistIsEmpty()
    {
        await using var fixture = await BackupFixture.CreateAsync();

        Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory), Is.Empty);
    }
}
