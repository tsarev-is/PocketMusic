using System.Net;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Credits;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The credits of MusicBrainz: the roles and their four groups, the cache with its time, the step of the portion, «Загрузить кредиты»,
/// the one queue with 503, and the switch of MusicBrainz.
/// </summary>
public sealed class CreditsTests
{
    private const string CreditsPath = "/ws/2/recording/" + MusicBrainzAnswers.KarmaPoliceRecording;

    private static bool IsCredits(Uri uri) => uri.AbsolutePath == CreditsPath && uri.Query.Contains("artist-rels", StringComparison.Ordinal);

    private static async Task<(MetadataRig Rig, long FileId, long TrackId)> ImportedAsync(MetadataTuning? tuning = null, string credits = "recording-credits-with-work.json")
    {
        var rig = await MetadataRig.CreateAsync(tuning);
        var imported = await rig.ImportAsync("Karma Police", "Radiohead", "OK Computer (Remastered)", 2009);
        rig.Network.WithKarmaPolice(rig.DurationOf(imported.Path));
        rig.Network.Json(IsCredits, MusicBrainzAnswers.Read(credits));
        return (rig, imported.FileId, imported.TrackId);
    }

    private static string StepOf(MetadataRig rig, long fileId) => rig.Library.Read(c => c.Scalar<string>("SELECT credits_step FROM enrichment_step WHERE file_id = @f", ("@f", fileId))) ?? "off";

    private static int CreditsCalls(MetadataRig rig) => rig.Network.Requests.Count(r => IsCredits(r.Uri));

    // The roles

    [Test]
    public void ARecordingWithAWork_HasAuthorsPerformersProducersAndEngineers()
    {
        var credits = MusicBrainzCreditsParser.Parse(MusicBrainzAnswers.Read("recording-credits-with-work.json"));

        var lines = credits.Credits.Select(c => $"{c.Group}: {c.Name} ({c.Role}{(c.Attributes.Count > 0 ? " " + string.Join("+", c.Attributes) : "")})").ToList();
        Assert.That(lines, Is.EqualTo(new[]
        {
            "Writers: Radiohead (composer)",
            "Writers: Thom Yorke (lyricist)",
            "Performers: Thom Yorke (vocal lead vocals)",
            "Performers: Thom Yorke (instrument guitar+piano)",
            "Performers: Philip Selway (instrument drums (drum set))",
            "Producers: Nigel Godrich (producer)",
            "Engineers: Nigel Godrich (mix)",
            "Engineers: Chris Blair (mastering)",
        }), "the authors come through the work; a role outside the four groups (arranger) is left out");
        Assert.That(credits.Credits.First(c => c.Name == "Thom Yorke").ArtistMbid, Is.EqualTo("8ed2e0b3-aa4c-4e13-bec3-dc7393ed4d6b"));
    }

    [Test]
    public void ARecordingWithoutAWork_HasNoAuthors_AndShowsTheArtistNameRatherThanTheCreditedOne()
    {
        var credits = MusicBrainzCreditsParser.Parse(MusicBrainzAnswers.Read("recording-credits-without-work.json"));

        Assert.Multiple(() =>
        {
            Assert.That(credits.Credits.Select(c => (c.Group, c.Role, c.Name)), Is.EqualTo(new[]
            {
                (CreditGroup.Performers, "performer", "Radiohead"),
                (CreditGroup.Engineers, "recording", "Nigel Godrich"),
            }));
            Assert.That(credits.Credits.Any(c => c.Group == CreditGroup.Writers), Is.False);
        });
    }

    [TestCase("recording-credits-empty.json")]
    [TestCase(null)]
    public void ARecordingWithoutRelations_HasNoCredits(string? fixture)
    {
        var credits = MusicBrainzCreditsParser.Parse(fixture is null ? "{}" : MusicBrainzAnswers.Read(fixture));

        Assert.That(credits.IsEmpty, Is.True);
    }

    // The portion

