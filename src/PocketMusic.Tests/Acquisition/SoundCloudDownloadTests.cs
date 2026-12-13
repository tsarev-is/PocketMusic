using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Player;
using PocketMusic.Tests.Sources;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The downloads of SoundCloud through the job pipeline: the app reads the track through api-v2 (recorded answers) and gives a scripted
/// yt-dlp only the address of the chosen stream. The original of the uploader is never asked for; the snippet of a subscription is never
/// published; the reasons of SoundCloud; the provenance; the same rules for a shared link.
/// </summary>
public sealed class SoundCloudDownloadTests
{
    private const string Archangel = "161335611";
    private DownloadHarness _h = null!;
    private SoundCloudRig _sc = null!;
    private SoundCloudRuntime _runtime = null!;
    private DownloadCoordinator _coordinator = null!;

    [SetUp]
    public async Task SetUp()
    {
        _h = await DownloadHarness.CreateAsync();
        _sc = await SoundCloudRig.CreateAsync();
        _runtime = new SoundCloudRuntime();
        var source = new SoundCloudSource(_runtime, _sc.Client, NullLogger<SoundCloudSource>.Instance);
        var engine = new YtDlpDownloadEngine(_runtime, NullLogger<YtDlpDownloadEngine>.Instance, [source]);
        _h.Runner = new DownloadRunner(_h.Store, engine, _h.Verifier, _h.Publishing, _h.Library.Storage, _h.Network, _h.Files, _h.Safety.Directories,
            _h.Library.Log.For<DownloadRunner>(), DownloadHarness.Fast);
        _coordinator = new DownloadCoordinator(_h.Store, _h.Runner, _h.Work, _h.Network, _h.Library.Storage, _h.Files, _h.Safety.Directories, _h.Settings,
            _h.Library.Log.For<DownloadCoordinator>());
    }

    [TearDown]
    public async Task TearDown()
    {
        await _h.DisposeAsync();
        await _sc.DisposeAsync();
    }

    private static NormalizedCopy Copy(string fixture = "track-downloadable.json") =>
        ResultNormalizer.Normalize(SoundCloudResults.Track(SoundCloudParser.Track(SoundCloudFixtures.Read(fixture))));

    private void Lasts(long ms) => _h.Verifier.Probe = _ => new MediaProbe(true, ms);

    private async Task<DownloadJob> DownloadAsync(NormalizedCopy copy)
    {
        var id = await _coordinator.EnqueueAsync(NetworkDownloads.Track(copy));
        await _h.RunAsync();
        return await _h.JobAsync(id);
    }

    private async Task<DownloadJob> ShareAsync(string address)
    {
        await _coordinator.ReceiveLinkAsync(DownloadLinks.Parse(address)!);
        await _h.RunAsync();
        return (await _h.Store.GetAllAsync()).Single(j => j.Url == address || j.Url == address.Split('?')[0]);
    }

    private (string SourceId, string? Url, string? Officiality, long? Bitrate, JsonElement Verification) Provenance() => _h.Library.Read(c => c.Query(
        "SELECT source_id, url, officiality, original_bitrate, verification_json FROM provenance WHERE source='download'",
        r => (r.GetString(0), r.GetStringOrNull(1), r.GetStringOrNull(2), r.IsDBNull(3) ? (long?)null : r.GetInt64(3),
            JsonDocument.Parse(r.GetString(4)).RootElement.Clone()))).Single();

    private long Files() => _h.Library.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM file"));

    private static string Arg(IReadOnlyList<string> args, string name) => args[args.ToList().IndexOf(name) + 1];

    // The address of the stream api-v2 gives for a transcoding of a recorded track.
    private static string Transcoding(string fixture, string preset, string protocol) =>
        new Uri(JsonNode.Parse(SoundCloudFixtures.Read(fixture))!["media"]!["transcodings"]!.AsArray()
            .First(t => (string?)t!["preset"] == preset && (string?)t["format"]!["protocol"] == protocol)!["url"]!.GetValue<string>()).AbsolutePath;

