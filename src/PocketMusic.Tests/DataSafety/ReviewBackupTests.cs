using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.DataSafety;

/// <summary>
/// Backup behaviour found wanting in review: names of snapshots, one consistent view for both parts, authenticity of pairs,
/// partial failures, unpublished tracks, keys, KDF bounds, playlists files and the status of the private part.
/// </summary>
public sealed class ReviewBackupTests
{
    [Test]
    public async Task ThreeSnapshotsAtTheSameMinute_EachGetsItsOwnNamesAndEarlierPairsStayWhole()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);

        for (var i = 0; i < 3; i++)
        {
            var result = await fixture.Service.RunNowAsync();
            Assert.That(result.IsGoodPair, Is.True, "snapshot " + (i + 1));
        }

        var names = Directory.GetFiles(fixture.BackupDirectory).Select(Path.GetFileName).ToList();
        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        Assert.Multiple(() =>
        {
            Assert.That(names, Has.Count.EqualTo(6));
            Assert.That(names.Distinct().Count(), Is.EqualTo(6));
            Assert.That(entries, Has.Count.EqualTo(3));
            Assert.That(entries.All(e => e.IsGoodPair), Is.True);
        });
    }

    [Test]
    public async Task KillBetweenTheRenamesOfASecondSnapshot_LeavesTheFirstPairUntouched()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);
        await fixture.Service.RunNowAsync();
        var before = Directory.GetFiles(fixture.BackupDirectory).ToDictionary(f => f, f => File.ReadAllBytes(f));
        fixture.CreateService(new ThrowingCrashPoint(CrashSteps.BackupPrivateRenamed));

        Assert.ThrowsAsync<SimulatedCrash>(() => fixture.Service.RunNowAsync());

        Assert.Multiple(() =>
        {
            foreach (var (path, bytes) in before)
            {
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes), Path.GetFileName(path));
            }

            Assert.That(fixture.Catalog.Scan(fixture.BackupDirectory).Count(e => e.IsGoodPair), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task SwitchingThePrivatePartOffBetweenSnapshots_KeepsTheEarlierPairTogether()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);
        var first = await fixture.Service.RunNowAsync();
        fixture.Service.SetPrivateEnabled(false);

        var second = await fixture.Service.RunNowAsync();

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        Assert.Multiple(() =>
        {
            Assert.That(second.Open.Written, Is.True);
            Assert.That(entries, Has.Count.EqualTo(2));
            Assert.That(entries.Single(e => e.Id == first.SnapshotId).IsGoodPair, Is.True, "the first pair still has both parts");
            Assert.That(entries.Single(e => e.Id == first.SnapshotId).Private, Is.Not.Null);
            Assert.That(entries.Single(e => e.Id == second.SnapshotId).Private, Is.Null);
        });
    }

    [Test]
    public async Task ARowCommittedBetweenTheTwoExportSteps_IsInNeitherPartAndNoPrivateRowPointsAtAMissingTrack()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 3);
        fixture.CreateService(new HookCrashPoint(CrashSteps.BackupSnapshotTaken, () =>
        {
            var result = fixture.Data.Publisher.PublishAsync(fixture.Data.Share(fixture.Data.Stage("Поздний трек", "Группа"))).GetAwaiter().GetResult();
            fixture.Data.Library.Writer.ExecuteAsync(c =>
            {
                var recId = c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", result.TrackId!.Value));
                c.Execute(
                    """
                    INSERT INTO play_event (
                        track_id, recording_id, session_id, started_at_utc, tz_offset_min, duration_ms, played_ms, max_pos_ms,
                        surface_type, initiated_by, route, last_checkpoint_at_utc, counted)
                    VALUES (@t, @r, 'late', 1, 0, 1000, 1, 1, 'tracks', 'user', 'speaker', 1, 0)
                    """,
                    ("@t", result.TrackId!.Value), ("@r", recId));
            }).GetAwaiter().GetResult();
        }));

        var snapshot = await fixture.Service.RunNowAsync();

        Assert.That(snapshot.IsGoodPair, Is.True);
        var openDb = Path.Combine(fixture.Data.Library.Root, "open.check.db");
        var privateDb = Path.Combine(fixture.Data.Library.Root, "private.check.db");
        PartBuilder.ReadOpenPart(snapshot.Open.Path!, openDb, new Core.Platform.LocalFileSystem());
        var key = fixture.Keys.TryGetDataKey()!;
        PartBuilder.ReadPrivatePart(snapshot.Private.Path!, privateDb, _ => (byte[])key.Clone(), fixture.Keys.Cipher, new Core.Platform.LocalFileSystem());
        var lateTrack = fixture.Data.Library.Count("SELECT MAX(id) FROM track");
        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(openDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3), "the late track is not in the open part");
            Assert.That(BackupFixture.Count(privateDb, $"SELECT COUNT(*) FROM play_event WHERE track_id = {lateTrack}"), Is.Zero, "and its event is not in the private part");
        });
    }

    [Test]
    public async Task APrivatePartWithOneChangedCiphertextByte_IsNotAGoodPairAndRetentionKeepsTheSevenGoodOnes()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);
        SnapshotResult? last = null;
        for (var i = 0; i < 8; i++)
        {
            fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
            last = await fixture.Service.RunNowAsync();
        }

        var path = last!.Private.Path!;
        var bytes = File.ReadAllBytes(path);
        bytes[^20] ^= 0xFF;
        File.WriteAllBytes(path, bytes);

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);
        Assert.Multiple(() =>
        {
            Assert.That(entries.Single(e => e.Id == last.SnapshotId).IsGoodPair, Is.False, "the lengths are right, the bytes are not");
            Assert.That(entries.Count(e => e.IsGoodPair), Is.EqualTo(6));
        });
    }

    [Test]
    public async Task OneChangedByteOfTheEighthPrivatePart_DoesNotLetRetentionDeleteTheOldestGoodPair()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);
        for (var i = 0; i < 7; i++)
        {
            fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
            await fixture.Service.RunNowAsync();
        }

        var oldest = fixture.Catalog.Scan(fixture.BackupDirectory).Last();
        fixture.Data.Library.Time.Advance(TimeSpan.FromDays(1));
        fixture.Data.Files.CorruptCopies = 0;
        var eighth = await fixture.Service.RunNowAsync();

        // The eighth pair is good, so the oldest goes; now do it again with a damaged eighth: nothing is deleted for it.
        Assert.That(eighth.IsGoodPair, Is.True);
        var kept = fixture.Catalog.Scan(fixture.BackupDirectory);
        Assert.That(kept.Count(e => e.IsGoodPair), Is.EqualTo(7));
        Assert.That(kept.Any(e => e.Id == oldest.Id), Is.False);
        var newest = kept.First();
        var damaged = newest.Private!.Path;
        var bytes = File.ReadAllBytes(damaged);
        bytes[^20] ^= 0xFF;
        File.WriteAllBytes(damaged, bytes);

        var entries = fixture.Catalog.Scan(fixture.BackupDirectory);

        Assert.That(BackupRetention.FilesToDelete(entries), Is.Empty, "the damaged pair does not count towards the seven");
    }

    [Test]
    public async Task FailureOnTheSecondRename_ReportsEachPartByWhatIsOnTheDisk()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);
        fixture.Data.Files.BeforeMove = (_, to) =>
        {
            if (to.EndsWith(".pmbak", StringComparison.Ordinal))
            {
                throw new IOException("the open part cannot be renamed");
            }
        };

        var result = await fixture.Service.RunNowAsync();

        var statuses = await fixture.Service.GetStatusAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Private.Written, Is.True, "the private part has its final name");
            Assert.That(File.Exists(result.Private.Path), Is.True);
            Assert.That(result.Open.Written, Is.False);
            Assert.That(result.Open.ErrorCode, Is.EqualTo(BackupCodes.IoError));
            Assert.That(statuses[0].ErrorCode, Is.EqualTo(BackupCodes.IoError));
            Assert.That(statuses[1].LastSuccessAt, Is.Not.Null);
            Assert.That(statuses[1].ErrorCode, Is.Null);
            Assert.That(Directory.GetFiles(fixture.BackupDirectory, "*.pmbak"), Is.Empty);
        });
    }

    [Test]
    public async Task ShortOfSpaceOnTheWorkVolume_IsNoSpaceAndNothingIsWritten()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);
        var work = fixture.Data.Directories.WorkDirectory;
        fixture.Data.Files.FreeSpaceFor = path => path.StartsWith(work, StringComparison.Ordinal) ? 1000 : null;

        var result = await fixture.Service.RunNowAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Open.ErrorCode, Is.EqualTo(BackupCodes.NoSpace));
            Assert.That(result.Private.ErrorCode, Is.EqualTo(BackupCodes.NoSpace));
            Assert.That(Directory.GetFiles(fixture.BackupDirectory), Is.Empty);
        });
    }

    [Test]
    public async Task ADiskFullErrorWhileWriting_IsNoSpaceNotAGenericError()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);
        fixture.Data.Files.BeforeMove = (_, _) => throw new IOException("No space left on device");

        var result = await fixture.Service.RunNowAsync();

        Assert.That(result.Open.ErrorCode, Is.EqualTo(BackupCodes.NoSpace));
    }

    [Test]
    public async Task ATrackWhoseOnlyFileIsStillBeingPublished_IsInNoPartAndNeitherAreItsReferences()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 3);
        await fixture.Data.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO recording (id, title) VALUES (99, 'Pending Recording')");
            c.Execute("INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (99, 99, 'pending', 1)");
            c.Execute("INSERT INTO file (id, path, size, mtime, container, codec, publish_state, tags_read_at) VALUES (99, '/x/pending.mp3', 1, 1, 'mp3', 'mp3', 'publishing', 1)");
            c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (99, 99, 1)");
            c.Execute("INSERT INTO playlist_item (playlist_id, pos, track_id) VALUES (1, 5, 99)");
            c.Execute(
                """
                INSERT INTO play_event (
                    track_id, recording_id, session_id, started_at_utc, tz_offset_min, duration_ms, played_ms, max_pos_ms,
                    surface_type, initiated_by, route, last_checkpoint_at_utc, counted)
                VALUES (99, 99, 'pending-s', 1, 0, 1000, 1, 1, 'tracks', 'user', 'speaker', 1, 0)
                """);
            c.Execute(
                """
                INSERT INTO play_event (
                    track_id, recording_id, session_id, started_at_utc, tz_offset_min, duration_ms, played_ms, max_pos_ms,
                    surface_type, initiated_by, route, prev_track_id, last_checkpoint_at_utc, counted)
                SELECT 1, recording_id, 'pending-s', 2, 0, 1000, 1, 1, 'tracks', 'auto', 'speaker', 99, 2, 0 FROM track WHERE id = 1
                """);
            c.Execute(
                """
                INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface, context_track_id)
                VALUES ('recording', 99, 'like', 1, 'tracks', 99)
                """);
        });
        var openDb = Path.Combine(fixture.Data.Library.Root, "open.pending.db");
        var privateDb = Path.Combine(fixture.Data.Library.Root, "private.pending.db");

        PartBuilder.BuildDatabase(fixture.Data.Library.Database.Path, TableClass.Open, openDb);
        PartBuilder.BuildDatabase(fixture.Data.Library.Database.Path, TableClass.Private, privateDb);

        Assert.Multiple(() =>
        {
            Assert.That(BackupFixture.Count(openDb, "SELECT COUNT(*) FROM track WHERE id = 99"), Is.Zero);
            Assert.That(BackupFixture.Count(openDb, "SELECT COUNT(*) FROM file WHERE id = 99"), Is.Zero);
            Assert.That(BackupFixture.Count(openDb, "SELECT COUNT(*) FROM track_file WHERE track_id = 99"), Is.Zero);
            Assert.That(BackupFixture.Count(openDb, "SELECT COUNT(*) FROM playlist_item WHERE track_id = 99"), Is.Zero);
            Assert.That(BackupFixture.Count(openDb, "SELECT COUNT(*) FROM feedback WHERE context_track_id = 99"), Is.Zero, "no reference to the track");
            Assert.That(BackupFixture.Count(openDb, "SELECT COUNT(*) FROM feedback WHERE target_type = 'recording' AND target_id = 99"), Is.EqualTo(1), "the ♥ of the recording stays");
            Assert.That(BackupFixture.Count(openDb, "SELECT COUNT(*) FROM track"), Is.EqualTo(3), "the three published tracks stay");
            Assert.That(BackupFixture.Count(privateDb, "SELECT COUNT(*) FROM play_event WHERE track_id = 99"), Is.Zero);
            Assert.That(BackupFixture.Count(privateDb, "SELECT COUNT(*) FROM play_event"), Is.EqualTo(3), "the history of the published tracks stays");
            Assert.That(BackupFixture.Count(privateDb, "SELECT COUNT(*) FROM play_event WHERE prev_track_id = 99"), Is.Zero, "no reference to the track");
        });
    }

    [Test]
    public async Task TheKeyAndItsPasswordWrapAreReadAsOnePair_AndTheKeyStateIsOneFile()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0);
        Assert.That(fixture.Passwords.TrySet("первый пароль", "первый пароль"), Is.EqualTo(PasswordResult.Accepted));
        Assert.That(fixture.Passwords.TrySet("второй пароль", "второй пароль"), Is.EqualTo(PasswordResult.Accepted));

        var (key, block) = fixture.Keys.TryGetKeys()!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(PasswordWrap.Unwrap(block, "второй пароль", fixture.Keys.Cipher), Is.EqualTo(key), "the wrap in the pair belongs to the key in the pair");
            Assert.That(Directory.GetFiles(fixture.Data.Directories.KeysDirectory, "backup-keys.bin*").Select(Path.GetFileName), Is.EqualTo(new[] { "backup-keys.bin" }));
        });
    }

    [Test]
    public async Task AdoptedKeyIsRolledBackToTheEarlierOne()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 0);
        var original = fixture.Keys.TryGetDataKey()!;
        var otherKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var otherWrap = PasswordWrap.Create(otherKey, "чужой пароль", fixture.Keys.Cipher);

        fixture.Keys.BeginAdopt(otherKey, otherWrap);
        Assert.That(fixture.Keys.TryGetDataKey(), Is.EqualTo(otherKey));
        fixture.Keys.RollbackAdopt();

        Assert.Multiple(() =>
        {
            Assert.That(fixture.Keys.TryGetDataKey(), Is.EqualTo(original));
            Assert.That(Directory.GetFiles(fixture.Data.Directories.KeysDirectory, "*.prev"), Is.Empty);
        });
    }

    [Test]
    public void KdfSettingsFromADamagedHeader_AreRefusedBeforeAnythingIsDerived()
    {
        var salt = new byte[16];
        var password = new byte[] { 1, 2, 3 };
        Assert.Multiple(() =>
        {
            Assert.Throws<BackupCorruptException>(() => Kdf.DeriveKey(password, new KdfParameters(Kdf.Argon2id, int.MaxValue, 3, 1, salt)), "memory");
            Assert.Throws<BackupCorruptException>(() => Kdf.DeriveKey(password, new KdfParameters(Kdf.Argon2id, 1024, int.MaxValue, 1, salt)), "iterations");
            Assert.Throws<BackupCorruptException>(() => Kdf.DeriveKey(password, new KdfParameters(Kdf.Argon2id, 1024, 1, 0, salt)), "parallelism");
            Assert.Throws<BackupCorruptException>(() => Kdf.DeriveKey(password, new KdfParameters(Kdf.Pbkdf2Sha256, 0, int.MaxValue, 1, salt)), "pbkdf2 iterations");
            Assert.Throws<BackupCorruptException>(() => Kdf.DeriveKey(password, new KdfParameters(Kdf.Argon2id, 1024, 1, 1, [])), "salt");
            Assert.Throws<NotSupportedException>(() => Kdf.DeriveKey(password, new KdfParameters("scrypt", 1024, 1, 1, salt)), "algorithm");
        });
    }

    [Test]
    public void AWrapBlockWithTheWrongNonceOrWrappedLength_IsCorruptNotAWrongPassword()
    {
        var cipher = new BclAeadCipher();
        var good = PasswordWrap.Create(new byte[32], "пароль для проверки", cipher, new KdfParameters(Kdf.Argon2id, 1024, 1, 1, new byte[16]));

        Assert.Multiple(() =>
        {
            Assert.Throws<BackupCorruptException>(() => PasswordWrap.Unwrap(good with { Nonce = new byte[3] }, "пароль для проверки", cipher));
            Assert.Throws<BackupCorruptException>(() => PasswordWrap.Unwrap(good with { Wrapped = new byte[5] }, "пароль для проверки", cipher));
            Assert.Throws<WrongPasswordException>(() => PasswordWrap.Unwrap(good, "другой пароль", cipher));
        });
    }

    [Test]
    public async Task APlaylistThatCouldNotBeRewritten_KeepsItsEarlierFile()
    {
        await using var fixture = await BackupFixture.CreateAsync(tracks: 3);
        await fixture.Service.RunNowAsync();
        var file = Path.Combine(fixture.PlaylistsDirectory, "Дорога.m3u8");
        Assert.That(File.Exists(file), Is.True);
        var before = File.ReadAllText(file);

        // A directory sits where the hidden temporary file would go, so the rewrite fails.
        Directory.CreateDirectory(Path.Combine(fixture.PlaylistsDirectory, ".Дорога.m3u8.tmp"));
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(file), Is.True, "the playlist still exists, so its file is not deleted");
            Assert.That(File.ReadAllText(file), Is.EqualTo(before));
        });
        Directory.Delete(Path.Combine(fixture.PlaylistsDirectory, ".Дорога.m3u8.tmp"));
        await fixture.Data.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM playlist WHERE id = 1"));
        await fixture.Playlists.ExportAsync(fixture.Data.Library.CollectionRoot);
        Assert.That(File.Exists(file), Is.False, "a removed playlist loses its file");
    }

    [Test]
    public async Task PrivateStatus_FollowsTheSettingAtOnce_AndKeepsTheLastSuccess()
    {
        await using var noPassword = await BackupFixture.CreateAsync(tracks: 0, password: false);
        Assert.That((await noPassword.Service.GetStatusAsync())[1].ErrorCode, Is.EqualTo(BackupCodes.Disabled), "no password, so the part is off before any snapshot");

        await using var fixture = await BackupFixture.CreateAsync(tracks: 1);
        Assert.That((await fixture.Service.GetStatusAsync())[1].ErrorCode, Is.Null, "on, nothing has failed");
        await fixture.Service.RunNowAsync();

        fixture.Service.SetPrivateEnabled(false);
        var off = (await fixture.Service.GetStatusAsync())[1];
        fixture.Service.SetPrivateEnabled(true);
        var on = (await fixture.Service.GetStatusAsync())[1];

        Assert.Multiple(() =>
        {
            Assert.That(off.ErrorCode, Is.EqualTo(BackupCodes.Disabled), "«Выключена» at once, without another run");
            Assert.That(off.LastSuccessAt, Is.Not.Null, "the last success stays");
            Assert.That(on.ErrorCode, Is.Null);
        });
    }

    private sealed class HookCrashPoint(string step, Action hook) : ICrashPoint
    {
        public void Reach(string reached)
        {
            if (reached == step)
            {
                hook();
            }
        }
    }
}
