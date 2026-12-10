using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Playback;

namespace PocketMusic.Tests.Playback;

public sealed class ReplayGainTagTests
{
    [TestCase("id3.mp3")]
    [TestCase("vorbis.ogg")]
    [TestCase("freeform.m4a")]
    public void ReadsBothGainsAndPeaksFromEachTagContainer(string file)
    {
        var tags = Read(file);
        Assert.Multiple(() =>
        {
            Assert.That(tags.RgTrackGain, Is.EqualTo(-6.25));
            Assert.That(tags.RgTrackPeak, Is.EqualTo(.52));
            Assert.That(tags.RgAlbumGain, Is.EqualTo(-7.5));
            Assert.That(tags.RgAlbumPeak, Is.EqualTo(.9));
        });
    }

    [Test]
    public void OpusR128UsesSignedQ78AndTheReplayGainReference()
    {
        var tags = Read("r128.opus");
        Assert.That(tags.RgTrackGain, Is.EqualTo(-5));
        Assert.That(tags.RgAlbumGain, Is.EqualTo(3));
    }

    [Test]
    public void NonFiniteTagsDoNotApplyReplayGainOrPreamp()
    {
        var tags = Read("invalid.mp3");
        Assert.That(tags.RgTrackGain, Is.Null);
        Assert.That(tags.RgAlbumGain, Is.Null);
        Assert.That(tags.RgTrackPeak, Is.Null);
        var decision = LoudnessPlanner.Plan(LoudnessMode.Auto, true,
            new(tags.RgTrackGain, tags.RgTrackPeak, tags.RgAlbumGain, tags.RgAlbumPeak), null, null, null, 5);
        Assert.That(decision, Is.EqualTo(new LoudnessInfo(LoudnessBasis.NoData)));
    }

    private static TagSnapshot Read(string name)
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "ReplayGain", name);
        var format = ContainerSniffer.Sniff(path);
        return new TagReader(NullLogger<TagReader>.Instance, new Core.Platform.LocalFileSystem()).Read(path, format);
    }
}
