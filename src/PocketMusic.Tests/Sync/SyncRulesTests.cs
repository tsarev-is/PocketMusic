using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Restore;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Sync;
using PocketMusic.Sync;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// The parts of the sync that need no two libraries.
/// </summary>
public sealed class SyncRulesTests
{
    private static readonly string Hash = new('a', 64);

    [Test]
    public async Task TheReasonOfAnEnd_Arrives_WhenTheOtherSideWasAboutToSpeak()
    {
        using var door = LanSockets.Listen(0);
        var accepted = door.AcceptAsync(CancellationToken.None);
        await using var guest = new SyncChannel(await LanSockets.ConnectAsync(IPAddress.Loopback, door.Port, CancellationToken.None));
        var host = new SyncChannel(await accepted);

        await host.StopAsync(SyncFailure.Busy);
        var closed = host.DisposeAsync();
        await Task.Delay(100);
        // It has not read the reason yet and goes on to speak.
        for (var i = 0; i < 3; i++)
            await guest.SendAsync(SyncFrame.Clock, new(0), SyncJson.Default.SyncClock, CancellationToken.None);

        var ended = Assert.ThrowsAsync<SyncException>(() => guest.ReadAsync(CancellationToken.None))!;
        Assert.That(ended.Reason, Is.EqualTo(SyncFailure.Busy));
        await guest.DisposeAsync();
        await closed;
    }

    [Test]
    public void ACode_IsReadBack_AsTypedAndAsPicture()
    {
        var code = new SyncCode([IPAddress.Parse("192.168.1.20"), IPAddress.Parse("10.0.0.7")], 47816, [1, 2, 3, 4, 5, 6, 7, 255], [.. Enumerable.Range(0, 32).Select(i => (byte)i)]);

        var picture = SyncCode.Parse(code.ToPicture())!;
        var typed = code.ToTyped(code.Addresses[0]);
        var hand = SyncCode.Parse(" " + typed.ToLowerInvariant().Replace('-', ' ').Replace('0', 'o'))!;

        Assert.Multiple(() =>
        {
            Assert.That(picture.Addresses, Is.EqualTo(code.Addresses));
            Assert.That((picture.Port, picture.Secret, picture.Fingerprint), Is.EqualTo((47816, code.Secret, code.Fingerprint)));
            Assert.That(typed, Does.Match("^([0-9A-Z]{4}-){5}[0-9A-Z]{4}$"));
            Assert.That(hand.Addresses, Is.EqualTo(new[] { code.Addresses[0] }));
            Assert.That((hand.Port, hand.Secret, hand.Fingerprint), Is.EqualTo((47816, code.Secret, (byte[]?)null)));
        });
        var letters = typed.ToCharArray();
        letters[6] = letters[6] == 'A' ? 'B' : 'A';
        foreach (var wrong in new[] { new(letters), "", null, "https://example.org", "PMSYNC1-", "PMSYNC1-ZZZZ", typed[..^1], new string('0', 5000) })
            Assert.That(SyncCode.Parse(wrong), Is.Null, wrong);
        Assert.That(SyncCode.Parse((code with { Addresses = [IPAddress.Parse("93.184.216.34")] }).ToPicture()), Is.Null, "an address of the internet");
    }

    [Test]
    public void TheQrCode_IsReadByTheReaderOfThePhone()
    {
        var text = new SyncCode([.. Enumerable.Range(1, 4).Select(i => new IPAddress([192, 168, 1, (byte)i]))], 47816, new byte[8], new byte[32]).ToPicture();
        var squares = QrCodes.Make(text);
        const int scale = 6, quiet = 4;
        var side = (squares.Length + 2 * quiet) * scale;
        // A frame of a camera: grey, wider than it is high, with rows longer than the picture.
        var (width, height, stride) = (side + 200, side + 60, side + 232);
        var light = Enumerable.Repeat((byte)200, stride * height).ToArray();
        for (var y = 0; y < squares.Length * scale; y++)
        {
            for (var x = 0; x < squares.Length * scale; x++)
            {
                if (squares[y / scale][x / scale])
                    light[(y + 30 + quiet * scale) * stride + x + 90 + quiet * scale] = 40;
            }
        }

        Assert.That(QrCodes.Read(light, stride, width, height), Is.EqualTo(text));
        Assert.That(QrCodes.Read(new byte[stride * height], stride, width, height), Is.Null);
    }