    [Test]
    public async Task ATrackFromTheSearch_DownloadsTheAac160StreamAndRecordsItsProvenance()
    {
        _sc.Track("track-downloadable.json");
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        Lasts(242_542);

        var job = await DownloadAsync(Copy());

        Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(job.Quality, Is.EqualTo("AAC 160"));
        Assert.That(DownloadTexts.SourceLine(job), Is.EqualTo("SoundCloud · AAC 160"));
        Assert.That(_sc.Api.Select(u => u.AbsolutePath), Is.EqualTo(new[]
        {
            "/tracks/" + Archangel, Transcoding("track-downloadable.json", "aac_160k", "hls"),
        }), "the app reads the track and resolves its AAC 160 stream; nothing else is asked");
        Assert.That(_sc.Web.Requests.Select(r => r.Uri.AbsolutePath), Has.None.EndsWith("/download"), "the original of the uploader is never asked for");
        var call = _runtime.Calls.Single();
        Assert.That((call.Operation, call.Provider), Is.EqualTo(((OutboundOperation?)OutboundOperation.Download, OutboundProvider.SoundCloud)));
        Assert.That(call.Args.Last(), Is.EqualTo(SoundCloudRig.Media(Archangel, hls: true)), "yt-dlp gets only the address of the chosen media");
        Assert.That(call.Args, Does.Contain("--force-generic-extractor"), "yt-dlp never discovers the formats of SoundCloud");
        Assert.That(call.Args, Has.None.Contains("soundcloud.com/"));
        Assert.That(Path.GetFileName(Arg(call.Args, "-o")), Is.EqualTo(Archangel + ".fhls_aac_160k.m4a"));
        var (sourceId, url, officiality, bitrate, verification) = Provenance();
        Assert.That(sourceId, Is.EqualTo("SoundCloud:" + Archangel));
        Assert.That(url, Is.EqualTo("https://soundcloud.com/burial-uk-1/archangel"));
        Assert.That(officiality, Is.EqualTo("reupload"));
        Assert.That(bitrate, Is.EqualTo(160));
        Assert.That(verification.GetProperty("quality").GetString(), Is.EqualTo("AAC 160"));
        Assert.That(verification.GetProperty("account").GetString(), Is.EqualTo("Burial Uk"));
        Assert.That(verification.GetProperty("delivery").GetString(), Is.EqualTo("stream"));
    }

