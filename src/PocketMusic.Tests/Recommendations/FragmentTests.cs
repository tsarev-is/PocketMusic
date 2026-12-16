using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Tests.Analysis.Sound;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The fragment of a candidate: what is loaded of a stream, under which operation, and what is left of it.
/// </summary>
public sealed class FragmentTests
{
    private const string Stream = "https://rr1.googlevideo.com/videoplayback?id=1";
    private const string Playlist = "https://cf-hls-media.sndcdn.com/playlist/a/playlist.m3u8?sig=1";

    private SoundRig _sound = null!;
    private FakeWeb _web = null!;
    private OutboundJournal _journal = null!;
    private ExternalServices _services = null!;
    private FragmentSource _source = null!;
    private readonly FakePlaying _playing = new();
    private bool _wifi;

    [SetUp]
    public async Task SetUp()
    {
        _sound = await SoundRig.CreateAsync();
        _sound.Answer = (_, _) => SoundRig.Describe("7.mp3");
        _web = new FakeWeb(TimeProvider.System);
        _journal = new OutboundJournal(_sound.Library.Writer, _sound.Library.Time);
        _services = new ExternalServices(new HookedSettings(), _sound.Library.Writer);
        _wifi = true;
        _granted = 0;
        _playing.Pause();
        var http = new OutboundHttpClientFactory(new OutboundBoundary(_journal, _services, () => _wifi, NullLogger<OutboundBoundary>.Instance));
        _source = new FragmentSource(http, new AppDirectories(Path.Combine(_sound.Library.Root, "files"), Path.Combine(_sound.Library.Root, "nobackup"), Path.Combine(_sound.Library.Root, "cache")), _ => _web);
    }

    [TearDown]
    public async Task TearDown()
    {
        _web.Dispose();
        await _sound.DisposeAsync();
    }

    private int _granted;

    // As many fragments as anyone asks for, counted.
    private Task<bool> Grant(CancellationToken token)
    {
        _granted++;
        return Task.FromResult(true);
    }

    private OutboundIntent Intent => OutboundIntent.DiscoveryCandidates(() => _playing is not { IsPlaying: true });

    // The rig has downloaded its model over the same journal.
    private async Task<IReadOnlyList<OutboundEntry>> SentAsync() => [.. (await _journal.ReadAsync()).Where(e => e.Operation != OutboundOperation.SoundModelDownload)];

    private string[] Left => Directory.Exists(_source.Folder) ? Directory.GetFiles(_source.Folder) : [];

    [Test]
    public async Task OnlyTheBlocksTheDecoderAsksForAreLoaded()
    {
        var track = Bytes(4_000_000);
        var ranges = Serve(track);
        using (var media = await _source.OpenAsync(Item(Stream, 200_000), Intent, default))
        {
            Assert.That((media.Length, media.IsCut, media.DurationMs), Is.EqualTo((4_000_000L, false, 200_000L)));
            var buffer = new byte[300_000];
            Assert.That(ReadAll(media, 2_000_000, buffer), Is.EqualTo(300_000));
            Assert.That(buffer, Is.EqualTo(track[2_000_000..2_300_000]));
            Assert.That(ReadAll(media, 100, buffer.AsSpan(0, 50).ToArray()), Is.EqualTo(50));
            Assert.That(ReadAll(media, 3_999_990, buffer), Is.EqualTo(10), "the end of the file");
            Assert.That(Left, Has.Length.EqualTo(1));
        }

        Assert.That(Left, Is.Empty);
        Assert.That(ranges.Sum(r => r.To - r.From + 1), Is.LessThan(1_500_000), "of four million bytes");
        var entry = (await SentAsync()).Single();
        Assert.That((entry.Operation, entry.Provider, entry.Ok), Is.EqualTo(((OutboundOperation?)OutboundOperation.DiscoveryCandidates, (OutboundProvider?)OutboundProvider.YouTubeMusic, true)));
    }

    [Test]
    public async Task AFragmentHasALimitOfBytes()
    {
        Serve(Bytes(20_000_000));
        using var media = await _source.OpenAsync(Item(Stream, 200_000), Intent, default);
        var buffer = new byte[1_000_000];
        long position = 0;
        while (media.Read(position, buffer) is > 0 and var read)
        {
            position += read;
        }

        // 45 of 200 seconds of twenty million bytes, half as much again and the headers: a stream that can only be read from its start ends before its middle.
        Assert.That(position, Is.InRange(6_000_000, FragmentTuning.MostBytes));
        Assert.That(media.Failure, Is.InstanceOf<IOException>());
        Assert.That(FragmentTuning.MostBytesOf(4_000_000, 200_000), Is.InRange(900_000, 2_500_000));
        Assert.That(FragmentTuning.MostBytesOf(400_000_000, 200_000), Is.EqualTo(FragmentTuning.MostBytes));
    }