    [TestCase("10.1.2.3", true)]
    [TestCase("172.16.0.1", true)]
    [TestCase("172.32.0.1", false)]
    [TestCase("192.168.178.20", true)]
    [TestCase("169.254.10.10", true)]
    [TestCase("127.0.0.1", true)]
    [TestCase("8.8.8.8", false)]
    [TestCase("100.64.0.1", false)]
    [TestCase("0.0.0.0", false)]
    [TestCase("255.255.255.255", false)]
    [TestCase("::1", false)]
    [TestCase("2001:db8::1", false)]
    [TestCase("::ffff:192.168.1.1", true)]
    [TestCase("::ffff:8.8.8.8", false)]
    public async Task OnlyTheLocalNetwork_IsConnectedTo(string address, bool local)
    {
        Assert.That(LanSockets.IsLocal(IPAddress.Parse(address)), Is.EqualTo(local));
        if (local)
            return;
        var refused = Assert.ThrowsAsync<IOException>(() => LanSockets.ConnectAsync(IPAddress.Parse(address), 443, CancellationToken.None))!;
        Assert.That(refused.InnerException, Is.Null, "no socket was tried");
        await Task.CompletedTask;
    }

    [Test]
    public void AList_FromTheOtherSide_IsCutToWhatItMayHold()
    {
        static string Uid(int n) => n.ToString("x32");
        var list = new SyncList();
        list.Tracks.Add(new(1, Uid(1), ["../../etc", Hash.ToUpperInvariant(), Hash], new("a\0b\r\nc", new string('x', 5000), "\u0007", null)) { Size = 10, Available = true, At = -5 });
        list.Tracks.Add(new(1, Uid(2), [Hash], new("the same number again", null, null, null)));
        list.Tracks.Add(new(2, Uid(3), ["not a hash"], new(null, null, null, null)) { Size = 10, Available = true, At = long.MaxValue, There = "../x" });
        list.Tracks.Add(new(3, Uid(4), [Hash], new("too big", null, null, null)) { Size = long.MaxValue });
        list.Tracks.Add(new(-4, Uid(5), [Hash], new("no number", null, null, null)));
        list.Tracks.Add(new(5, "x", [Hash], new("no uid", null, null, null)));
        list.Tracks.Add(new(6, Uid(1), [Hash], new("the same uid again", null, null, null)));
        list.Marks.Add(new("recording", "like", "x", null, null, true, 1, true));
        list.Marks.Add(new("artist", "delete", "x", null, null, true, 1, true));
        list.Playlists.Add(new("../../../x", "bad", null, [], 1, true));
        list.Playlists.Add(new(new('b', 32), "good", null, null!, 1, true));

        var clean = SyncGuard.Clean(list);

        Assert.Multiple(() =>
        {
            Assert.That(clean.Tracks.Select(t => t.Id), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(clean.Tracks[1].There, Is.Null);
            Assert.That(clean.Tracks[0].Files, Is.EqualTo(new[] { Hash }));
            Assert.That((clean.Tracks[0].Tags.Title, clean.Tracks[0].Tags.Artist!.Length, clean.Tracks[0].Tags.Album, clean.Tracks[0].At), Is.EqualTo(("abc", 1000, (string?)null, 0L)));
            Assert.That(clean.Tracks[1].Available, Is.False, "without a hash it cannot be checked");
            Assert.That(clean.Marks, Is.Empty);
            Assert.That(clean.Playlists.Select(p => (p.Name, p.Tracks.Length)), Is.EqualTo(new[] { ("good", 0) }));
        });
    }

    [Test]
    public void AListWithoutEnd_IsStoppedWhileItIsReceived()
    {
        void Refused(int parts, Func<int, SyncList> make, int bytes)
        {
            var intake = new SyncGuard.Intake();
            for (var i = 0; i < parts; i++)
                intake.Add(make(i), bytes);
            Assert.That(() => intake.Add(make(parts), bytes), Throws.TypeOf<SyncException>());
        }

        var tracks = Enumerable.Range(1, SyncGuard.MaxTracks / 100).Select(i => new SyncTrack(i, "", [], new(null, null, null, null))).ToList();
        Refused(100, _ => new() { Tracks = tracks }, 1);
        Refused(4, _ => new(), (int)(SyncGuard.MaxList / 4));
        // One playlist in endless parts.
        Refused(5, i => new() { Playlists = [new(new('a', 32), "List", null, new long[SyncGuard.MaxEntries / 5], 1, true) { More = i > 0 }] }, 1);
    }

    [Test]
    public void TwoLargeLibraries_AreComparedQuickly()
    {
        static SyncList Library(int first) => new()
        {
            Tracks = [.. Enumerable.Range(first, 40_000).Select(i => new SyncTrack(i, i.ToString("x32"), [i.ToString("x64")], new("Song " + i, "Artist " + i % 900, "Album " + i % 4000, null))
                { Key = "song " + i, Available = true, Size = 1, Changed = i % 7 == 0 })],
            Playlists = [.. Enumerable.Range(0, 100).Select(i => new SyncPlaylist(i.ToString("x32"), "List", null, [.. Enumerable.Range(first, 1000).Select(n => (long)n)], first, true))],
        };
        var (host, guest) = (Library(1), Library(20_001));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var plan = SyncPlan.Make(SyncGuard.Clean(host), SyncGuard.Clean(guest), new(First: true));

        Assert.That((plan.Host.Copies.Count, plan.Guest.Copies.Count, plan.Host.Trash.Count + plan.Guest.Trash.Count), Is.EqualTo((20_000, 20_000, 0)));
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(8)));
        TestContext.Out.WriteLine(watch.Elapsed);
    }

    [Test]
    public async Task AStranger_GetsNoFurtherThanAGreeting()
    {
        await using var host = await SyncSide.CreateAsync("Computer");
        host.Device.Open();
        await SyncPair.UntilAsync(() => host.Device.Status.Offer is not null);
        foreach (var attack in new Func<Stream, Task>[]
        {
            // No TLS at all.
            stream => stream.WriteAsync("GET / HTTP/1.1\r\n\r\n"u8.ToArray()).AsTask(),
            // A greeting that promises two gigabytes.
            async stream =>
            {
                var (secure, _) = await SyncKeys.SecureGuestAsync(stream, null, CancellationToken.None);
                await secure.WriteAsync(new byte[] { (byte)SyncFrame.Hello, 0x7f, 0xff, 0xff, 0xff });
                Assert.That(await secure.ReadAsync(new byte[1]), Is.LessThanOrEqualTo(1));
            },
            // A list before any proof.
            async stream =>
            {
                var (secure, _) = await SyncKeys.SecureGuestAsync(stream, null, CancellationToken.None);
                var channel = new SyncChannel(secure);
                await channel.SendAsync(SyncFrame.List, new(), SyncJson.Default.SyncList, CancellationToken.None);
                var stopped = Assert.ThrowsAsync<SyncException>(() => channel.ReadAsync(CancellationToken.None))!;
                Assert.That(stopped.Reason, Is.EqualTo(SyncFailure.Unexpected));
            },
        })
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, host.Device.Port);
            await attack(client.GetStream());
        }

        Assert.That(host.Device.Status.Phase, Is.EqualTo(SyncPhase.Waiting), "the page goes on waiting for the phone");
        Assert.That(await host.Device.DevicesAsync(), Is.Empty);
    }

    [Test]
    public async Task ALibraryOfTheVersionBefore_KeepsEverything_AndIsQuick()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version < 68)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("""
            INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1000, 'A', 'a', 'a');
            WITH RECURSIVE n (i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000)
                INSERT INTO recording (id, title) SELECT i, 'Song ' || i FROM n;
            INSERT INTO track (id, recording_id, title_norm, added_at) SELECT id, id, lower(title), 1 FROM recording;
            INSERT INTO playlist (id, name, kind, created_at) SELECT id, 'List ' || id, 'manual', 1 FROM recording WHERE id <= 500;
            INSERT INTO playlist_item (playlist_id, pos, track_id) SELECT p.id, t.id, t.id FROM playlist p JOIN track t ON t.id <= 100;
            """);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 68)).ApplyAsync(connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM track"), Is.EqualTo(50_000));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM playlist_item"), Is.EqualTo(50_000));
            Assert.That(connection.Scalar<long>("SELECT count(DISTINCT uid) FROM playlist WHERE length(uid) = 32"), Is.EqualTo(500));
            Assert.That(connection.Scalar<long>("SELECT count(*) FROM sync_change"), Is.Zero, "nothing counts as deleted or changed");
        });
    }

    [Test]
    public async Task ACorrectionOfTheVersionBefore_IsKept_ButItsTimeOnlyWhereItIsKnown()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version < 68)).ApplyAsync(connection, CancellationToken.None);
        connection.Execute("""
            PRAGMA foreign_keys = OFF;
            INSERT INTO owner_edit (file_id, revision, cover, edit_tags, updated_at) VALUES (1, 1, 0, NULL, 500), (2, 1, 1, '{"title":"One"}', 600), (3, 1, 1, NULL, 700),
                (4, 1, 1, '{"coverPath":"/one.jpg"}', 800), (5, 1, 0, '{"date":"1999"}', 900);
            """);

        await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 68)).ApplyAsync(connection, CancellationToken.None);

        // The third one may be a cover alone or a correction with a cover: nobody knows, so it is neither lost nor stronger than another one. The last
        // two are about a cover and a year.
        Assert.That(connection.Query("SELECT key, at FROM sync_change WHERE kind = 'tags' ORDER BY key", r => (r.GetString(0), r.GetInt64(1))),
            Is.EqualTo(new[] { ("1", 500L), ("2", 600L), ("3", 1L), ("4", 1L), ("5", 1L) }));
    }

    [Test]
    public void APlaylist_IsRemovedOnlyByADeletionThatIsAboutIt([Values] bool isKnownHere, [Values] bool isGoneAtHost)
    {
        var own = new SyncList { Playlists = [new(new('a', 32), "Mine", null, [], 1_000, false) { There = isKnownHere ? new('b', 32) : null }] };
        var other = new SyncList { Playlists = [new(new('b', 32), "", null, [], 900_000, true) { Gone = true, There = new('a', 32) }] };

        var plan = isGoneAtHost ? SyncPlan.Make(other, own, new(First: false)) : SyncPlan.Make(own, other, new(First: false));

        Assert.That((isGoneAtHost ? plan.Guest : plan.Host).Removals, Has.Count.EqualTo(isKnownHere ? 1 : 0));
    }

    [TestCase(0, 500, "guest", "guest", TestName = "A file as it was takes the known correction")]
    [TestCase(1, 500, "host", "guest", TestName = "A correction of an unknown time and another one both stay")]
    [TestCase(1, 9000, "guest", "guest", false, TestName = "A correction of an unknown time gives way to one made since the last sync")]
    [TestCase(1, 0, "host", "host", TestName = "A correction of an unknown time goes to a file as it was")]
    [TestCase(9000, 500, "host", "host", TestName = "The later correction wins")]
    public void TwoCorrections_AreComparedByTheirTime(int host, int guest, string hostGets, string guestGets, bool isHostNew = true)
    {
        static SyncList List(string title, long edited, bool isNew) => new()
        {
            Tracks = [new(1, new('a', 32), [Hash], new(title, null, null, null)) { Available = true, Size = 1, EditedAt = edited, EditChanged = isNew }],
        };

        var plan = SyncPlan.Make(List("host", host, isHostNew), List("guest", guest, true), new(First: false));

        Assert.That((plan.Host.Tags.SingleOrDefault()?.Tags.Title ?? "host", plan.Guest.Tags.SingleOrDefault()?.Tags.Title ?? "guest"), Is.EqualTo((hostGets, guestGets)));
    }

    [Test]
    public async Task ARestoredLibrary_KnowsNoOldDeletions_AndNotesNewOnes()
    {
        await using var fixture = await BackupFixture.CreateAsync(password: false);
        var library = fixture.Data.Library;
        await library.Commands.TrashTracksAsync([1]);
        await library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO sync_peer (id, last_id, last_seq) VALUES ('p', 's', 5)"));
        Assert.That(library.Count("SELECT count(*) FROM sync_change WHERE gone = 1"), Is.EqualTo(1));
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);

        Assert.That(await rig.Service.RestoreAsync(rig.Latest(), password: null, includeHistory: false), Is.EqualTo(RestoreStatus.Ready));

        Assert.That(library.Count("SELECT (SELECT count(*) FROM sync_change WHERE gone = 1) + (SELECT count(*) FROM sync_peer)"), Is.Zero);
        Assert.That(library.Count("SELECT count(*) FROM playlist WHERE kind = 'manual' AND uid IS NULL"), Is.Zero);
        await library.Commands.TrashTracksAsync([2]);
        Assert.That(library.Count("SELECT count(*) FROM sync_change WHERE gone = 1"), Is.EqualTo(1), "the triggers came back with the library");
    }
}
