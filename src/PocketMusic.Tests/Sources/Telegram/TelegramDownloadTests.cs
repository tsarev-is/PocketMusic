using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Sources.Telegram;

public sealed class TelegramDownloadTests
{
    private static readonly TelegramChannel Channel = TelegramFixture.Channel();

    // An MP3 of more than two parts: a tagged fixture and silence of padding after its frames.
    private static byte[] LargeAudio(TempLibrary library, string name = "large.mp3", string title = "Кукушка")
    {
        var path = AudioFiles.Tagged(Path.Combine(library.Root, name), title, "Кино", "Группа крови");
        return File.ReadAllBytes(path).Concat(new byte[TelegramDownload.ChunkSize * 2 + 1000]).ToArray();
    }

    private static Task<byte[]> Slice(byte[] data, long offset, int limit) =>
        Task.FromResult(data.AsSpan((int)offset, (int)Math.Min(limit, data.Length - offset)).ToArray());

    private static async Task<long> EnqueueAsync(TelegramFixture fixture, TelegramAudio audio) =>
        await fixture.Coordinator.EnqueueAsync(TelegramResults.Request(audio)!);

    private static async Task WaitForAsync(TelegramFixture fixture, long id, Func<DownloadJob, bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition(await fixture.Downloads.JobAsync(id)))
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Timed out waiting for " + what + ": " + await fixture.Downloads.JobAsync(id));
            await Task.Delay(20);
        }
    }

    [Test]
    public async Task ANetworkCutWaitsAndGoesOnFromTheLastPartThenThePublicationKeepsChannelAndMessage()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var audio = TelegramFixture.Audio(Channel, 5, size: data.Length);
        fixture.Wire.Message = (_, _) => audio;
        var cut = true;
        fixture.Wire.Chunk = (_, offset, limit, _) =>
        {
            if (offset == TelegramDownload.ChunkSize && cut)
            {
                cut = false;
                fixture.Network.IsConnected = false;
                throw new TelegramException(TelegramProblem.Unreachable, "SocketException");
            }
            return Slice(data, offset, limit);
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 240_000);

        var id = await EnqueueAsync(fixture, audio);
        var run = fixture.Runner.RunAsync();
        await fixture.Downloads.WaitForStateAsync(id, DownloadState.WaitingForNetwork);
        Assert.That((await fixture.Downloads.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.NoNetwork));

        fixture.Network.IsConnected = true;
        fixture.Network.Raise();
        await run.WaitAsync(TimeSpan.FromSeconds(20));
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported), job.ToString());
        Assert.That(fixture.Wire.Calls.Where(call => call.StartsWith("chunk", StringComparison.Ordinal)).ToArray(), Is.EqualTo(new[]
        {
            "chunk:0", "chunk:524288", "chunk:524288", "chunk:1048576",
        }));

        var provenance = fixture.Library.Read(c => c.Query(
            "SELECT source_id, url, json_extract(verification_json,'$.account'), json_extract(verification_json,'$.messageDate'), json_extract(verification_json,'$.sourcePage') FROM provenance WHERE source='download'",
            r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4))).Single());
        Assert.That(provenance, Is.EqualTo(("Telegram:c100/5", "telegram:c100:7100/5", Channel.Title, audio.Date.ToUnixTimeMilliseconds(),
            "https://t.me/music_channel/5")));
        Assert.That((await fixture.Journal.ReadAsync()).Any(entry => entry is { Operation: OutboundOperation.TelegramDownload, Ok: true }), Is.True);

        // «О треке»: «Telegram · канал · сообщение · дата», with the link to the post.
        var details = await new Core.Library.ShellQueries(fixture.Library.Database).GetTrackDetailsAsync(job.TrackId!.Value);
        var info = Player.TrackInfo.Build(details, null, Core.Playback.LoudnessMode.Off);
        var sent = audio.Date.ToLocalTime();
        var day = sent.ToString(sent.Year == DateTimeOffset.Now.Year ? "d MMMM" : "d MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
        Assert.That(info.Origin, Is.EqualTo($"Telegram · {Channel.Title} · сообщение 5 · {day}"));
        Assert.That(info.SourceUri, Is.EqualTo(new Uri("https://t.me/music_channel/5")));

        // The feed marks the message «есть» once its file is in the collection.
        fixture.Wire.Search = (channel, _, filter, _, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(filter == TelegramFilter.Music ? [audio] : []);
        await fixture.Feed.RefreshAsync(Channel, CancellationToken.None);
        var entry = (await fixture.Feed.ItemsAsync(Channel.Id, 0, CancellationToken.None)).Single();
        Assert.That((entry.Owned, entry.CanDownload), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task CancelStopsThePartsAndRemovesThePartialFile()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var audio = TelegramFixture.Audio(Channel, 6, size: data.Length);
        fixture.Wire.Message = (_, _) => audio;
        fixture.Wire.Chunk = async (_, offset, limit, token) =>
        {
            if (offset > 0)
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return await Slice(data, offset, limit);
        };

        var id = await EnqueueAsync(fixture, audio);
        var run = fixture.Runner.RunAsync();
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Contains("chunk:524288"), "the second part");
        var staging = fixture.Downloads.StagingOf(id);
        Assert.That(Directory.EnumerateFiles(staging, "*.part", SearchOption.AllDirectories).Any(), Is.True);

        await fixture.Coordinator.CancelAsync(id);
        await WaitForAsync(fixture, id, j => j.State == DownloadState.Cancelled, "the cancel");
        await DownloadHarness.WaitUntilAsync(() => !Directory.Exists(staging) ||
            !Directory.EnumerateFiles(staging, "*.part", SearchOption.AllDirectories).Any(), "the partial file removed");
        await Task.Delay(200);
        var calls = fixture.Wire.Calls.Count;
        await Task.Delay(200);
        Assert.That(fixture.Wire.Calls.Count, Is.EqualTo(calls), "no part is asked after the cancel");
        fixture.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task AnExpiredReferenceIsRenewedFromTheMessageAndTheSamePartIsAskedAgain()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var stale = TelegramFixture.Audio(Channel, 7, size: data.Length);
        var fresh = stale with { File = stale.File with { FileReference = [9, 9, 9] } };
        var reads = 0;
        fixture.Wire.Message = (_, _) => ++reads == 1 ? stale : fresh;
        var references = new List<byte[]>();
        fixture.Wire.Chunk = (file, offset, limit, _) =>
        {
            references.Add(file.FileReference);
            if (offset == TelegramDownload.ChunkSize && file.FileReference.SequenceEqual(stale.File.FileReference))
                throw new TelegramException(TelegramProblem.FileReferenceExpired, "FILE_REFERENCE_EXPIRED");
            return Slice(data, offset, limit);
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 240_000);

        var id = await EnqueueAsync(fixture, stale);
        await fixture.Downloads.RunAsync();
        Assert.That((await fixture.Downloads.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(fixture.Wire.Calls.Where(call => call.StartsWith("message", StringComparison.Ordinal) || call.StartsWith("chunk", StringComparison.Ordinal)).ToArray(),
            Is.EqualTo(new[] { "message:7", "chunk:0", "chunk:524288", "message:7", "chunk:524288", "chunk:1048576" }));
        Assert.That(references.Skip(2).All(reference => reference.SequenceEqual(fresh.File.FileReference)), Is.True);
    }

    [Test]
    public async Task ADeletedMessageEndsTheJobWithAnotherSourceToTry()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        fixture.Wire.Message = (_, _) => null;

        var id = await EnqueueAsync(fixture, TelegramFixture.Audio(Channel, 8));
        await fixture.Downloads.RunAsync();
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That((job.State, job.Reason, job.ErrorDetail), Is.EqualTo((DownloadState.Failed, DownloadReason.Unavailable, "telegram_deleted")));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Удалено из канала"));
        Assert.That(DownloadActions.For(job), Does.Contain(DownloadAction.OtherSource));
        Assert.That(fixture.Wire.Calls.Any(call => call.StartsWith("chunk", StringComparison.Ordinal)), Is.False);
    }

    [TestCase(true, 9_600_000L)]
    [TestCase(false, TelegramFormats.FreeLimit + 1)]
    public async Task AFileTelegramDoesNotAllowEndsWithoutRetries(bool isProtected, long size)
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        fixture.Downloads.Files.Free = _ => long.MaxValue / 4;
        var audio = TelegramFixture.Audio(Channel, 9, size: size, isProtected: isProtected);
        fixture.Wire.Message = (_, _) => audio;

        var id = await EnqueueAsync(fixture, audio);
        await fixture.Downloads.RunAsync();
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Failed, DownloadReason.Protected)));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Telegram не разрешает скачать этот файл"));
        Assert.That(DownloadActions.For(job), Does.Not.Contain(DownloadAction.Retry));
        Assert.That(fixture.Wire.Calls.Count(call => call.StartsWith("message", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(fixture.Wire.Calls.Any(call => call.StartsWith("chunk", StringComparison.Ordinal)), Is.False);
    }

    [Test]
    public async Task WithTooLittleSpaceTheJobWaitsBeforeTheFirstPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        fixture.Downloads.Files.Free = _ => 100L * 1000 * 1000;
        var audio = TelegramFixture.Audio(Channel, 10, size: 9_600_000);
        fixture.Wire.Message = (_, _) => audio;

        var id = await EnqueueAsync(fixture, audio);
        await fixture.Downloads.RunAsync();
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.LowSpace)));
        Assert.That(DownloadActions.For(job), Does.Contain(DownloadAction.FreeSpace));
        Assert.That(fixture.Wire.Calls.Any(call => call.StartsWith("chunk", StringComparison.Ordinal)), Is.False);
    }

    [Test]
    public async Task AWaitAskedDuringADownloadHoldsTheJobsAndTheyGoOnWhenItEnds()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var audio = TelegramFixture.Audio(Channel, 11, size: data.Length);
        fixture.Wire.Message = (_, _) => audio;
        var asked = false;
        fixture.Wire.Chunk = (_, offset, limit, _) =>
        {
            if (offset == TelegramDownload.ChunkSize && !asked)
            {
                asked = true;
                throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_900", TimeSpan.FromMinutes(15));
            }
            return Slice(data, offset, limit);
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 240_000);

        var id = await EnqueueAsync(fixture, audio);
        await fixture.Downloads.RunAsync();
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.SourceWait)));
        Assert.That(DownloadActions.SectionOf(job), Is.EqualTo(DownloadSection.Waiting));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Telegram попросил подождать · 15 мин"));
        Assert.That(job.ErrorDetail, Does.StartWith("FLOOD_WAIT_900@"));
        // The screen counts down from the saved end of the wait, not from its first term.
        Assert.That(DownloadTexts.Status(job, now: fixture.Library.Time.GetUtcNow() + TimeSpan.FromMinutes(6)),
            Is.EqualTo("Telegram попросил подождать · 9 мин"));

        fixture.Library.Time.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        await WaitForAsync(fixture, id, j => j.State == DownloadState.Queued, "the end of the wait");
        await fixture.Downloads.RunAsync();
        Assert.That((await fixture.Downloads.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(fixture.Wire.Calls.Where(call => call.StartsWith("chunk", StringComparison.Ordinal)).Skip(2).First(), Is.EqualTo("chunk:524288"),
            "the parts go on from the last whole one");
    }

    [Test]
    public async Task TheRunningExecutorWaitsOutAWaitAndGoesOnWithoutANewSystemJob()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var audio = TelegramFixture.Audio(Channel, 21, size: data.Length);
        fixture.Wire.Message = (_, _) => audio;
        var asked = false;
        fixture.Wire.Chunk = (_, offset, limit, _) =>
        {
            if (offset == TelegramDownload.ChunkSize && !asked)
            {
                asked = true;
                throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_600", TimeSpan.FromMinutes(10));
            }
            return Slice(data, offset, limit);
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 240_000);
        var id = await EnqueueAsync(fixture, audio);
        var scheduled = fixture.Downloads.Work.Scheduled.Count;

        // The app is in the background: only the running system job can go on, the system would not grant a new one.
        fixture.Downloads.Work.Result = Core.Platform.ScheduleResult.Refused;
        var run = fixture.Runner.RunAsync();
        await WaitForAsync(fixture, id, j => j.Reason == DownloadReason.SourceWait, "the wait");
        await Task.Delay(100);
        Assert.That(run.IsCompleted, Is.False, "the executor keeps its system job while the wait runs");

        fixture.Library.Time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await WaitForAsync(fixture, id, j => j.State == DownloadState.Imported, "the download after the wait");
        Assert.That(fixture.Downloads.Work.Scheduled.Count, Is.EqualTo(scheduled), "no new system job was needed");
        fixture.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task AFileThatGrewAfterQueueingIsCheckedForSpaceBeforeItsFirstPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var queued = TelegramFixture.Audio(Channel, 22, size: 1_000_000);
        var grown = TelegramFixture.Audio(Channel, 22, size: 1_900_000_000);
        fixture.Wire.Message = (_, _) => grown;
        var id = await EnqueueAsync(fixture, queued);
        // Enough for the size known at the queueing, not for the size the message has now.
        fixture.Downloads.Files.Free = _ => SpacePolicy.MinimumReserve + 100_000_000;

        await fixture.Downloads.RunAsync();
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.LowSpace)));
        Assert.That(fixture.Wire.Calls.Any(call => call.StartsWith("chunk", StringComparison.Ordinal)), Is.False, "no part was asked");
    }

    [Test]
    public async Task AFileReplacedInTheMessageStartsOverAndNeverContinuesTheOldParts()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var original = TelegramFixture.Audio(Channel, 23, size: data.Length);
        var replaced = original with { File = original.File with { DocumentId = 777_777 } };
        var replacement = LargeAudio(fixture.Library, "other.mp3", "Звезда по имени Солнце");
        var current = original;
        fixture.Wire.Message = (_, _) => current;
        var expired = false;
        fixture.Wire.Chunk = (file, offset, limit, _) =>
        {
            if (file.DocumentId == original.File.DocumentId && offset == TelegramDownload.ChunkSize && !expired)
            {
                // The file reference expired, and meanwhile the message got another file.
                expired = true;
                current = replaced with { File = replaced.File with { Size = replacement.Length } };
                throw new TelegramException(TelegramProblem.FileReferenceExpired, "FILE_REFERENCE_EXPIRED");
            }
            return Slice(file.DocumentId == original.File.DocumentId ? data : replacement, offset, limit);
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 240_000);
        var id = await EnqueueAsync(fixture, original);

        string? detail = null;
        for (var attempt = 0; attempt < 3 && (await fixture.Downloads.JobAsync(id)).State != DownloadState.Imported; attempt++)
        {
            await fixture.Downloads.RunAsync();
            var job = await fixture.Downloads.JobAsync(id);
            detail ??= job.ErrorDetail;
            if (job.State == DownloadState.Failed)
                await fixture.Coordinator.RetryAsync(id);
            fixture.Library.Time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.That((await fixture.Downloads.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(detail, Is.EqualTo("telegram_file_changed"), "a renewed reference to another document is not continued");
        var chunks = fixture.Wire.Calls.Where(call => call.StartsWith("chunk", StringComparison.Ordinal)).ToList();
        Assert.That(chunks.Count(call => call == "chunk:0"), Is.EqualTo(2), "the new file starts from its first part");
    }

    [Test]
    public async Task AChannelThatBecameProtectedStopsTheDownloadAtTheRenewal()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var audio = TelegramFixture.Audio(Channel, 24, size: data.Length);
        var current = audio;
        fixture.Wire.Message = (_, _) => current;
        fixture.Wire.Chunk = (_, offset, limit, _) =>
        {
            if (offset == TelegramDownload.ChunkSize && !current.Protected)
            {
                current = audio with { Protected = true };
                throw new TelegramException(TelegramProblem.FileReferenceExpired, "FILE_REFERENCE_EXPIRED");
            }
            return Slice(data, offset, limit);
        };
        var id = await EnqueueAsync(fixture, audio);

        await fixture.Downloads.RunAsync();
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That((job.State, job.Reason, job.ErrorDetail), Is.EqualTo((DownloadState.Failed, DownloadReason.Protected, "telegram_protected")));
    }

    [Test]
    public async Task ARevokedSessionHoldsTheDownloadsUntilTheNextSignInThenTheyGoOnFromTheLastPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var audio = TelegramFixture.Audio(Channel, 12, size: data.Length);
        var queued = TelegramFixture.Audio(Channel, 13, size: data.Length);
        fixture.Wire.Message = (_, id) => id == 12 ? audio : queued;
        var revoked = false;
        fixture.Wire.Chunk = (file, offset, limit, _) =>
        {
            if (offset == TelegramDownload.ChunkSize && !revoked)
            {
                revoked = true;
                throw new TelegramException(TelegramProblem.SessionEnded, "AUTH_KEY_UNREGISTERED");
            }
            return Slice(data, offset, limit);
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 240_000);

        var first = await EnqueueAsync(fixture, audio);
        var second = await EnqueueAsync(fixture, queued);
        await fixture.Downloads.RunAsync();
        Assert.That(fixture.Session.Status, Is.EqualTo(TelegramStatus.SessionEnded));
        foreach (var id in new[] { first, second })
            await WaitForAsync(fixture, id, j => j is { State: DownloadState.WaitingForUser, Reason: DownloadReason.SignInRequired }, "«Нужен вход»");
        var waiting = await fixture.Downloads.JobAsync(first);
        Assert.That(DownloadTexts.Status(waiting), Is.EqualTo("Нужен вход"));
        Assert.That(DownloadActions.For(waiting), Does.Contain(DownloadAction.SignIn));

        await fixture.Session.SubmitPhoneAsync("+79000000000");
        Assert.That(await fixture.Session.SubmitCodeAsync("22222"), Is.EqualTo(TelegramLoginResult.Done));
        await WaitForAsync(fixture, first, j => j.State == DownloadState.Queued, "unblocked after the sign-in");
        fixture.Wire.Calls.Clear();
        await fixture.Downloads.RunAsync();
        Assert.That((await fixture.Downloads.JobAsync(first)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That((await fixture.Downloads.JobAsync(second)).State, Is.EqualTo(DownloadState.Imported));
        Assert.That(fixture.Wire.Calls.First(call => call.StartsWith("chunk", StringComparison.Ordinal)), Is.EqualTo("chunk:524288"));
    }

    [Test]
    public async Task SignOutHoldsTheQueuedDownloadsWithSignIn()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var id = await EnqueueAsync(fixture, TelegramFixture.Audio(Channel, 14));

        await fixture.Session.SignOutAsync();
        await WaitForAsync(fixture, id, j => j is { State: DownloadState.WaitingForUser, Reason: DownloadReason.SignInRequired }, "«Нужен вход»");
    }

    [Test]
    public async Task FilesOfOneChannelDownloadOneAtATimeAndTheOthersWaitTheirTurn()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var data = LargeAudio(fixture.Library);
        var messages = Enumerable.Range(20, 4).Select(i => TelegramFixture.Audio(Channel, i, title: "Трек " + i, size: data.Length)).ToList();
        fixture.Wire.Message = (_, id) => messages.Single(m => m.MessageId == id);
        var running = 0;
        var most = 0;
        fixture.Wire.Chunk = async (_, offset, limit, _) =>
        {
            var now = Interlocked.Increment(ref running);
            most = Math.Max(most, now);
            await Task.Delay(5);
            Interlocked.Decrement(ref running);
            return await Slice(data, offset, limit);
        };
        fixture.Downloads.Verifier.Probe = _ => new(true, 240_000);

        var ids = new List<long>();
        foreach (var message in messages)
            ids.Add(await EnqueueAsync(fixture, message));
        Assert.That(DownloadTexts.Status(await fixture.Downloads.JobAsync(ids[^1])), Is.EqualTo("Ждёт очереди"));
        await fixture.Downloads.RunAsync();
        Assert.That(most, Is.EqualTo(1));
        foreach (var id in ids)
            Assert.That((await fixture.Downloads.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
    }

    [Test]
    public async Task AZipOfAChannelIsImportedAsOneAlbumWithItsCoverAndTheChannelAsProvenance()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var one = File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "one.mp3"), "Первый", "Кино", "Группа крови", trackNo: 1));
        var two = File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "two.mp3"), "Второй", "Кино", "Группа крови", trackNo: 2));
        var zip = ZipBuilder.Create(("01 Первый.mp3", one), ("02 Второй.mp3", two), ("cover.jpg", CoverFixtures.Image(600)));
        var archive = TelegramFixture.Audio(Channel, 30, performer: null, title: null, seconds: null, size: zip.Length, mime: "application/zip",
            fileName: "Кино - Группа крови.zip", audioAttribute: false);
        fixture.Wire.Message = (_, _) => archive;
        fixture.Wire.Chunk = (_, offset, limit, _) => Slice(zip, offset, limit);

        var id = await EnqueueAsync(fixture, archive);
        await fixture.Downloads.RunAsync();
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That(job.State, Is.EqualTo(DownloadState.Imported), job.ToString());
        Assert.That(fixture.Library.Count("SELECT count(*) FROM track"), Is.EqualTo(2));
        Assert.That(fixture.Library.Count("SELECT count(*) FROM provenance WHERE source='download' AND source_id='Telegram:c100/30'"), Is.EqualTo(2));
        Assert.That(fixture.Library.Count("SELECT count(*) FROM release WHERE artwork_id IS NOT NULL"), Is.EqualTo(1));
        // Every file of the album carries the channel, the message and its date, not only the first one.
        Assert.That(fixture.Library.Count("""
            SELECT count(*) FROM provenance WHERE source='download' AND source_id='Telegram:c100/30'
              AND json_extract(verification_json,'$.messageDate')=1800000030000
              AND json_extract(verification_json,'$.sourcePage')='https://t.me/music_channel/30'
            """), Is.EqualTo(2));
    }

    [Test]
    public async Task AZipWithoutAlbumTagsIsStillOneAlbumNamedAfterTheArchive()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var one = File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "one.mp3"), "Первый", "Кино", trackNo: 1));
        var two = File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "two.mp3"), "Второй", "Кино", trackNo: 2));
        var zip = ZipBuilder.Create(("01 Первый.mp3", one), ("02 Второй.mp3", two));
        var archive = TelegramFixture.Audio(Channel, 32, performer: null, title: null, seconds: null, size: zip.Length, mime: "application/zip",
            fileName: "Кино - Группа крови.zip", audioAttribute: false);
        fixture.Wire.Message = (_, _) => archive;
        fixture.Wire.Chunk = (_, offset, limit, _) => Slice(zip, offset, limit);

        var id = await EnqueueAsync(fixture, archive);
        await fixture.Downloads.RunAsync();
        Assert.That((await fixture.Downloads.JobAsync(id)).State, Is.EqualTo(DownloadState.Imported));
        var albums = fixture.Library.Read(c => c.Query("""
            SELECT DISTINCT r.title || ' / ' || a.name FROM track t JOIN release r ON r.id=t.release_id JOIN artist a ON a.id=r.album_artist_id
            """, r => r.GetString(0)));
        Assert.That(albums, Is.EqualTo(new[] { "Группа крови / Кино" }));
    }

    [Test]
    public async Task AnArchiveWhoseSecondFileFailsIsNotDoneAndSaysSoPerFile()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        var one = File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "one.mp3"), "Первый", "Кино", "Группа крови", trackNo: 1));
        var two = File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "two.mp3"), "Второй", "Кино", null, trackNo: 2));
        var path = Path.Combine(fixture.Library.Root, "album.zip");
        File.WriteAllBytes(path, ZipBuilder.Create(("01.mp3", one), ("02.mp3", two)));
        var publish = new ScriptedPublish();
        var zip = new ZipExtractor(new ImportTypeDetector(fixture.Library.Tags, fixture.Library.Log.For<ImportTypeDetector>()), fixture.Downloads.Safety.Files,
            fixture.Library.Log.For<ZipExtractor>());
        var archives = new TelegramArchive(zip, publish, null, fixture.Library.Log.For<TelegramArchive>(), fixture.Library.Tags);

        var folder = Path.Combine(fixture.Library.Root, "staging-archive");
        Directory.CreateDirectory(folder);
        var result = await archives.ImportAsync(path, folder, "Telegram:c100/33", "https://t.me/music_channel/33", CancellationToken.None, "Группа крови");

        Assert.That(result.Imported, Is.False, "an album with a file left out is not «Готово»");
        Assert.That(result.Rejection, Is.EqualTo(TelegramArchiveResult.Partial));
        Assert.That(result.Files.Select(file => (file.Name, file.TrackId is not null, file.ErrorCode)), Is.EqualTo(new[]
        {
            ("01.mp3", true, (string?)null), ("02.mp3", false, (string?)"io_error"),
        }));
        Assert.That(TelegramTexts.ArchiveRejected(result.Rejection), Is.EqualTo("Архив импортирован не полностью"));
        // Both files were prepared as one album before the first one went: the shared album fills the file without one, and the
        // first file knew the second one as its batch.
        Assert.That(publish.Requests.Select(request => request.Hints?.Album), Is.EqualTo(new[] { "Группа крови", "Группа крови" }));
        Assert.That(publish.Requests.Select(request => request.Hints?.AlbumArtist), Is.EqualTo(new[] { "Кино", "Кино" }));
        Assert.That(publish.Requests[0].BatchPeers!.Single().Album, Is.EqualTo("Группа крови"));
    }

    private sealed class ScriptedPublish : IPublishRequests
    {
        internal List<PublishRequest> Requests { get; } = [];

        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Requests.Count == 1
                ? new PublishResult(PublishOutcome.Published, 10, TrackId: 100)
                : new PublishResult(PublishOutcome.Failed, ErrorCode: "io_error"));
        }
    }

    [TestCase("encrypted", ImportReasons.ZipEncrypted, "Архив не импортирован: архив защищён паролем")]
    [TestCase("unsafe", ImportReasons.UnsafePath, "Архив не импортирован: в архиве есть файлы с недопустимыми путями")]
    [TestCase("damaged", ImportReasons.ZipCorrupt, "Архив не импортирован: архив повреждён")]
    public async Task ARefusedArchiveEndsTheJobAndNothingReachesTheLibrary(string kind, string reason, string text)
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var one = File.ReadAllBytes(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "one.mp3"), "Первый", "Кино", "Группа крови"));
        var zip = kind switch
        {
            "encrypted" => ZipBuilder.MarkEncrypted(ZipBuilder.Create(("01.mp3", one))),
            "unsafe" => ZipBuilder.Create(("01.mp3", one), ("../escape.mp3", one)),
            _ => [0x50, 0x4B, 0x03, 0x04, 1, 2, 3, 4, 5, 6, 7, 8],
        };
        var archive = TelegramFixture.Audio(Channel, 31, performer: null, title: null, seconds: null, size: zip.Length, mime: "application/zip",
            fileName: "album.zip", audioAttribute: false);
        fixture.Wire.Message = (_, _) => archive;
        fixture.Wire.Chunk = (_, offset, limit, _) => Slice(zip, offset, limit);

        var id = await EnqueueAsync(fixture, archive);
        await fixture.Downloads.RunAsync();
        var job = await fixture.Downloads.JobAsync(id);
        Assert.That((job.State, job.Reason, job.ErrorDetail), Is.EqualTo((DownloadState.Failed, DownloadReason.ArchiveRejected, reason)));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo(text));
        Assert.That(fixture.Library.Count("SELECT count(*) FROM track"), Is.Zero);
    }
}