    [Test]
    public async Task AServerThatGivesOnlyTheWholeTrackGivesNoFragment()
    {
        var body = new CountedStream(5_000_000);
        _web.Route(_ => true, _ =>
        {
            body = new CountedStream(5_000_000);
            var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
            answer.Content.Headers.ContentLength = body.Length;
            return answer;
        });

        Assert.ThrowsAsync<NotSupportedException>(() => _source.OpenAsync(Item(Stream, 200_000), Intent, default));
        Assert.That(body.Taken, Is.Zero, "nothing of the track is read");
        Assert.That(Left, Is.Empty);

        using var ear = Sound(new Resolver()).Begin();
        Assert.That((await ear.HearAsync(Copy("1"), Intent, Grant, default)).Outcome, Is.EqualTo(HearOutcome.NoFragment));
        Assert.That(_web.Requests, Has.Count.EqualTo(2), "and it is not asked again");
    }

    [Test]
    public async Task TheMiddleIsFoundByTheLengthAndOnlyAWholeFragmentCounts()
    {
        Serve(Bytes(900_000));
        using (var media = await _source.OpenAsync(Item(Stream, 200_000), Intent, default))
        {
            Assert.That((media.StartMs(0), media.StartMs(245_000)), Is.EqualTo((77_500L, 100_000L)), "the audio knows its length better than the source");
            Assert.DoesNotThrow(() => media.CheckDecoded(45_000));
            Assert.DoesNotThrow(() => media.CheckDecoded(30_000));
            Assert.Throws<InvalidDataException>(() => media.CheckDecoded(29_000));
            Assert.Throws<InvalidDataException>(() => media.CheckDecoded(45_100));
        }

        using (var brief = await _source.OpenAsync(Item(Stream, 20_000), Intent, default))
        {
            Assert.That(brief.StartMs(0), Is.Zero);
            Assert.DoesNotThrow(() => brief.CheckDecoded(19_000), "a short track is heard whole");
        }

        using var unknown = await _source.OpenAsync(Item(Stream, 0), Intent, default);
        Assert.Throws<NotSupportedException>(() => unknown.StartMs(0));

        using var ear = Sound(new Resolver(), new Decoder { Milliseconds = 12_000 }).Begin();
        Assert.That((await ear.HearAsync(Copy("1"), Intent, Grant, default)).Outcome, Is.EqualTo(HearOutcome.NoFragment));
    }