    [Test]
    public async Task APortion_LoadsTheCreditsOfAnIdentifiedRecording_AndTheyAreReadWithoutTheNetwork()
    {
        var (rig, fileId, trackId) = await ImportedAsync();
        await using var _ = rig;

        await rig.RunPortionAsync();
        var asked = rig.Network.Requests.Count;
        rig.Network.Offline = true;
        var state = await rig.Credits.GetAsync(trackId);

        Assert.Multiple(() =>
        {
            Assert.That(StepOf(rig, fileId), Is.EqualTo("done"));
            Assert.That(CreditsCalls(rig), Is.EqualTo(1));
            Assert.That(rig.Network.Requests.Last(r => IsCredits(r.Uri)).Uri.Query, Is.EqualTo("?inc=artist-rels+work-rels+work-level-rels+artist-credits&fmt=json"));
            Assert.That(state.Status, Is.EqualTo(CreditsStatus.Loaded));
            Assert.That(state.IsStale, Is.False);
            Assert.That(state.Credits!.Credits, Has.Count.EqualTo(8));
            Assert.That(rig.Network.Requests, Has.Count.EqualTo(asked), "the sheet reads the phone, not the network");
        });
    }

    [Test]
    public async Task ARecordingWithoutAnMbid_IsNotAskedAbout_AndSaysItIsNotMatched()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var imported = await rig.ImportAsync("Неизвестная", "Никто");

        await rig.RunPortionAsync();

