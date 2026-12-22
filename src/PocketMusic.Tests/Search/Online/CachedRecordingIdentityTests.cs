using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// The MBID of a network copy comes only from an answer MusicBrainz already gave; the search never asks it anything.
/// </summary>
public sealed class CachedRecordingIdentityTests
{
    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await MetadataRig.CreateAsync();
        _rig.Network.WithKarmaPolice();
    }

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private static NormalizedCopy Copy(string title, string artist, string? album = "OK Computer", long? durationMs = 261_000) =>
        ResultNormalizer.Normalize(Raws.Track("vid00000001", title, artist, album, durationMs));

    [Test, SetUICulture("en-US")]
    public void TheNoteOfAnArtistFollowsTheLanguageOfTheInterface_AlsoInResultsFoundEarlier()
    {
        var artist = new MbArtist("id", "Radiohead", null, "Group", "GB", null, "1985", null, null);
        var choice = new ArtistIdentityChoice(artist.Id, CachedRecordingIdentity.ArtistDetail(artist), artist.Type);
        var card = OnlineSearch.ArtistCards(Raws.Artist("UC1", "Radiohead"), [], [choice, new("other", "US", "Person")])[0];
        Assert.That(card.Note, Is.EqualTo("group, GB, 1985"));

        var saved = System.Text.Json.JsonSerializer.Serialize(card);
        Assert.That(saved, Does.Not.Contain("group"), "the word of one language is not kept with the session");
        var restored = System.Text.Json.JsonSerializer.Deserialize<ArtistCard>(saved)!;
        // The culture is of this test only: the runner puts it back.
        System.Globalization.CultureInfo.CurrentUICulture = TestLanguage.Russian;
        Assert.That((card.Note, restored.Note), Is.EqualTo(("группа, GB, 1985", "группа, GB, 1985")));
    }

    [Test]
    public async Task ARememberedAnswerGivesTheMbidWithoutANewRequest()
    {
        await _rig.Client.SearchRecordingsAsync(new RecordingQuery("Karma Police", "Radiohead", "OK Computer"), OutboundIntent.AfterImport, default);
        var requests = _rig.Network.Requests.Count;

        var mbid = await new CachedRecordingIdentity(_rig.Client).MbidOfAsync(Copy("Karma Police", "Radiohead"), default);

        Assert.That(mbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
        Assert.That(_rig.Network.Requests, Has.Count.EqualTo(requests));
    }

    [TestCase("Live", 270_000L)]
    [TestCase("Cover", null)]
    public async Task CachedStudioAnswerDoesNotIdentifyOtherVersionsOrSupplyTheirLength(string version, long? expectedLength)
    {
        await _rig.Client.SearchRecordingsAsync(new RecordingQuery("Karma Police", "Radiohead", "OK Computer"), OutboundIntent.AfterImport, default);
        var copy = Copy($"Karma Police ({version})", "Radiohead");
        var identity = new CachedRecordingIdentity(_rig.Client);
        Assert.That(await identity.MbidOfAsync(copy, default), Is.Null);
        Assert.That(await identity.CanonicalLengthAsync(copy, default), Is.EqualTo(expectedLength));
        if (expectedLength.HasValue)
            Assert.That(await identity.MbidOfAsync(Copy(copy.Raw.Title, "Radiohead", durationMs: expectedLength), default),
                Is.EqualTo("5c1d0b7e-6a2f-4b9d-8e3a-7b4c9d2f1a06"));
        Assert.That(await identity.MbidOfAsync(Copy("Karma Police (Remastered)", "Radiohead"), default),
            Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
    }

    [Test, NonParallelizable]
    public async Task OneRememberedAnswerServesBothDecisionsAndDuplicateReferences()
    {
        await _rig.Client.SearchRecordingsAsync(new RecordingQuery("Karma Police", "Radiohead", "OK Computer"), OutboundIntent.AfterImport, default);
        var db = _rig.Library.Database;
        db.ClearPool();
        var reads = 0;
        using (var reader = db.OpenConnection())
            SQLitePCL.raw.sqlite3_trace(reader.Handle, (object _, string sql) =>
            {
                if (sql.Contains("FROM metadata_cache", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref reads);
            }, null);
        var raw = Copy("Karma Police", "Radiohead").Raw;
        var source = new FakeSource { Results = _ => [raw, raw, raw with { Id = "short", DurationMs = 100_000 }] };
        var search = new OnlineSearch([source], new CollectionMatcher(db, new()), null, TimeProvider.System,
            NullLogger<OnlineSearch>.Instance, new CachedRecordingIdentity(_rig.Client));
        var results = await OnlineRig.RunAsync(search, "radiohead");
        Assert.That(reads, Is.EqualTo(1));
        Assert.That(results.Tracks.Single(t => t.Primary.Raw.Id == raw.Id).Primary.Mbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
        var other = results.Tracks.Single(t => t.Primary.Raw.Id == "short").Primary;
        Assert.That(other.Mbid, Is.Null);
        Assert.That(other.DurationDiffers);
    }

    [Test]
    public async Task ACopyWithoutARememberedAnswerHasNoMbidAndNothingIsAsked()
    {
        var mbid = await new CachedRecordingIdentity(_rig.Client).MbidOfAsync(Copy("Paranoid Android", "Radiohead"), default);

        Assert.That(mbid, Is.Null);
        Assert.That(_rig.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task ARememberedAnswerThatDoesNotFitTheCopyGivesNoMbid()
    {
        await _rig.Client.SearchRecordingsAsync(new RecordingQuery("Karma Police", "Radiohead", "OK Computer"), OutboundIntent.AfterImport, default);

        var mbid = await new CachedRecordingIdentity(_rig.Client).MbidOfAsync(Copy("Karma Police", "Radiohead", durationMs: 100_000), default);

        Assert.That(mbid, Is.Null, "the length differs by more than the tolerance");
    }

    [Test]
    public async Task ACopyWithoutAnArtistHasNoMbid()
    {
        var copy = ResultNormalizer.Normalize(Raws.Track("vid00000001", "Karma Police", "x") with { Artists = [] });

        Assert.That(await new CachedRecordingIdentity(_rig.Client).MbidOfAsync(copy, default), Is.Null);
    }
}