    [Test]
    public async Task MusicOrAMobileNetworkStopTheNextRequest()
    {
        Serve(Bytes(4_000_000));
        using var media = await _source.OpenAsync(Item(Stream, 200_000), Intent, default);
        _playing.Play(1);
        Assert.That(media.Read(2_000_000, new byte[10]), Is.Zero);
        Assert.That(media.Failure, Is.InstanceOf<PlaybackDeferredException>());

        _playing.Pause();
        _wifi = false;
        Assert.ThrowsAsync<OutboundWifiRequiredException>(() => _source.OpenAsync(Item(Stream, 200_000), Intent, default));
        Assert.That(_web.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AStreamOfPartsGivesThoseOfItsMiddle()
    {
        var parts = string.Concat(Enumerable.Range(0, 20).Select(i => $"#EXTINF:10.0,\npart{i}.m4s?sig=1\n"));
        _web.Route(u => u.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal), _ => Text("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-MAP:URI=\"init.mp4?sig=1\"\n" + parts + "#EXT-X-ENDLIST\n"));
        _web.Route(u => u.AbsolutePath.Contains("/a/init", StringComparison.Ordinal), _ => Text("[i]"));
        _web.Route(u => u.AbsolutePath.Contains("/a/part", StringComparison.Ordinal), r => Text("[" + Path.GetFileNameWithoutExtension(r.RequestUri!.AbsolutePath)[4..] + "]"));

        using var media = await _source.OpenAsync(Item(Playlist, 200_000) with { Hls = true }, Intent, default);

        var buffer = new byte[100];
        var read = ReadAll(media, 0, buffer);
        Assert.That(System.Text.Encoding.UTF8.GetString(buffer, 0, read), Is.EqualTo("[i][8][9][10][11]"), "40 of 200 seconds around the middle");
        Assert.That(media.IsCut, Is.True);
        Assert.That((await SentAsync()).Single().Operation, Is.EqualTo(OutboundOperation.DiscoveryCandidates));
    }

    [Test]
    public void APlaylistIsReadAsItsSourceWritesIt()
    {
        var address = new Uri("https://h.sndcdn.com/x/list.m3u8");
        var variants = HlsPlaylist.Parse("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow/index.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=2\nhigh.m3u8\n", address);
        Assert.That(variants.Variant, Is.EqualTo(new Uri("https://h.sndcdn.com/x/low/index.m3u8")));
        Assert.Throws<NotSupportedException>(() => HlsPlaylist.Parse("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n#EXTINF:10,\na\n", address));
        Assert.Throws<InvalidDataException>(() => HlsPlaylist.Parse("<html>", address));
        Assert.That(HlsPlaylist.Parse("#EXTM3U\n#EXTINF:20,\na\n", address).Middle(), Has.Count.EqualTo(1), "a short track is heard whole");
        Assert.That((FragmentTuning.StartMs(245_000), FragmentTuning.StartMs(30_000), FragmentTuning.StartMs(0)), Is.EqualTo((100_000L, 0L, 0L)));
    }

    // The numbers of the parts that are taken, of a track cut into parts of these lengths.
    [TestCase("10 10 10 10 10 10 10 10 10 10", "3 4 5 6")]
    [TestCase("7 13 4 20 9 11 6 18 12 5", "3 4 5")]
    [TestCase("20 15 10", "0 1 2", Description = "no longer than a fragment")]
    [TestCase("24 24 24 24 24 24", "", Description = "one is too short, two are too long")]
    [TestCase("30 30 60 30 30", "", Description = "the middle lies in a part longer than a fragment")]
    [TestCase("120 120 120", "")]
    [TestCase("5 40 100 5 5", "")]
    [TestCase("10 0 10 10 10 10 10", "", Description = "nobody knows how long a part is")]
    public void OnlyPartsThatMakeAFragmentAroundTheMiddleAreTaken(string lengths, string expected)
    {
        var parts = lengths.Split(' ').Select((length, i) => $"#EXTINF:{length},\n{i}\n");
        var middle = HlsPlaylist.Parse("#EXTM3U\n" + string.Concat(parts), new Uri("https://h.sndcdn.com/x/list.m3u8")).Middle();
        Assert.That(string.Join(' ', middle.Select(p => p.Segments[^1])), Is.EqualTo(expected));
    }

    [Test]
    public void AStreamWhosePartsMakeNoFragmentIsNotLoaded()
    {
        _web.Route(u => u.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal), _ => Text("#EXTM3U\n" + string.Concat(Enumerable.Range(0, 9).Select(i => $"#EXTINF:24.0,\npart{i}.mp3\n"))));
        Assert.ThrowsAsync<NotSupportedException>(() => _source.OpenAsync(Item(Playlist, 216_000) with { Hls = true }, Intent, default));
        Assert.That(_web.Requests, Has.Count.EqualTo(1), "the playlist alone");
    }

    [Test]
    public void TheOperationOfTheShelfReachesThePreviewsOfTheThreeSourcesAndNothingElse()
    {
        static OutboundProvider? Of(string address, HttpMethod? method = null) =>
            OutboundRegistry.HttpProvider(OutboundOperation.DiscoveryCandidates, new Uri(address), method ?? HttpMethod.Get, redirect: false);

        Assert.Multiple(() =>
        {
            Assert.That(Of(Stream), Is.EqualTo(OutboundProvider.YouTubeMusic));
            Assert.That(Of(Playlist), Is.EqualTo(OutboundProvider.SoundCloud));
            Assert.That(Of("https://api-v2.soundcloud.com/tracks/12?client_id=x"), Is.EqualTo(OutboundProvider.SoundCloud));
            Assert.That(Of("https://api-v2.soundcloud.com/media/soundcloud:tracks:12/abc/stream/hls?client_id=x"), Is.EqualTo(OutboundProvider.SoundCloud));
            Assert.That(Of("https://api-v2.soundcloud.com/users/12?client_id=x"), Is.Null);
            Assert.That(Of("https://example.com/a.mp3"), Is.Null);
            Assert.That(Of(Stream, HttpMethod.Post), Is.Null);
            Assert.That(OutboundRegistry.AllowsProcess(OutboundOperation.DiscoveryCandidates, OutboundProvider.YouTubeMusic), Is.True);
            Assert.That(OutboundRegistry.AllowsProcess(OutboundOperation.DiscoveryCandidates, OutboundProvider.ExtractorSite), Is.False);
            Assert.That(OutboundRegistry.AllowsProcessResult(OutboundOperation.DiscoveryCandidates, OutboundProvider.YouTubeMusic, new Uri(Stream), stream: true), Is.True);
        });
    }

