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

    [Test]
    public async Task ARememberedAnswerGivesTheMbidWithoutANewRequest()
    {
        await _rig.Client.SearchRecordingsAsync(new RecordingQuery("Karma Police", "Radiohead", "OK Computer"), OutboundIntent.AfterImport, default);
        var requests = _rig.Network.Requests.Count;

        var mbid = await new CachedRecordingIdentity(_rig.Client).MbidOfAsync(Copy("Karma Police", "Radiohead"), default);

        Assert.That(mbid, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
        Assert.That(_rig.Network.Requests, Has.Count.EqualTo(requests));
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