    [Test]
    public async Task AnAacStreamThatCameFragmented_IsSavedAsAPlainMp4WithItsWholeDuration()
    {
        // The recorded track, with the length of the fixture stream (6 s); the platform reads the length from the MP4 header only.
        var track = JsonNode.Parse(SoundCloudFixtures.Read("track-downloadable.json"))!;
        track["duration"] = 6037;
        track["full_duration"] = 6037;
        _sc.Track("track-downloadable.json", track.ToJsonString());
        _runtime.Scripts.Enqueue(SoundCloudRuntime.FragmentedStream());
        string? probed = null;
        _h.Verifier.Probe = path =>
        {
            probed = path;
            return new MediaProbe(true, HeaderDurationMs(path));
        };

        var job = await DownloadAsync(Copy());

        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.Imported, DownloadReason.None)), "the check sees the whole track");
        Assert.That(probed, Does.EndWith(".m4a"));
        Assert.That(Files(), Is.EqualTo(1));
    }

    // The duration the movie header gives, as MediaMetadataRetriever reads it; a fragmented file says 0 s there.
    private static long HeaderDurationMs(string path)
    {
        var data = File.ReadAllBytes(path);
        for (var at = 0; at + 8 <= data.Length;)
        {
            var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
            var type = System.Text.Encoding.ASCII.GetString(data, at + 4, 4);
            if (type == "moof")
                return 0;
            if (type == "moov")
            {
                for (var inner = at + 8; inner + 8 <= at + size;)
                {
                    var length = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(inner));
                    if (System.Text.Encoding.ASCII.GetString(data, inner + 4, 4) == "mvhd")
                    {
                        var scale = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(inner + 20));
                        var duration = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(inner + 24));
                        return duration * 1000L / scale;
                    }

                    inner += length;
                }
            }

            at += size;
        }

        return 0;
    }

    [Test]
    public async Task AboutTheTrack_ShowsTheAccountTheDateAndTheStream()
    {
        _sc.Track("track-downloadable.json");
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        Lasts(242_542);
        var job = await DownloadAsync(Copy());

        var details = await new ShellQueries(_h.Library.Database).GetTrackDetailsAsync(job.TrackId!.Value);
        var info = TrackInfo.Build(details, null, LoudnessMode.Off);

        var date = DateTimeOffset.FromUnixTimeMilliseconds(details!.FetchedAt!.Value).ToLocalTime()
            .ToString("d MMMM", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
        Assert.That(info.Origin, Is.EqualTo($"SoundCloud · Burial Uk · {date} · поток · AAC 160 · перезаливка"));
        Assert.That(info.SourceUri, Is.EqualTo(new Uri("https://soundcloud.com/burial-uk-1/archangel")), "«Открыть источник»");
    }

    [Test]
    public async Task TheSameTrackAgain_ReturnsTheTrackThatIsThere()
    {
        _sc.Track("track-downloadable.json");
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        Lasts(242_542);
        var first = await DownloadAsync(Copy());
        var asked = _sc.Api.Count;

        var second = await DownloadAsync(Copy());

        Assert.That(second.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(second.Reason, Is.EqualTo(DownloadReason.AlreadyInCollection));
        Assert.That(second.TrackId, Is.EqualTo(first.TrackId));
        Assert.That(_runtime.Calls, Has.Count.EqualTo(1), "nothing is downloaded the second time");
        Assert.That(_sc.Api, Has.Count.EqualTo(asked), "nothing is asked either");
        Assert.That(Files(), Is.EqualTo(1));
    }

    [Test]
    public async Task ASnippetInsteadOfTheTrack_IsNeverPublished()
    {
        _sc.Track("track-downloadable.json");
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        Lasts(30_000);

        var job = await DownloadAsync(Copy());

        Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.SubscriptionOnly));
        Assert.That(job.ErrorDetail, Is.EqualTo("snippet"));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Только по подписке SoundCloud"));
        Assert.That(DownloadActions.For(job)[0], Is.EqualTo(DownloadAction.OtherSource));
        Assert.That(Files(), Is.Zero, "the snippet is not in the collection");
    }

    [Test]
    public async Task AFileThatIsShortForAnotherReason_IsAFailedCheck()
    {
        _sc.Track("track-downloadable.json");
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        Lasts(120_000);

        var job = await DownloadAsync(Copy());

        Assert.That(job.Reason, Is.EqualTo(DownloadReason.VerificationFailed));
    }

    [Test]
    public async Task ATrackOfGoPlus_EndsWithTheReasonOfTheSubscriptionBeforeAnyTransfer()
    {
        _sc.Track("track-snip.json");

        var job = await DownloadAsync(Copy("track-snip.json"));

        Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.SubscriptionOnly));
        Assert.That(DownloadActions.IsFinalReason(job.Reason), Is.True);
        Assert.That(_runtime.Calls, Is.Empty, "nothing is transferred");
        Assert.That(_sc.Api.Select(u => u.AbsolutePath), Has.None.StartsWith("/media/"), "not even the snippet is resolved");
    }

    [Test]
    public async Task ADeletedTrack_IsRemovedByItsUploaderWithAnotherSource()
    {
        _sc.Web.Status(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/tracks/" + Archangel, System.Net.HttpStatusCode.NotFound);

        var job = await DownloadAsync(Copy());

        Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.Unavailable));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Удалён или закрыт автором"));
        Assert.That(DownloadActions.For(job)[0], Is.EqualTo(DownloadAction.OtherSource));
        Assert.That(DownloadActions.SectionOf(job), Is.EqualTo(DownloadSection.Errors));
        Assert.That(_runtime.Calls, Is.Empty);
    }

    [Test]
    public async Task ATrackClosedForTheRegion_HasItsReason()
    {
        _sc.Track("track-block.json");

        var job = await DownloadAsync(Copy());

        Assert.That(job.Reason, Is.EqualTo(DownloadReason.RegionRestricted));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Недоступен в вашем регионе"));
        Assert.That(DownloadActions.For(job)[0], Is.EqualTo(DownloadAction.OtherSource));
        Assert.That(_runtime.Calls, Is.Empty);
    }

    [Test]
    public async Task AnExpiredAddressOfTheMedia_IsAnErrorOfTheTransfer()
    {
        _sc.Track("track-downloadable.json");
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Fails("ERROR: [generic] Unable to download webpage: HTTP Error 403: Forbidden"));

        var job = await DownloadAsync(Copy());

        Assert.That(job.State, Is.Not.EqualTo(DownloadState.Imported));
        Assert.That(Files(), Is.Zero);
    }

    [TestCase("track-downloadable.json", "https://soundcloud.com/burial-uk-1/archangel?utm_source=clipboard", "hls_aac_160k", "AAC 160", 160, "aac_160k",
        TestName = "Shared link of a track with the original allowed: the stream AAC 160")]
    [TestCase("track-mp3.json", "https://soundcloud.com/uploader-43/vyxoda-net", "hls_mp3_1_0", "MP3 128", 128, "mp3_1_0",
        TestName = "Shared link of an old track: the HLS stream MP3 128, not the progressive one")]
    public async Task ASharedLink_IsDownloadedByTheSameRules(string fixture, string address, string format, string quality, int bitrate, string preset)
    {
        _sc.Track(fixture);
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        var full = JsonNode.Parse(SoundCloudFixtures.Read(fixture))!["full_duration"]!.GetValue<long>();
        Lasts(full);

        var job = await ShareAsync(address);

        Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(job.Source, Is.EqualTo("SoundCloud"));
        Assert.That(job.FormatId, Is.EqualTo(format));
        var id = JsonNode.Parse(SoundCloudFixtures.Read(fixture))!["id"]!.GetValue<long>().ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.That(_sc.Api.Select(u => u.AbsolutePath), Is.EqualTo(new[] { "/resolve", Transcoding(fixture, preset, "hls") }),
            "the shared address is resolved by the app, and only the chosen stream after it");
        Assert.That(_sc.Web.Requests.Select(r => r.Uri.AbsolutePath), Has.None.EndsWith("/download"));
        var call = _runtime.Calls.Single();
        Assert.That(call.Args.Last(), Is.EqualTo(SoundCloudRig.Media(id, hls: true)));
        var (sourceId, _, _, original, verification) = Provenance();
        Assert.That(sourceId, Is.EqualTo("SoundCloud:" + id));
        Assert.That(verification.GetProperty("quality").GetString(), Is.EqualTo(quality));
        Assert.That(original, Is.EqualTo(bitrate), "the bitrate of the stream SoundCloud told");
        Assert.That(verification.GetProperty("delivery").GetString(), Is.EqualTo("stream"));
    }

    [Test]
    public async Task ASharedLinkOfAGoPlusTrack_IsTitledByTheTrack()
    {
        _sc.Track("track-snip.json");

        var job = await ShareAsync("https://soundcloud.com/octobersveryown/drake-gods-plan");

        Assert.That(job.Reason, Is.EqualTo(DownloadReason.SubscriptionOnly));
        Assert.That((job.Title, job.Artist), Is.EqualTo(("God's Plan", "Drake")), "the title SoundCloud gave, not «SoundCloud»");
        Assert.That(job.SourceId, Is.EqualTo("386265671"));
        Assert.That(job.Link?.TitleResolved, Is.True);
        Assert.That(DownloadTexts.RowName(job), Does.StartWith("Ссылка „God's Plan“"));
        var other = PocketMusic.Search.SearchIntent.FromDownload(job);
        Assert.That((other.Query, other.Chip), Is.EqualTo(("Drake God's Plan", PocketMusic.Core.Search.SearchChip.Tracks)),
            "«Другой источник» searches the track the source named");
    }

    [Test]
    public async Task ALinkSharedWhileSoundCloudIsOff_IsTitledByItsAddress()
    {
        new ExternalServices(_h.Settings).SetEnabled(OutboundProvider.SoundCloud, false);

        await _coordinator.ReceiveLinkAsync(DownloadLinks.Parse("https://soundcloud.com/octobersveryown/drake-gods-plan")!);

        var job = (await _h.Store.GetAllAsync()).Single();
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.SourceDisabled));
        Assert.That(job.Title, Is.EqualTo("Drake gods plan"), "the name the address gives, nothing was asked");
        Assert.That(_sc.Web.Requests, Is.Empty);
    }

    [Test]
    public async Task AnUploadTitledArtistDashTitle_IsTaggedWithThatArtistAndTitle()
    {
        var track = JsonNode.Parse(SoundCloudFixtures.Read("track-mp3.json"))!;
        track["title"] = "Skream - Midnight Request Line (sphynxx bootleg edit)";
        track["user"]!["username"] = "SPHYNXX";
        track["publisher_metadata"] = null;
        _sc.Track("track-mp3.json", track.ToJsonString());
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        Lasts(227_709);

        var job = await ShareAsync("https://soundcloud.com/uploader-43/vyxoda-net");

        Assert.That(job.State, Is.EqualTo(DownloadState.Imported));
        Assert.That((job.Title, job.Artist), Is.EqualTo(("Midnight Request Line (sphynxx bootleg edit)", "Skream")),
            "the artist is in the title; the account that uploaded it stays in the provenance");
        Assert.That(Provenance().Verification.GetProperty("account").GetString(), Is.EqualTo("SPHYNXX"));
    }

    [Test]
    public async Task ASharedSet_IsAnAlbumTitledWithoutADash()
    {
        var release = JsonNode.Parse(SoundCloudFixtures.Read("user-albums.json"))!["collection"]!.AsArray()
            .Single(p => p!["title"]!.GetValue<string>() == "Evergreen")!.ToJsonString();
        _sc.Web.Json(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/resolve", release);
        // The tail of the set: two old tracks with their MP3 128 streams (the first five give only encrypted streams).
        var tail = new JsonArray();
        foreach (var id in new[] { 606745077L, 606744174L })
        {
            var track = JsonNode.Parse(SoundCloudFixtures.Read("track-mp3.json"))!;
            track["id"] = id;
            tail.Add(track);
        }

        _sc.Web.Json(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/tracks", tail.ToJsonString());

        await _coordinator.ReceiveLinkAsync(DownloadLinks.Parse("https://soundcloud.com/afterthebinfluence/sets/evergreen")!);
        await _h.RunAsync();

        var album = (await _h.Store.GetAllAsync()).Single(j => j.ParentId is null);
        Assert.That(album.Title, Is.EqualTo("After The Burial · Evergreen"));
        Assert.That(DownloadTexts.SourceLine(album), Is.EqualTo("SoundCloud · MP3 128"), "the row of the set tells its quality");
        Assert.That(album.Title, Does.Not.Contain("—"), "the owner allows no long dash in the interface");
        Assert.That(await _h.ChildrenAsync(album.Id), Has.Count.EqualTo(9));
    }

    [Test]
    public async Task ASharedLinkOfAGoPlusTrack_EndsWithTheSameReasonAsFromTheSearch()
    {
        _sc.Track("track-snip.json");

        var job = await ShareAsync("https://soundcloud.com/octobersveryown/drake-gods-plan");

        Assert.That(job.State, Is.EqualTo(DownloadState.Failed));
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.SubscriptionOnly));
        Assert.That(_runtime.Calls, Is.Empty);
        Assert.That(Files(), Is.Zero);
    }

    [Test]
    public async Task ASharedLinkThatGivesAnUnmarkedSnippet_IsJudgedByTheWholeDurationAndNeverPublished()
    {
        // The answer does not mark the stream as a snippet: only its whole duration (199 s), which the app read, tells the 30 s file apart.
        var track = JsonNode.Parse(SoundCloudFixtures.Read("track-snip.json"))!;
        track["policy"] = "MONETIZE";
        foreach (var transcoding in track["media"]!["transcodings"]!.AsArray())
        {
            transcoding!["snipped"] = false;
            transcoding["url"] = transcoding["url"]!.GetValue<string>().Replace("/preview/", "/stream/", StringComparison.Ordinal);
        }
        _sc.Track("track-snip.json", track.ToJsonString());
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        Lasts(30_000);

        var job = await ShareAsync("https://soundcloud.com/octobersveryown/drake-gods-plan");

        Assert.That((job.State, job.Reason, job.ErrorDetail), Is.EqualTo((DownloadState.Failed, DownloadReason.SubscriptionOnly, "snippet")));
        Assert.That(job.ExpectedDurationMs, Is.EqualTo(199_001), "the full duration of the track, not the 30 s yt-dlp would read");
        Assert.That(Files(), Is.Zero, "no file is published");
    }

    [Test]
    public async Task TwoAddressesOfOneTrack_PublishOneFile()
    {
        _sc.Track("track-downloadable.json");
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream(title: "Archangel (another encoding)"));
        Lasts(242_542);

        var first = await ShareAsync("https://soundcloud.com/burial-uk-1/archangel");
        var second = await ShareAsync("https://m.soundcloud.com/burial-uk-1/archangel");

        Assert.That(_runtime.Calls, Has.Count.EqualTo(2), "the second address is known as the same track only once SoundCloud resolved it");
        Assert.That(second.State, Is.EqualTo(DownloadState.Imported));
        Assert.That(second.TrackId, Is.EqualTo(first.TrackId));
        Assert.That(Files(), Is.EqualTo(1), "the other encoding of the same track is not published");
    }

    [Test]
    public async Task TwoAddressesOfOneTrackAtOnce_PublishOneFile()
    {
        _sc.Track("track-downloadable.json");
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream(title: "Archangel (another encoding)"));
        Lasts(242_542);

        await _coordinator.ReceiveLinkAsync(DownloadLinks.Parse("https://soundcloud.com/burial-uk-1/archangel")!);
        await _coordinator.ReceiveLinkAsync(DownloadLinks.Parse("https://m.soundcloud.com/burial-uk-1/archangel")!);
        await _h.RunAsync();

        var jobs = await _h.Store.GetAllAsync();
        Assert.That(jobs, Has.Count.EqualTo(2));
        Assert.That(jobs.Select(j => j.State), Has.All.EqualTo(DownloadState.Imported));
        Assert.That(jobs.Select(j => j.TrackId).Distinct().Count(), Is.EqualTo(1));
        Assert.That(Files(), Is.EqualTo(1));
    }

    [Test]
    public async Task WithSoundCloudSwitchedOff_ALinkWaitsForTheSwitch()
    {
        new ExternalServices(_h.Settings).SetEnabled(OutboundProvider.SoundCloud, false);
        var link = DownloadLinks.Parse("https://soundcloud.com/burial-uk-1/archangel")!;

        await _coordinator.ReceiveLinkAsync(link);

        var job = (await _h.Store.GetAllAsync()).Single();
        Assert.That(job.Reason, Is.EqualTo(DownloadReason.SourceDisabled));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Источник SoundCloud выключен"));
        Assert.That(_runtime.Calls, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OneWifiRuleServesEverySource(bool on)
    {
        await _coordinator.SetWifiOnlyAsync(on);

        var id = await _coordinator.EnqueueAsync(NetworkDownloads.Track(Copy()));

        Assert.That((await _h.JobAsync(id)).WifiOnly, Is.EqualTo(on));
    }

    [TestCase("source.soundcloud.wifi-only")]
    [TestCase("source.bandcamp.wifi-only")]
    public void AnOwnWifiRuleOfASourceBecomesTheCommonOne_Once(string old)
    {
        _h.Settings.Set(old, "on");

        Assert.That(NewCoordinator().WifiOnly, Is.True, "a phone that kept a source to Wi-Fi does not start to use mobile data");

        _h.Settings.Set(DownloadCoordinator.WifiOnlyKey, "off");
        Assert.That(NewCoordinator().WifiOnly, Is.False, "what the owner chose afterwards stays");

        DownloadCoordinator NewCoordinator() => new(_h.Store, _h.Runner, _h.Work, _h.Network, _h.Library.Storage, _h.Files, _h.Safety.Directories,
            _h.Settings, _h.Library.Log.For<DownloadCoordinator>());
    }

    [Test]
    public async Task LeavingWifiDuringTheTransfer_WaitsForWifiAndTheSameJobGoesOnWhenItIsBack()
    {
        await _coordinator.SetWifiOnlyAsync(true);
        _sc.Track("track-downloadable.json");
        var transferring = new TaskCompletionSource();
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Endless(() => transferring.TrySetResult()));
        _runtime.Scripts.Enqueue(SoundCloudRuntime.Stream());
        Lasts(242_542);
        var id = await _coordinator.EnqueueAsync(NetworkDownloads.Track(Copy()));
        var run = _h.Runner.RunAsync();
        await transferring.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Wi-Fi -> mobile data: one transport for the transfer that runs and for the outbound boundary.
        _h.Network.IsUnmetered = false;
        _sc.HasWifi = false;
        _h.Network.Raise();
        await _h.WaitForStateAsync(id, DownloadState.WaitingForNetwork);
        var waiting = await _h.JobAsync(id);

        // Mobile data -> Wi-Fi: the same job continues.
        _h.Network.IsUnmetered = true;
        _sc.HasWifi = true;
        _h.Network.Raise();
        await _h.WaitForStateAsync(id, DownloadState.Imported);
        _h.Runner.RequestStop(StopCause.System);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(waiting.Reason, Is.EqualTo(DownloadReason.WifiRequired));
        Assert.That(DownloadTexts.Status(waiting), Is.EqualTo("Ждёт Wi-Fi"));
        Assert.That(_runtime.Calls, Has.Count.EqualTo(2), "the transfer started again on Wi-Fi");
        Assert.That((await _h.Store.GetAllAsync()).Select(j => j.Id), Is.EqualTo(new[] { id }), "the same job, not a new one");
        Assert.That(Files(), Is.EqualTo(1));
    }

    [Test]
    public async Task AWifiOnlyJobOnMobileData_NeverReachesSoundCloud()
    {
        await _coordinator.SetWifiOnlyAsync(true);
        _h.Network.IsUnmetered = false;
        _sc.HasWifi = false;
        _sc.Track("track-downloadable.json");
        var id = await _coordinator.EnqueueAsync(NetworkDownloads.Track(Copy()));

        await _h.RunAsync();

        Assert.That((await _h.JobAsync(id)).Reason, Is.EqualTo(DownloadReason.WifiRequired));
        Assert.That(_sc.Web.Requests, Is.Empty, "the scheduler, the runner and the boundary agree that this is not Wi-Fi");
        Assert.That(_h.Work.Scheduled.Last().Network, Is.EqualTo(DownloadNetwork.Unmetered));
    }

    [Test]
    public async Task OnMobileData_TheSoundCloudDownloadWaitsForWifi()
    {
        await _coordinator.SetWifiOnlyAsync(true);
        _h.Network.IsUnmetered = false;
        var id = await _coordinator.EnqueueAsync(NetworkDownloads.Track(Copy()));

        await _h.RunAsync();

        var job = await _h.JobAsync(id);
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForNetwork, DownloadReason.WifiRequired)));
        Assert.That(DownloadTexts.Status(job), Is.EqualTo("Ждёт Wi-Fi"));
        Assert.That(_runtime.Calls, Is.Empty);
    }

    [Test]
    public async Task TheSwitchOfTheDownloads_IsTheSwitchTheWholeAppHears()
    {
        var services = new ExternalServices(_h.Settings);
        var coordinator = new DownloadCoordinator(_h.Store, _h.Runner, _h.Work, _h.Network, _h.Library.Storage, _h.Files, _h.Safety.Directories,
            _h.Settings, _h.Library.Log.For<DownloadCoordinator>(), services);
        var heard = new List<(OutboundProvider, bool)>();
        services.Toggled += (_, e) => heard.Add((e.Provider, e.Enabled));

        await coordinator.SetSoundCloudAsync(false);

        Assert.That(heard, Is.EqualTo(new[] { (OutboundProvider.SoundCloud, false) }), "the preview and the settings hear it too");
        Assert.That(coordinator.Sources, Is.SameAs(services));
    }

    [Test]
    public void TheCommandOfYtDlp_TransfersOnlyTheGivenMedia()
    {
        var stream = SoundCloudParser.Track(SoundCloudFixtures.Read("track-mp3.json")).BestStream!;

        var args = SoundCloudSource.Arguments("https://cf-media.sndcdn.com/x.128.mp3", "/staging", "1954602163", 0, stream);

        Assert.That(stream.IsHls, Is.True, "of two MP3 128 streams, the HLS one");
        Assert.That(args.Last(), Is.EqualTo("https://cf-media.sndcdn.com/x.128.mp3"));
        Assert.That(args, Does.Contain("--force-generic-extractor"));
        Assert.That(Arg(args, "-o"), Is.EqualTo(Path.Combine("/staging", "1954602163.fhls_mp3_1_0.mp3")));
        Assert.That(Arg(args, "--print"), Does.StartWith("after_move:PMDONE\t0\t1954602163\thls_mp3_1_0\t"));
    }

    [Test]
    public void TheSnippetRule_IsAboutThirtySecondsOfALongerTrack()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FileVerification.IsSnippet(new MediaProbe(true, 30_000), 240_000), Is.True);
            Assert.That(FileVerification.IsSnippet(new MediaProbe(true, 25_000), 240_000), Is.True);
            Assert.That(FileVerification.IsSnippet(new MediaProbe(true, 35_000), 240_000), Is.True);
            Assert.That(FileVerification.IsSnippet(new MediaProbe(true, 24_000), 240_000), Is.False);
            Assert.That(FileVerification.IsSnippet(new MediaProbe(true, 30_000), 31_000), Is.False, "a track of half a minute is whole");
            Assert.That(FileVerification.IsSnippet(new MediaProbe(true, 30_000), null), Is.False);
            Assert.That(FileVerification.IsSnippet(new MediaProbe(false, 30_000), 240_000), Is.False);
        });
    }
}