        var state = await rig.Credits.GetAsync(imported.TrackId);
        Assert.Multiple(() =>
        {
            Assert.That(state.Status, Is.EqualTo(CreditsStatus.NotMatched), "«не сопоставлена с MusicBrainz»");
            Assert.That(rig.Network.Requests.Any(r => r.Uri.Query.Contains("artist-rels", StringComparison.Ordinal)), Is.False);
            Assert.That(StepOf(rig, imported.FileId), Is.EqualTo("done"));
        });
        Assert.That((await rig.Credits.LoadAsync(imported.TrackId)).Status, Is.EqualTo(CreditsStatus.NotMatched));
        Assert.That(rig.Network.Requests.Any(r => r.Uri.Query.Contains("artist-rels", StringComparison.Ordinal)), Is.False);
    }

    [Test]
    public async Task MusicBrainzSwitchedOff_NoCreditsAreAsked_InAPortionOrByATap_AndSwitchingOnLoadsThem()
    {
        var (rig, fileId, trackId) = await ImportedAsync();
        await using var _ = rig;
        await rig.Coordinator.StartAsync();
        await rig.RunPortionAsync();
        Assert.That(StepOf(rig, fileId), Is.EqualTo("done"));

        // The credits are gone from the phone (a cleared cache) and MusicBrainz is switched off.
        await rig.Cache.DeleteAsync(MusicBrainzClient.CreditsProvider, MusicBrainzAnswers.KarmaPoliceRecording);
        rig.Services.SetEnabled(OutboundProvider.MusicBrainz, false);
        var before = rig.Network.MusicBrainzCalls;
        await rig.Store.RequeueCreditsOfFileAsync(fileId);
        await rig.RunPortionAsync();

        var state = await rig.Credits.GetAsync(trackId);
        var tapped = await rig.Credits.LoadAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Network.MusicBrainzCalls, Is.EqualTo(before), "nothing is asked in the portion or by the tap");
            Assert.That(StepOf(rig, fileId), Is.EqualTo("waiting"));
            Assert.That(state.Status, Is.EqualTo(CreditsStatus.Disabled), "«MusicBrainz выключен в настройках»");
            Assert.That(tapped.Status, Is.EqualTo(CreditsStatus.Disabled));
        });

        rig.Scheduler.Clear();
        rig.Credits.EnableMusicBrainz();
        for (var i = 0; i < 300 && rig.Scheduler.Scheduled.Count == 0; i++)
        {
            await Task.Delay(10);
        }

        Assert.That(StepOf(rig, fileId), Is.EqualTo("pending"));
        await rig.RunPortionAsync();
        Assert.That((await rig.Credits.GetAsync(trackId)).Status, Is.EqualTo(CreditsStatus.Loaded));
    }

    [Test]
    public async Task ATrackImportedBeforeThisVersion_GetsItsCreditsOnlyByTheButton_AndTheRequestIsJournaled()
    {
        var (rig, fileId, trackId) = await ImportedAsync();
        await using var _ = rig;
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM enrichment_step"));
        await rig.Coordinator.StartAsync();

        await rig.RunPortionAsync();
        await rig.Store.RequeueCreditsAsync();
        await rig.RunPortionAsync();

        Assert.That(CreditsCalls(rig), Is.Zero, "the credits of an earlier import are not asked for on their own");
        Assert.That((await rig.Credits.GetAsync(trackId)).Status, Is.EqualTo(CreditsStatus.NotLoaded), "«Кредиты ещё не загружены» with «Загрузить кредиты»");
        var journal = (await rig.Journal.ReadAsync()).Count;
        rig.Playing.Tracks.Add(trackId);

        var loaded = await rig.Credits.LoadAsync(trackId);

        var entries = await rig.Journal.ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(loaded.Status, Is.EqualTo(CreditsStatus.Loaded), "the tap asks at once, though the track plays");
            Assert.That(loaded.Credits!.Credits, Has.Count.EqualTo(8));
            Assert.That(CreditsCalls(rig), Is.EqualTo(1));
            Assert.That(entries, Has.Count.EqualTo(journal + 1));
            Assert.That(entries[0], Is.EqualTo(entries[0] with { Operation = OutboundOperation.FileEnrichment, Provider = OutboundProvider.MusicBrainz, Ok = true }));
            Assert.That(StepOf(rig, fileId), Is.EqualTo("off"));
        });
    }

    [Test]
    public async Task ARecordingMusicBrainzHasNoCreditsFor_SaysSo_AndIsNotAskedAboutOnEveryLook()
    {
        var (rig, _, trackId) = await ImportedAsync(credits: "recording-credits-empty.json");
        await using var _ = rig;

        await rig.RunPortionAsync();
        var state = await rig.Credits.GetAsync(trackId);

        Assert.Multiple(() =>
        {
            Assert.That(state.Status, Is.EqualTo(CreditsStatus.Loaded));
            Assert.That(state.Credits!.IsEmpty, Is.True, "«Кредитов в MusicBrainz нет»");
            Assert.That(CreditsCalls(rig), Is.EqualTo(1));
        });
    }

    // The queue

    [Test]
    public async Task Answer503_IsRepeatedInsideTheOneQueue_WithoutAnErrorForTheOwner()
    {
        var (rig, _, trackId) = await ImportedAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [TimeSpan.Zero, TimeSpan.Zero], UnavailableBackoff = TimeSpan.Zero });
        await using var _ = rig;
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM enrichment_step"));
        await rig.RunPortionAsync();
        var answers = new Queue<HttpStatusCode>([HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable]);
        rig.Network.Route(IsCredits, _ => answers.TryDequeue(out var status)
            ? new HttpResponseMessage(status)
            : FakeWeb.JsonAnswer(MusicBrainzAnswers.Read("recording-credits-with-work.json")));
        rig.Network.Json(u => u.AbsolutePath == "/ws/2/artist", MusicBrainzAnswers.Read("artist-search-radiohead.json"));

        var credits = rig.Credits.LoadAsync(trackId);

        // The other request comes while the credits are in the queue: their first answer (a 503) has been sent.
        for (var i = 0; i < 500 && !rig.Network.Requests.Any(r => IsCredits(r.Uri)); i++)
        {
            await Task.Delay(10);
        }

        Assert.That(rig.Network.Requests.Any(r => IsCredits(r.Uri)), Is.True, "the credits reached MusicBrainz");
        var behind = rig.Client.SearchArtistsAsync("Radiohead", OutboundIntent.ArtistDiscography, default);
        var state = await credits.WaitAsync(TimeSpan.FromSeconds(10));
        var artists = await behind.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(state.Status, Is.EqualTo(CreditsStatus.Loaded), "the owner sees no error from a 503 that passes");
            Assert.That(CreditsCalls(rig), Is.EqualTo(3), "two repeats in the same queue");
            Assert.That(artists.Value, Is.Not.Empty, "the request behind it is served in its turn");
            Assert.That(rig.Network.Requests.FindIndex(r => r.Uri.AbsolutePath == "/ws/2/artist"), Is.GreaterThan(rig.Network.Requests.FindLastIndex(r => IsCredits(r.Uri))),
                "a 503 of MusicBrainz asks the client to slow down: nothing else is sent to it during the pause (the rule of the shared queue of M2)");
        });
    }

    [Test]
    public async Task MusicStartsDuringTheIdentification_TheCreditsOfThePortionAreNotAsked_AndWaitForTheNextPortion()
    {
        var (rig, fileId, trackId) = await ImportedAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.Zero });
        await using var _ = rig;

        // The owner starts a track while MusicBrainz answers the identification of the file.
        rig.Network.Route(u => u.AbsolutePath == "/ws/2/release/" + MusicBrainzAnswers.OkComputerRelease, _ =>
        {
            rig.Playing.Play(trackId);
            return FakeWeb.JsonAnswer(MusicBrainzAnswers.Read("release-ok-computer.json").Replace("261000",
                rig.DurationOf(rig.Library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", fileId)))!).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        });

        await rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CreditsCalls(rig), Is.Zero, "no credits request while music plays");
            Assert.That(rig.Network.LrclibCalls, Is.Zero, "nor a lyrics request");
            Assert.That(StepOf(rig, fileId), Is.EqualTo("pending"), "the step stays queued for the portion after playback");
        });

        rig.Playing.Pause();
        await rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CreditsCalls(rig), Is.EqualTo(1));
            Assert.That(StepOf(rig, fileId), Is.EqualTo("done"));
        });
    }

    [Test]
    public async Task MusicThatStartsWhileAnAutomaticRequestWaitsForItsTurn_KeepsTheRequestFromLeaving()
    {
        var (rig, _, _) = await ImportedAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.Zero });
        await using var _ = rig;
        var mbid = MusicBrainzAnswers.KarmaPoliceRecording;
        var journal = (await rig.Journal.ReadAsync()).Count;

        // The guard says yes when the queue takes the request and no when the transport is about to send it: music started meanwhile.
        var asked = 0;
        var refresh = rig.Credits.RefreshAsync(mbid, OutboundIntent.AfterImport, default, () => asked++ == 0);

        Assert.ThrowsAsync<PocketMusic.Core.Metadata.PlaybackDeferredException>(() => refresh.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Multiple(async () =>
        {
            Assert.That(asked, Is.EqualTo(2), "asked in the queue and again right before the request leaves");
            Assert.That(CreditsCalls(rig), Is.Zero);
            Assert.That((await rig.Journal.ReadAsync()).Count, Is.EqualTo(journal), "the journal lists only what was sent");
        });
    }

    [Test]
    public async Task A503OfTheAutomaticCredits_DoesNotHoldTheNextFile_ButEveryRequestWaitsForThePauseMusicBrainzAsked()
    {
        var (rig, first, _) = await ImportedAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [TimeSpan.FromMinutes(1)], UnavailableBackoff = TimeSpan.FromMinutes(5) });
        await using var _ = rig;
        var second = await rig.ImportAsync("Lucky", "Radiohead", "OK Computer (Remastered)", 2009);
        rig.Network.Status(IsCredits, HttpStatusCode.ServiceUnavailable);
        rig.Network.Json(u => u.AbsolutePath == "/ws/2/artist", MusicBrainzAnswers.Read("artist-search-radiohead.json"));

        // The portion ends without the clock moving: the automatic request is not repeated in place for a minute.
        Assert.That(await rig.RunPortionAsync().WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(Core.Acquisition.MaintenanceOutcome.Done));

        Assert.Multiple(() =>
        {
            Assert.That(CreditsCalls(rig), Is.EqualTo(1), "one 503, no repeat inside the queue");
            Assert.That(StepOf(rig, first), Is.EqualTo("waiting"), "the credits wait for a later portion");
            Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT lyrics_step FROM enrichment_step WHERE file_id = @f", ("@f", second.FileId))), Is.EqualTo("done"),
                "the lyrics of the next file went on to LRCLIB at once");
        });

        // The pause MusicBrainz asked for still holds the next request of any feature.
        var artists = rig.Client.SearchArtistsAsync("Radiohead", OutboundIntent.ArtistDiscography, default);
        await Task.Delay(200);
        Assert.That(artists.IsCompleted, Is.False, "the discography waits for the pause");
        rig.Library.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.That((await artists.WaitAsync(TimeSpan.FromSeconds(10))).Value, Is.Not.Empty);
    }

    [Test]
    public async Task MusicBrainzDown_InAPortion_TheCreditsWait_AndTheNextPortionAfterThePauseLoadsThem()
    {
        var (rig, fileId, trackId) = await ImportedAsync(new MetadataTuning { RequestInterval = TimeSpan.Zero, RetryPauses = [], UnavailableBackoff = TimeSpan.FromMinutes(2) });
        await using var _ = rig;
        await rig.Coordinator.StartAsync();
        rig.Network.Status(IsCredits, HttpStatusCode.ServiceUnavailable);

        await rig.RunPortionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(StepOf(rig, fileId), Is.EqualTo("waiting"));
            Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT outcome FROM enrichment_item WHERE file_id = @f", ("@f", fileId))), Is.EqualTo("found"),
                "the identification of the file is not undone by the credits");
            Assert.That(rig.Library.Read(c => c.Scalar<string>("SELECT lyrics_step FROM enrichment_step WHERE file_id = @f", ("@f", fileId))), Is.EqualTo("done"),
                "the rest of the portion is not blocked: the lyrics step of the same file went on to LRCLIB");
            Assert.That(rig.Network.LrclibCalls, Is.GreaterThan(0));
        });
        Assert.That((await rig.Credits.GetAsync(trackId)).Status, Is.EqualTo(CreditsStatus.NotLoaded));

        rig.Network.Json(IsCredits, MusicBrainzAnswers.Read("recording-credits-with-work.json"));
        rig.Scheduler.Clear();
        rig.Library.Time.Advance(TimeSpan.FromMinutes(2));
        for (var i = 0; i < 300 && rig.Scheduler.Scheduled.Count == 0; i++)
        {
            await Task.Delay(10);
        }

        await rig.RunPortionAsync();
        Assert.That((await rig.Credits.GetAsync(trackId)).Status, Is.EqualTo(CreditsStatus.Loaded));
        Assert.That(StepOf(rig, fileId), Is.EqualTo("done"));
    }

    [Test]
    public async Task LoadCredits_WhenMusicBrainzDoesNotAnswer_IsAnError_NotAnAbsenceOfCredits()
    {
        var (rig, _, trackId) = await ImportedAsync();
        await using var _ = rig;
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM enrichment_step"));
        await rig.RunPortionAsync();
        rig.Network.Offline = true;

        var state = await rig.Credits.LoadAsync(trackId);

        Assert.That(state.Status, Is.EqualTo(CreditsStatus.Unavailable), "«MusicBrainz недоступен. Попробуйте позже» with «Повторить»");
        Assert.That((await rig.Credits.GetAsync(trackId)).Status, Is.EqualTo(CreditsStatus.NotLoaded), "nothing was remembered as «нет кредитов»");
    }

    // The cache

    [Test]
    public async Task CreditsOlderThanThirtyDays_AreShownOffline_AndRefreshedByTheNextPortionWithANetwork()
    {
        var (rig, fileId, trackId) = await ImportedAsync();
        await using var _ = rig;
        await rig.RunPortionAsync();

        rig.Library.Time.Advance(TimeSpan.FromDays(29));
        Assert.That(await rig.Store.RequeueCreditsAsync(), Is.Zero, "the credits are current for 30 days");

        rig.Library.Time.Advance(TimeSpan.FromDays(1));
        rig.Network.Offline = true;
        var offline = await rig.Credits.GetAsync(trackId);
        Assert.That(await rig.Store.RequeueCreditsAsync(), Is.EqualTo(1));
        await rig.RunPortionAsync();
        var stillThere = await rig.Credits.GetAsync(trackId);

        Assert.Multiple(() =>
        {
            Assert.That(offline.Status, Is.EqualTo(CreditsStatus.Loaded));
            Assert.That(offline.IsStale, Is.True);
            Assert.That(offline.Credits!.Credits, Has.Count.EqualTo(8), "the stored credits are shown until new ones arrive");
            Assert.That(stillThere.Credits!.Credits, Has.Count.EqualTo(8), "a failed refresh keeps them");
            Assert.That(StepOf(rig, fileId), Is.EqualTo("waiting"));
        });

        rig.Network.Offline = false;
        rig.Network.Json(IsCredits, MusicBrainzAnswers.Read("recording-credits-without-work.json"));
        await rig.Store.RequeueCreditsAsync();
        await rig.RunPortionAsync();

        var fresh = await rig.Credits.GetAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(fresh.IsStale, Is.False);
            Assert.That(fresh.Credits!.Credits, Has.Count.EqualTo(2), "the next portion with a network brought the new credits");
            Assert.That(StepOf(rig, fileId), Is.EqualTo("done"));
        });
    }

    [Test]
    public async Task CreditsStoredUnderAClockThatRanAhead_AreAskedForAgain()
    {
        var (rig, _, _) = await ImportedAsync();
        await using var _ = rig;
        await rig.RunPortionAsync();
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE metadata_cache SET fetched_at = fetched_at + 600000"));
        Assert.That(await rig.Store.RequeueCreditsAsync(), Is.Zero, "a clock that was put right by a few minutes changes nothing");

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE metadata_cache SET fetched_at = fetched_at + 86400000 * 20"));

        Assert.That(await rig.Store.RequeueCreditsAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task AnOrdinaryImportAfterTheCreditsExpired_RefreshesThemInItsPortion()
    {
        var (rig, fileId, trackId) = await ImportedAsync();
        await using var _ = rig;
        await rig.Coordinator.StartAsync();
        await rig.RunPortionAsync();
        Assert.That(CreditsCalls(rig), Is.EqualTo(1));

        // 31 days later the app is still running and online; nothing but a new import starts a portion.
        rig.Library.Time.Advance(TimeSpan.FromDays(31));
        rig.Network.Json(IsCredits, MusicBrainzAnswers.Read("recording-credits-without-work.json"));
        rig.Scheduler.Clear();
        await rig.ImportAsync("Новая", "Никто", subfolder: "Новая");
        for (var i = 0; i < 300 && rig.Scheduler.Scheduled.Count == 0; i++)
        {
            await Task.Delay(10);
        }

        await rig.RunPortionAsync();

        var state = await rig.Credits.GetAsync(trackId);
        Assert.Multiple(() =>
        {
            Assert.That(CreditsCalls(rig), Is.EqualTo(2), "the portion of the new import took the expired credits with it");
            Assert.That(state.IsStale, Is.False);
            Assert.That(state.Credits!.Credits, Has.Count.EqualTo(2));
            Assert.That(StepOf(rig, fileId), Is.EqualTo("done"));
        });
    }

    // The artist of the library

    [Test]
    public async Task ACreditedName_OpensTheArtistOfTheLibrary_ByMbidOrByName()
    {
        var (rig, _, trackId) = await ImportedAsync();
        await using var _ = rig;
        await rig.RunPortionAsync();
        var credits = (await rig.Credits.GetAsync(trackId)).Credits!.Credits;
        var radiohead = rig.Library.Read(c => c.Scalar<long>("SELECT id FROM artist WHERE name = 'Radiohead'"));

        var named = credits.First(c => c.Name == "Radiohead");
        var spelled = new MbRecordingCredit(CreditGroup.Performers, "performer", "RADIOHEAD", null, []);

        var found = await rig.Credits.FindArtistsAsync([named, spelled, .. credits.Where(c => c.Name == "Nigel Godrich")]);

        Assert.That(found, Is.EquivalentTo(new Dictionary<MbRecordingCredit, long> { [named] = radiohead, [spelled] = radiohead }),
            "by MBID and by name without one; the producer has no page in the library");
    }
}