    [Test]
    public async Task ACandidateIsHeardWithTheModelsOfTheCollectionAndLeavesNothingBehind()
    {
        Serve(Bytes(900_000));
        var resolver = new Resolver();
        var sound = Sound(resolver);
        using (var ear = sound.Begin())
        {
            var (outcome, vector, styles) = await ear.HearAsync(Copy("1"), Intent, Grant, default);
            Assert.That((outcome, vector), Is.EqualTo((HearOutcome.Heard, new[] { 7f, 1, 0, 0 })).Using<(HearOutcome, float[]?)>((a, b) => a.Item1 == b.Item1 && a.Item2!.SequenceEqual(b.Item2!)));
            Assert.That(styles!.Select(s => s.Name), Is.EqualTo(new[] { "Electronic---Synth-pop", "Electronic---Electro" }), "the styles heard in it tell its kind of music");
            Assert.That((await ear.HearAsync(Copy("2"), Intent, Grant, default)).Outcome, Is.EqualTo(HearOutcome.Heard));
            Assert.That((_sound.Opened, _sound.Closed), Is.EqualTo((1, 0)), "one load of the models for the run");
        }

        Assert.That(_sound.Closed, Is.EqualTo(1));
        Assert.That(Left, Is.Empty);
        Assert.That(_sound.Library.Count("SELECT (SELECT count(*) FROM track_vec) + (SELECT count(*) FROM track) + (SELECT count(*) FROM play_event)"), Is.Zero);
        Assert.That(resolver.Intents, Is.All.Matches<OutboundIntent>(i => i.Operation == OutboundOperation.DiscoveryCandidates), "not a preview of the owner");
        Assert.That(OutboundIntent.SelectedPreview.Operation, Is.EqualTo(OutboundOperation.Preview), "and the next press is one again");
        Assert.That((await SentAsync()).Select(e => e.Operation), Is.All.EqualTo(OutboundOperation.DiscoveryCandidates));
    }

    [Test]
    public async Task AnExpiredAddressIsResolvedOnceMoreAndABrokenOneGivesNoFragment()
    {
        var refusals = 1;
        var track = Bytes(900_000);
        _web.Route(_ => true, r => refusals-- > 0 ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Range(r, track));
        var resolver = new Resolver();
        using var ear = Sound(resolver).Begin();

        Assert.That((await ear.HearAsync(Copy("1"), Intent, Grant, default)).Outcome, Is.EqualTo(HearOutcome.Heard));
        Assert.That((resolver.Intents.Count, _granted), Is.EqualTo((2, 2)), "each address is a fragment of its own");

        refusals = 100;
        Assert.That((await ear.HearAsync(Copy("2"), Intent, Grant, default)).Outcome, Is.EqualTo(HearOutcome.NoFragment));
        Assert.That(resolver.Intents, Has.Count.EqualTo(4), "once, not again and again");
        Assert.That(Left, Is.Empty);

        // The last fragment of the week has an expired address.
        var last = 1;
        Assert.That((await ear.HearAsync(Copy("3"), Intent, _ => Task.FromResult(last-- > 0), default)).Outcome, Is.EqualTo(HearOutcome.NoFragment));
        Assert.That(resolver.Intents, Has.Count.EqualTo(5));
        Assert.That((await ear.HearAsync(Copy("4"), Intent, _ => Task.FromResult(false), default)).Outcome, Is.EqualTo(HearOutcome.Refused));
        Assert.That(resolver.Intents, Has.Count.EqualTo(5), "nothing is asked for without leave");
    }

