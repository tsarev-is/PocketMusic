using System.Net;
using PocketMusic.Core.Podcasts;
using PocketMusic.Desktop.Playback;
using PocketMusic.Tests.Podcasts;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// Episodes on the desktop, played by the real libmpv without an audio output from a network that is made up.
/// </summary>
[Platform("Linux")]
public sealed class DesktopEpisodeTests
{
    private const int Seconds = 6;

    [Test]
    [CancelAfter(60_000)]
    public async Task AnEpisodeOfAFeed_Plays()
    {
        await using var rig = await PodcastRig.CreateAsync();
        var sound = Tone();
        rig.Http.Handler = (request, _) => Task.FromResult(request.RequestUri!.Host == "audio.example"
            ? Part(sound, request) : PodcastRig.Reply(PodcastRig.Feed()));
        await rig.Refresh.SubscribeAsync(PodcastRig.Link);

        await PlaysAsync(rig, (await rig.Store.EpisodesAsync()).Single(), sound);
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task AnEpisodeOfAChannel_PlaysAndIsAskedForAnew()
    {
        await using var rig = await PodcastRig.CreateAsync();
        rig.Services.SetEnabled(Core.Metadata.Outbound.OutboundProvider.YouTube, true);
        var sound = Tone();
        var tube = new FakeTube(rig, videos: 1);
        var refused = false;
        tube.Media = range =>
        {
            // The first address has expired.
            if (refused)
                return Part(sound, From(range));
            refused = true;
            return new(HttpStatusCode.Forbidden);
        };
        await rig.Refresh.SubscribeAsync(FakeTube.Page);

        await PlaysAsync(rig, (await rig.Store.EpisodesAsync()).Single(), sound);
        Assert.That(tube.Addresses, Is.EqualTo(2));
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task AVideoThatYouTubeRefuses_SaysWhy()
    {
        await using var rig = await PodcastRig.CreateAsync();
        rig.Services.SetEnabled(Core.Metadata.Outbound.OutboundProvider.YouTube, true);
        var tube = new FakeTube(rig, videos: 1);
        await rig.Refresh.SubscribeAsync(FakeTube.Page);
        var episode = (await rig.Store.EpisodesAsync()).Single();
        tube.Error = "x: Private video. Sign in if you've been granted access to this video";
        using var streams = Streams(rig);

        using var source = streams.Find(streams.Episode(episode)!)!;

        Assert.That(source.Open(), Is.False);
        Assert.That(streams.EpisodeFailure, Is.EqualTo((VideoFailure?)VideoFailure.Private));
        rig.Services.SetEnabled(Core.Metadata.Outbound.OutboundProvider.YouTube, false);
        Assert.That(streams.Episode(episode), Is.Null, "nothing is asked for while YouTube is off");
    }

    private static AppStreams Streams(PodcastRig rig) => new(null!, null!, rig.Stream, null!, rig.Library.Log.For<AppStreams>(), rig.Http);

    private static async Task PlaysAsync(PodcastRig rig, Episode episode, byte[] sound)
    {
        if (!MpvCore.IsInstalled())
            Assert.Ignore("libmpv is not installed.");
        using var streams = Streams(rig);
        MpvDeck Deck() => new(new MpvCore(TimeProvider.System, "null", "Pocket Music", streams.Find), action => action(), TimeProvider.System);
        using var first = Deck();
        using var second = Deck();
        var player = new MpvPlayer(first, second, streams);

        Assert.That(player.OpenEpisode(episode, 2000, local: false), Is.True);

        await Task.Run(() => SpinWait.SpinUntil(() => player.IsPlaying && player.PositionMs > 2500, TimeSpan.FromSeconds(20)));
        Assert.That(player.PositionMs, Is.InRange(2500, Seconds * 1000), $"issue: {streams.LastIssue}, failure: {player.EpisodeFailure}");
        Assert.That(player.DurationMs, Is.EqualTo(Seconds * 1000).Within(50));
        player.CloseEpisode();
        Assert.That(sound, Is.Not.Empty);
    }

    // The first request of a stream has no range.
    private static long From(string range) => range.Length == 0 ? 0 : long.Parse(range["bytes=".Length..].Split('-')[0], System.Globalization.CultureInfo.InvariantCulture);

    private static HttpResponseMessage Part(byte[] sound, HttpRequestMessage request) => Part(sound, request.Headers.Range?.Ranges.Single().From ?? 0);

    private static HttpResponseMessage Part(byte[] sound, long from)
    {
        var response = PodcastRig.Reply(sound[(int)from..], "audio/wav", from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK);
        if (from > 0)
            response.Content.Headers.ContentRange = new(from, sound.Length - 1, sound.Length);
        return response;
    }

    private static byte[] Tone()
    {
        const int rate = 44100;
        using var file = new MemoryStream();
        using var writer = new BinaryWriter(file);
        var size = rate * 2 * Seconds;
        writer.Write("RIFF"u8);
        writer.Write(36 + size);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(size);
        for (var i = 0; i < rate * Seconds; i++)
            writer.Write((short)(8000 * Math.Sin(i * 2 * Math.PI * 440 / rate)));
        return file.ToArray();
    }
}
