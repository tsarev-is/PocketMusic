using System.Net;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Networking;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The client of MusicBrainz on saved answers, the User-Agent of its requests and the cache with its terms.
/// </summary>
public sealed class MusicBrainzClientTests
{
    private MetadataRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await MetadataRig.CreateAsync();
        _rig.Network.WithKarmaPolice();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _rig.DisposeAsync();
    }

    private OutboundIntent Intent => OutboundIntent.AfterImport;

    [Test]
    public async Task SearchRecordings_ParsesCandidatesWithReleasesAndCredits()
    {
        var result = await _rig.Client.SearchRecordingsAsync(new RecordingQuery("Karma Police", "Radiohead", "OK Computer"), Intent, default);

        Assert.That(result.FromCache, Is.False);
        Assert.That(result.Value, Has.Count.EqualTo(2));
        var best = result.Value[0];
        Assert.Multiple(() =>
        {
            Assert.That(best.Id, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
            Assert.That(best.Title, Is.EqualTo("Karma Police"));
            Assert.That(best.LengthMs, Is.EqualTo(261000));
            Assert.That(best.Score, Is.EqualTo(100));
            Assert.That(best.ArtistText, Is.EqualTo("Radiohead"));
            Assert.That(best.Credits[0].ArtistId, Is.EqualTo(MusicBrainzAnswers.Radiohead));
            Assert.That(best.Releases, Has.Count.EqualTo(2));
            Assert.That(best.Releases[1].Id, Is.EqualTo(MusicBrainzAnswers.OkComputerRelease));
            Assert.That(best.Releases[1].Year, Is.EqualTo(1997));
            Assert.That(best.Releases[1].IsOfficial, Is.True);
            Assert.That(best.Releases[1].Group!.Id, Is.EqualTo(MusicBrainzAnswers.OkComputerGroup));
            Assert.That(best.Releases[1].Group!.PrimaryType, Is.EqualTo("Album"));
            Assert.That(best.Releases[0].Group!.SecondaryTypes, Is.EqualTo(new[] { "Compilation" }));
            Assert.That(result.Value[1].Disambiguation, Is.EqualTo("live"));
        });
    }

    [Test]
    public async Task SearchRecordings_AsksThroughTheDeclaredOperation_WithQueryOfTitleArtistAlbum()
    {
        await _rig.Client.SearchRecordingsAsync(new RecordingQuery("Karma Police", "Radiohead", "OK Computer"), Intent, default);

        var request = _rig.Network.Requests.Single();
        Assert.That(request.Uri.AbsolutePath, Is.EqualTo("/ws/2/recording"));
        var query = Uri.UnescapeDataString(request.Uri.Query);
        Assert.That(query, Does.Contain("recording:\"Karma Police\"").And.Contain("artist:\"Radiohead\"").And.Contain("release:\"OK Computer\"").And.Contain("fmt=json"));
        Assert.That((await _rig.Journal.ReadAsync()).Select(e => (e.Operation, e.Provider)), Is.EqualTo(new[] { (OutboundOperation.FileEnrichment, OutboundProvider.MusicBrainz) }));
    }

    [Test]
    public async Task GetRecording_ParsesTheLookup()
    {
        var result = await _rig.Client.GetRecordingAsync(MusicBrainzAnswers.KarmaPoliceRecording, Intent, default);

        Assert.That(result.Value, Is.Not.Null);
        Assert.That(result.Value!.Title, Is.EqualTo("Karma Police"));
        Assert.That(result.Value.Releases.Single().Group!.Title, Is.EqualTo("OK Computer"));
        Assert.That(Uri.UnescapeDataString(_rig.Network.Requests.Single().Uri.Query), Does.Contain("inc=releases+artist-credits+release-groups+media"));
    }

    [Test]
    public async Task GetRelease_ParsesMediaAndTracks()
    {
        var result = await _rig.Client.GetReleaseAsync(MusicBrainzAnswers.OkComputerRelease, Intent, default);

        var release = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(release.Title, Is.EqualTo("OK Computer"));
            Assert.That(release.Date, Is.EqualTo("1997-05-21"));
            Assert.That(release.Group!.FirstReleaseDate, Is.EqualTo("1997-05-21"));
            Assert.That(release.Media.Single().TrackCount, Is.EqualTo(12));
            var karma = release.Media.Single().Tracks.Single(t => t.Title == "Karma Police");
            Assert.That(karma.Position, Is.EqualTo(6));
            Assert.That(karma.RecordingId, Is.EqualTo(MusicBrainzAnswers.KarmaPoliceRecording));
            Assert.That(karma.LengthMs, Is.EqualTo(261000));
        });
    }

    [Test]
    public async Task SearchArtists_ParsesTheCandidates()
    {
        _rig.Network.Json(FakeWeb.Path("/ws/2/artist"), MusicBrainzAnswers.Read("artist-search-radiohead.json"));

        var result = await _rig.Client.SearchArtistsAsync("Radiohead", Intent, default);

        Assert.That(result.Value.Select(a => (a.Id, a.Name, a.Type, a.Country, a.Score)),
            Is.EqualTo(new[] { (MusicBrainzAnswers.Radiohead, "Radiohead", (string?)"Group", (string?)"GB", (int?)100), ("c0ffee00-1111-4222-8333-444455556666", "Radiohead Tribute", "Group", null, 54) }));
        Assert.That(result.Value[0].Begin, Is.EqualTo("1985"));
        Assert.That(result.Value[1].End, Is.EqualTo("2011"));
        Assert.That(result.Value[1].Disambiguation, Is.EqualTo("cover band"));
    }

    private void ReleaseGroupPages(string secondPage = "release-groups-page2.json")
    {
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/release-group" && u.Query.Contains("offset=0", StringComparison.Ordinal), MusicBrainzAnswers.Read("release-groups-page1.json"));
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/release-group" && u.Query.Contains("offset=2", StringComparison.Ordinal), MusicBrainzAnswers.Read(secondPage));
    }

    [Test]
    public async Task GetReleaseGroups_ReadsEveryPage()
    {
        ReleaseGroupPages();

        var result = await _rig.Client.GetReleaseGroupsAsync(MusicBrainzAnswers.Radiohead, Intent, default);

        Assert.That(result.Value.Select(g => g.Title), Is.EqualTo(new[] { "OK Computer", "OK Computer OKNOTOK 1997 2017", "Pablo Honey" }));
        Assert.That(result.Value[1].SecondaryTypes, Is.EqualTo(new[] { "Compilation" }));
        Assert.That(_rig.Network.Requests, Has.Count.EqualTo(2));
        Assert.That(_rig.Network.Requests[0].Uri.Query, Does.Contain("limit=100").And.Contain("offset=0").And.Contain("artist=" + MusicBrainzAnswers.Radiohead));
        Assert.That(_rig.Network.Requests[1].Uri.Query, Does.Contain("offset=2"));
    }

    [Test]
    public async Task UnknownEntity_IsNoDataAndNotCached()
    {
        var result = await _rig.Client.GetRecordingAsync("00000000-0000-4000-8000-000000000000", Intent, default);
        Assert.That(result.Value, Is.Null);

        await _rig.Client.GetRecordingAsync("00000000-0000-4000-8000-000000000000", Intent, default);
        Assert.That(_rig.Network.MusicBrainzCalls, Is.EqualTo(2), "a missing record is asked again");
    }

    [Test]
    public void ServerError_IsUnavailable()
    {
        _rig.Network.Status(FakeWeb.Path("/ws/2/artist"), HttpStatusCode.InternalServerError);

        Assert.ThrowsAsync<MetadataUnavailableException>(() => _rig.Client.SearchArtistsAsync("Radiohead", Intent, default));
    }

    [Test]
    public void Offline_IsUnavailable()
    {
        _rig.Network.Offline = true;

        Assert.ThrowsAsync<MetadataUnavailableException>(() => _rig.Client.GetReleaseAsync(MusicBrainzAnswers.OkComputerRelease, Intent, default));
    }

    [Test]
    public void SwitchedOff_NothingIsSent()
    {
        _rig.Services.SetEnabled(OutboundProvider.MusicBrainz, false);

        Assert.ThrowsAsync<OutboundServiceDisabledException>(() => _rig.Client.GetReleaseAsync(MusicBrainzAnswers.OkComputerRelease, Intent, default));
        Assert.That(_rig.Network.Requests, Is.Empty);
    }

    [Test]
    public async Task UserAgent_CarriesAppVersionAndRepository_WithoutAnyContactOfTheOwner()
    {
        await _rig.Client.GetReleaseAsync(MusicBrainzAnswers.OkComputerRelease, Intent, default);

        var agent = _rig.Network.Requests.Single().UserAgent!;
        Assert.That(agent, Does.Contain("PocketMusic/0.3.0").And.Contain("https://example.org/pocketmusic"));
        Assert.That(agent, Does.Not.Contain("@"));
    }

    [Test]
    public void UserAgent_OfTheBuild_IsTheProductWithItsRepositoryAddress()
    {
        var agent = MetadataUserAgent.ForBuild("0.3.0");

        Assert.That(agent.Value, Does.StartWith("PocketMusic/0.3.0 ( https://").And.EndWith(" )"));
        Assert.That(agent.Value, Does.Not.Contain("@"));
        Assert.That(new MetadataUserAgent(string.Empty, string.Empty).Value, Is.EqualTo("PocketMusic"));
    }

    [Test]
    public async Task UserAgent_FollowsTheRedirectOfCoverArtArchive()
    {
        _rig.Network.Route(u => u.Host == "coverartarchive.org", _ => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("https://ia800000.us.archive.org/1/items/mbid-" + MusicBrainzAnswers.OkComputerRelease + "/mbid-front-500.jpg") },
        });
        _rig.Network.Route(u => u.Host.StartsWith("ia800000", StringComparison.Ordinal), _ => new HttpResponseMessage(HttpStatusCode.NotFound));

        await _rig.Covers.GetFrontAsync(MusicBrainzAnswers.OkComputerRelease, Intent, default);

        Assert.That(_rig.Network.Requests, Has.Count.EqualTo(6));
        Assert.That(_rig.Network.Requests.Select(r => r.UserAgent), Is.All.EqualTo("PocketMusic/0.3.0 ( https://example.org/pocketmusic )"));
    }

    private static async Task<T> AdvanceUntilAsync<T>(MetadataRig rig, Task<T> task)
    {
        for (var step = 0; step < 4000 && !task.IsCompleted; step++)
        {
            rig.Library.Time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Delay(1);
        }

        return await task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task EveryRequestThatReachesTheNetwork_IsASecondFromTheLast_ARedirectHopIncluded()
    {
        await _rig.DisposeAsync();
        _rig = await MetadataRig.CreateAsync(new MetadataTuning { RequestInterval = TimeSpan.FromSeconds(1), RetryPauses = [], UnavailableBackoff = TimeSpan.Zero });
        _rig.Network.WithKarmaPolice();
        // The first search is answered with a redirect to the same host; the others are plain.
        _rig.Network.Route(u => u.AbsolutePath == "/ws/2/recording" && u.Query.Contains("Moved", StringComparison.Ordinal), _ => new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("https://musicbrainz.org/ws/2/recording/" + MusicBrainzAnswers.KarmaPoliceRecording + "?inc=releases&fmt=json") },
        });

        var searches = new[] { "Moved", "Two", "Three" }.Select(t => _rig.Client.SearchRecordingsAsync(new RecordingQuery(t, "Radiohead", null), Intent, default)).ToList();
        await AdvanceUntilAsync(_rig, Task.WhenAll(searches));

        var at = _rig.Network.Requests.Where(r => r.IsMusicBrainz).Select(r => r.At).Order().ToList();
        Assert.That(at, Has.Count.EqualTo(4), "three searches and the hop of the redirect");
        for (var i = 1; i < at.Count; i++)
        {
            Assert.That(at[i] - at[i - 1], Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1)), $"requests {i - 1} and {i} at the network");
        }
    }

    [TestCase("musicbrainz.org")]
    [TestCase("api.acoustid.org")]
    public async Task RequestSpacingStartsAtTheTransportHandoff(string host)
    {
        var clock = new HandoffClock();
        using var client = new HttpClient(new HostRequestSpacing(new HandoffTransport(clock), TimeSpan.FromSeconds(1), clock, host));
        using var first = await client.GetAsync($"https://{host}/first");
        var second = client.GetAsync($"https://{host}/second");
        var delay = clock.Delay;
        clock.Advance(TimeSpan.FromSeconds(1));
        using var response = await second.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(delay, Is.EqualTo(TimeSpan.FromSeconds(1)));
    }

    private sealed class HandoffClock : FakeTimeProvider
    {
        public TimeSpan Delay { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delay = dueTime;
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class HandoffTransport(FakeTimeProvider clock) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Test]
    public async Task Cache_TwoDaysOld_AnswersWithoutARequest()
    {
        ReleaseGroupPages();
        await _rig.Client.GetReleaseGroupsAsync(MusicBrainzAnswers.Radiohead, Intent, default);
        var asked = _rig.Network.Requests.Count;

        _rig.Library.Time.Advance(TimeSpan.FromDays(2));
        var again = await _rig.Client.GetReleaseGroupsAsync(MusicBrainzAnswers.Radiohead, Intent, default);

        Assert.That(again.FromCache, Is.True);
        Assert.That(again.Refresh, Is.Null);
        Assert.That(again.Value, Has.Count.EqualTo(3));
        Assert.That(_rig.Network.Requests, Has.Count.EqualTo(asked));
    }

    [Test]
    public async Task Cache_EightDaysOld_ShowsTheCachedAnswerAndRefreshesInTheBackground()
    {
        ReleaseGroupPages();
        await _rig.Client.GetReleaseGroupsAsync(MusicBrainzAnswers.Radiohead, Intent, default);
        var asked = _rig.Network.Requests.Count;
        // A new album appeared at MusicBrainz in the meantime.
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/release-group" && u.Query.Contains("offset=2", StringComparison.Ordinal), """
            {"release-group-count":3,"release-groups":[{"id":"6e3f1b92-7c8d-4e4f-a02b-3d7c9f1e5b08","title":"The Bends","primary-type":"Album","secondary-types":[],"first-release-date":"1995-03-13"}]}
            """);

        _rig.Library.Time.Advance(TimeSpan.FromDays(8));
        var stale = await _rig.Client.GetReleaseGroupsAsync(MusicBrainzAnswers.Radiohead, Intent, default);

        Assert.That(stale.FromCache, Is.True, "the owner sees the cached discography at once");
        Assert.That(stale.Value.Select(g => g.Title), Does.Contain("Pablo Honey"));
        Assert.That(stale.Refresh, Is.Not.Null);
        await stale.Refresh!;
        Assert.That(_rig.Network.Requests.Count, Is.EqualTo(asked + 2), "the refresh asked again");

        var fresh = await _rig.Client.GetReleaseGroupsAsync(MusicBrainzAnswers.Radiohead, Intent, default);
        Assert.That(fresh.FromCache, Is.True);
        Assert.That(fresh.Value.Select(g => g.Title), Does.Contain("The Bends").And.Not.Contain("Pablo Honey"));
    }

    [Test]
    public async Task Cache_RefreshThatFails_KeepsTheOldAnswer()
    {
        ReleaseGroupPages();
        await _rig.Client.GetReleaseGroupsAsync(MusicBrainzAnswers.Radiohead, Intent, default);
        _rig.Library.Time.Advance(TimeSpan.FromDays(8));
        _rig.Network.Offline = true;

        var stale = await _rig.Client.GetReleaseGroupsAsync(MusicBrainzAnswers.Radiohead, Intent, default);
        await stale.Refresh!;

        Assert.That(stale.Value, Has.Count.EqualTo(3));
        Assert.That(_rig.Library.Count("SELECT COUNT(*) FROM metadata_cache WHERE provider = 'musicbrainz' AND key LIKE 'release-groups:%'"), Is.EqualTo(1));
    }

    [Test]
    public async Task Cache_IsKeptByTheDatabaseAcrossRestarts()
    {
        await _rig.Client.GetReleaseAsync(MusicBrainzAnswers.OkComputerRelease, Intent, default);
        var rebuilt = new MetadataCache(_rig.Library.Writer, _rig.Library.Time, _rig.Library.Log.For<MetadataCache>());

        var stored = await rebuilt.TryGetAsync("musicbrainz", "release:" + MusicBrainzAnswers.OkComputerRelease);

        Assert.That(stored, Is.Not.Null);
        Assert.That(stored!.Value.Payload, Does.Contain("OK Computer"));
        Assert.That(stored.Value.IsExpired(_rig.Library.Time.GetUtcNow()), Is.False);
    }

    [Test]
    public async Task ABrokenAnswerAnEarlierVersionKept_IsAskedForAgain()
    {
        _rig.Network.WithKarmaPolice();
        var query = new RecordingQuery("Karma Police", "Radiohead", "OK Computer");
        await _rig.Client.SearchRecordingsAsync(query, Intent, default);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE metadata_cache SET payload = substr(payload, 1, length(payload) / 2)"));

        Assert.That((await _rig.Client.SearchRecordingsAsync(query, Intent, default)).Value, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AnAnswerOfAnotherBuildThatWasKept_IsAskedForAgain()
    {
        _rig.Network.WithKarmaPolice();
        var query = new RecordingQuery("Karma Police", "Radiohead", "OK Computer");
        await _rig.Client.SearchRecordingsAsync(query, Intent, default);
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE metadata_cache SET payload = '{\"recordings\":[{\"artist-credit\":[null]}]}'"));

        Assert.That(await _rig.Client.TryGetRememberedRecordingsAsync(query), Is.Null);
        Assert.That((await _rig.Client.SearchRecordingsAsync(query, Intent, default)).Value, Has.Count.EqualTo(2));
    }

    [TestCase("<html>Sign in to the network</html>")]
    [TestCase("{\"recordings\":[{\"id\":")]
    [TestCase("[]")]
    [TestCase("{\"recordings\":[{\"artist-credit\":[null]}]}")]
    public async Task AnAnswerThatIsNotJson_IsNotKept(string body)
    {
        _rig.Network.Json(u => u.AbsolutePath == "/ws/2/recording", body);
        var query = new RecordingQuery("Karma Police", "Radiohead", "OK Computer");
        Assert.ThrowsAsync<MetadataUnavailableException>(() => _rig.Client.SearchRecordingsAsync(query, Intent, default));

        _rig.Network.WithKarmaPolice();

        Assert.That((await _rig.Client.SearchRecordingsAsync(query, Intent, default)).Value, Has.Count.EqualTo(2));
    }

    [Test]
    public void AnAnswerStoredUnderAClockThatRanAhead_DoesNotStayFreshUntilThatDay()
    {
        var now = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(new StoredAnswer("{}", now.AddYears(5), TimeSpan.FromDays(30)).IsExpired(now), Is.True);
            Assert.That(new StoredAnswer("{}", now.AddDays(20), TimeSpan.FromDays(30)).IsExpired(now), Is.True);
            Assert.That(new StoredAnswer("{}", now.AddMinutes(5), TimeSpan.FromDays(30)).IsExpired(now), Is.False);
            Assert.That(new StoredAnswer("{}", now.AddYears(5), null).IsExpired(now), Is.False);
        });
    }
}