    [Test]
    public async Task MusicThatStartsInTheMiddleIsNoFaultOfTheCandidateAndWithoutAModelNothingIsAskedFor()
    {
        Serve(Bytes(4_000_000));
        var decoder = new Decoder { Before = () => _playing.Play(1) };
        using (var ear = Sound(new Resolver(), decoder).Begin())
        {
            Assert.ThrowsAsync<PlaybackDeferredException>(() => ear.HearAsync(Copy("1"), Intent, Grant, default));
        }

        Assert.That(Left, Is.Empty);
        _playing.Pause();
        await _sound.Installer.DeleteAsync();
        var before = _web.Requests.Count;
        using var late = Sound(new Resolver()).Begin();
        Assert.That((await late.HearAsync(Copy("1"), Intent, Grant, default)).Outcome, Is.EqualTo(HearOutcome.NoModel));
        Assert.That(_web.Requests, Has.Count.EqualTo(before));
    }

    [Test]
    public async Task WhatAKilledProcessLeftIsRemovedAtTheNextStart()
    {
        Directory.CreateDirectory(_source.Folder);
        await File.WriteAllTextAsync(Path.Combine(_source.Folder, "x.part"), "left");

        Sound(new Resolver()).Clear();

        Assert.That(Left, Is.Empty);
    }

    private CandidateSound Sound(Resolver resolver, Decoder? decoder = null) =>
        new(new SoundAnalysis(_sound, _sound.Installer, _sound.Store, _sound, NullLogger<SoundAnalysis>.Instance), _sound.Work, _source, decoder ?? new Decoder(), resolver, [], _services,
            _sound.Device, _sound.Library.Time, NullLogger<CandidateSound>.Instance);

    private static RawResult Copy(string id) => new(RawKind.Track, "YouTubeMusic", id, "Песня", ["Кто-то"], null, 200_000, 1);

    private static PreviewItem Item(string address, long duration) => new("YouTubeMusic:1", address, new Dictionary<string, string> { ["User-Agent"] = "test" }, "Песня", null, duration);

    private static byte[] Bytes(int count)
    {
        var bytes = new byte[count];
        new Random(1).NextBytes(bytes);
        return bytes;
    }

    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private List<(long From, long To)> Serve(byte[] track)
    {
        var ranges = new List<(long, long)>();
        _web.Route(u => u.Host.EndsWith(".googlevideo.com", StringComparison.Ordinal), r =>
        {
            var range = r.Headers.Range!.Ranges.Single();
            ranges.Add((range.From!.Value, Math.Min(range.To!.Value, track.Length - 1)));
            return Range(r, track);
        });
        return ranges;
    }

    private static HttpResponseMessage Range(HttpRequestMessage request, byte[] track)
    {
        var range = request.Headers.Range!.Ranges.Single();
        var (from, to) = ((int)range.From!.Value, (int)Math.Min(range.To!.Value, track.Length - 1));
        var answer = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(track, from, to - from + 1) };
        answer.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, track.Length);
        return answer;
    }

    private static int ReadAll(FragmentMedia media, long position, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length && media.Read(position + total, buffer.AsSpan(total)) is > 0 and var read)
        {
            total += read;
        }

        return total;
    }

    private sealed class CountedStream(int length) : MemoryStream(new byte[length])
    {
        internal long Taken { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            Taken += read;
            return read;
        }
    }

    private sealed class Resolver : IPreviewStreamResolver
    {
        internal List<OutboundIntent> Intents { get; } = [];

        public Task<PreviewItem> ResolveAsync(NormalizedCopy copy, CancellationToken token)
        {
            Intents.Add(OutboundIntent.SelectedPreview);
            return Task.FromResult(Item(Stream, 200_000));
        }
    }

    /// <summary>
    /// Reads the middle of the stream, as the decoder of the phone does, and gives the models one spectrogram.
    /// </summary>
    private sealed class Decoder : IFragmentDecoder
    {
        internal Action? Before { get; init; }

        internal long Milliseconds { get; init; } = FragmentTuning.Seconds * 1000;

        public SoundPass Decode(FragmentMedia media, IReadOnlyList<SpectrogramRecipe> inputs, CancellationToken token)
        {
            Before?.Invoke();
            if (media.Read(media.Length / 2, new byte[1000]) == 0)
            {
                throw new InvalidDataException("The stream ended.");
            }

            return new SoundPass(null, Milliseconds, [new Spectrogram(SpectrogramRecipe.MusiCnn, 1, [1])]);
        }
    }
}
