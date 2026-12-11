using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Search;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The search of SoundCloud in «Найти и скачать», on the recorded answers.
/// </summary>
public sealed class SoundCloudSearchTests
{
    private SoundCloudRig _rig = null!;

    [SetUp]
    public async Task SetUp() => _rig = await SoundCloudRig.CreateAsync();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    private static OutboundIntent Find(string text) => OutboundIntent.Search(true, SearchTrigger.Find, text)!;

    private async Task<List<RawResult>> CollectAsync(string query)
    {
        var results = new List<RawResult>();
        await foreach (var result in _rig.NewSearch().SearchAsync(query, Find(query), CancellationToken.None))
            results.Add(result);
        return results;
    }

    private SoundCloudRig AnswerAll() => _rig.Search("tracks", "search-tracks.json").Search("users", "search-users.json")
        .Search("albums", "search-albums.json").Search("playlists", "search-playlists.json");

    [Test]
    public async Task Search_FindsTracksAccountsAlbumsAndPlaylists()
    {
        AnswerAll();

        var results = await CollectAsync("Burial Archangel");

        Assert.That(_rig.Api.Select(u => u.AbsolutePath).Order(), Is.EqualTo(new[] { "/search/albums", "/search/playlists", "/search/tracks", "/search/users" }));
        Assert.That(_rig.Api.Select(SoundCloudRig.Query).Distinct(), Is.EqualTo(new[] { "Burial Archangel" }));
        Assert.That(_rig.Api.Select(u => u.Query), Has.All.Contain("limit=20"));
        Assert.That(results.Count(r => r.Kind == RawKind.Track), Is.EqualTo(20));
        Assert.That(results.Count(r => r.Kind == RawKind.Artist), Is.EqualTo(8));
        Assert.That(results.Count(r => r.Kind == RawKind.Album), Is.EqualTo(8));
        Assert.That(results, Has.All.Property(nameof(RawResult.Source)).EqualTo("SoundCloud"));
        Assert.That(results.Where(r => r.Kind == RawKind.Track), Has.All.Property(nameof(RawResult.DurationMs)).Not.Null);
        Assert.That(results.Where(r => r.Kind == RawKind.Track), Has.All.Property(nameof(RawResult.PageUrl)).StartsWith("https://soundcloud.com/"));
        Assert.That(results.Where(r => r.Kind == RawKind.Track).Select(r => r.Format?.Codec).Distinct(), Is.EqualTo(new[] { "aac" }));
    }

    [Test]
    public async Task Search_IsOneSoundCloudRowOfTheJournalWithoutTheText()
    {
        AnswerAll();

        await CollectAsync("Burial Archangel");

        var rows = await _rig.Journal.ReadAsync();
        Assert.That(rows.Where(r => r.Provider == OutboundProvider.SoundCloud).ToList(), Has.Count.EqualTo(1));
        Assert.That(rows[0].Operation, Is.EqualTo(OutboundOperation.SourceSearch));
        Assert.That(rows[0].Ok, Is.True);
        Assert.That(_rig.Library.Read(c => c.Query("SELECT * FROM outbound_log", r => string.Join("|", Enumerable.Range(0, r.FieldCount)
            .Select(i => r.IsDBNull(i) ? "" : r.GetValue(i).ToString())))), Has.None.Contains("Archangel"));
    }

    [Test]
    public async Task CyrillicQuery_IsSentAlsoInLatinAndATrackOfBothAnswersComesOnce()
    {
        _rig.Search("tracks", "search-tracks-cyrillic.json", q => q.Contains("Сплин", StringComparison.Ordinal))
            .Search("tracks", "search-tracks-cyrillic.json", q => q.StartsWith("Splin", StringComparison.Ordinal))
            .Search("users", "search-tracks-empty.json").Search("albums", "search-tracks-empty.json").Search("playlists", "search-tracks-empty.json");

        var results = await CollectAsync("Сплин Выхода нет");

        var queries = _rig.Api.Where(u => u.AbsolutePath == "/search/tracks").Select(SoundCloudRig.Query).ToList();
        Assert.That(queries, Is.EquivalentTo(new[] { "Сплин Выхода нет", "Splin Vykhoda net" }));
        Assert.That(results, Has.Count.EqualTo(8), "the same tracks from both answers are given once");
        Assert.That(results.Select(r => r.Ref).Distinct().Count(), Is.EqualTo(results.Count));
    }

    [Test]
    public async Task NothingFound_IsZeroResultsWithoutAFailure()
    {
        _rig.EmptySearch();

        var results = await CollectAsync("qqqqqqqq");

        Assert.That(results, Is.Empty);
    }

    [Test]
    public async Task Switched_Off_SendsNothing()
    {
        _rig.Services.SetEnabled(OutboundProvider.SoundCloud, false);

        var error = Assert.ThrowsAsync<SourceSearchException>(async () => await CollectAsync("Burial"));

        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Disabled));
        Assert.That(_rig.Web.Requests, Is.Empty);
        Assert.That(await _rig.Journal.ReadAsync(), Is.Empty);
    }

    [Test]
    public async Task RestrictedTracks_AreMarkedAndNeverTheBestCopy()
    {
        _rig.Search("tracks", "search-tracks.json").Search("users", "search-tracks-empty.json").Search("albums", "search-tracks-empty.json")
            .Search("playlists", "search-tracks-empty.json");
        var snip = SoundCloudResults.Track(SoundCloudParser.Track(SoundCloudFixtures.Read("track-snip.json")));

        Assert.That(snip.Restriction, Is.EqualTo(SourceRestriction.SubscriptionOnly));
        var builder = new OnlineResultsBuilder(1, "God's Plan");
        builder.Add(snip with { Officiality = 1.0 });
        builder.Add(Raws.Track("vid00000001", "God's Plan", "Drake", durationMs: 199_000) with { Officiality = 0.2 });
        var card = builder.Publish().Tracks.Single();
        Assert.That(card.Primary.Raw.Source, Is.EqualTo("YouTubeMusic"), "the snippet of a subscription never becomes the best copy");
        Assert.That(card.Alternatives.Single().Raw.Restriction, Is.EqualTo(SourceRestriction.SubscriptionOnly));
        await Task.CompletedTask;
    }

    [Test]
    public void AShownCardOfAGoPlusCopy_TakesThePlayableCopyThatComesLaterAndKeepsItsPlace()
    {
        var snip = SoundCloudResults.Track(SoundCloudParser.Track(SoundCloudFixtures.Read("track-snip.json")));
        var builder = new OnlineResultsBuilder(1, "God's Plan");
        builder.Add(Raws.Track("vid00000009", "Другая песня", "Другой"));
        builder.Add(snip);
        var first = builder.Publish();
        var shown = first.Tracks.Single(t => t.Primary.Raw.Source == "SoundCloud");

        builder.Add(Raws.Track("vid00000001", "God's Plan", "Drake", durationMs: 199_000) with { Officiality = 0.2 });
        var second = builder.Publish();

        var card = second.Tracks.Single(t => t.ClusterId == shown.ClusterId);
        Assert.That(second.Tracks.Select(t => t.ClusterId), Is.EqualTo(first.Tracks.Select(t => t.ClusterId)), "no card moved");
        Assert.That(card.Primary.Raw.Source, Is.EqualTo("YouTubeMusic"), "the copy that can be had is the one the card acts on");
        Assert.That(card.Alternatives.Single().Raw.Restriction, Is.EqualTo(SourceRestriction.SubscriptionOnly));
    }

    [Test]
    public void ACopyOfTheAccountOfTheArtist_RanksWithTheOfficialChannelsAboveReuploads()
    {
        var builder = new OnlineResultsBuilder(1, "Ecepta Archangel");
        builder.Add(Raws.Track("vid00000001", "Archangel (Lyrics)", "Fan", durationMs: 200_000, officiality: 0.2));
        builder.Add(Raws.Track("vid00000002", "Archangel", "Some Band", durationMs: 210_000, officiality: 1.0));
        var remix = SoundCloudResults.Track(SoundCloudParser.Page(SoundCloudFixtures.Read("search-tracks.json"), SoundCloudParser.Track).Items
            .Single(t => t.Id == 351477145));
        builder.Add(remix);

        var cards = builder.Publish().Tracks;

        Assert.That(remix.Officiality, Is.EqualTo(SoundCloudOfficiality.ArtistAccount));
        Assert.That(cards.Select(c => c.Primary.Raw.Id), Is.EqualTo(new[] { "vid00000002", "351477145", "vid00000001" }),
            "the release audio first, then the account of the artist, then the reupload");
    }

    [Test]
    public void AShownCardOfAPlayableCopy_StaysOnItWhenABetterOneComes()
    {
        var builder = new OnlineResultsBuilder(1, "God's Plan");
        builder.Add(Raws.Track("vid00000001", "God's Plan", "Drake", durationMs: 199_000) with { Officiality = 0.2 });
        builder.Publish();

        builder.Add(Raws.Track("vid00000002", "God's Plan", "Drake", durationMs: 199_000) with { Officiality = 1.0 });
        var card = builder.Publish().Tracks.Single();

        Assert.That(card.Primary.Raw.Id, Is.EqualTo("vid00000001"), "a shown card does not change under the owner's finger");
        Assert.That(card.HasBetterCopy, Is.True);
    }

    [Test]
    public async Task InTheSharedSearch_SoundCloudGivesItsResultsAsTheyCome()
    {
        AnswerAll();
        var youtube = new FakeSource { Results = _ => [Raws.Track("vid00000001", "Archangel", "Burial")] };
        var search = OnlineRig.Create(_rig.Library, [youtube, _rig.NewSearch()]);

        var results = await OnlineRig.RunAsync(search, "Burial Archangel");

        Assert.That(results.Sources.Select(s => (s.Name, s.Status)), Is.EquivalentTo(new[]
            { ("YouTube Music", SourceStatus.Done), ("SoundCloud", SourceStatus.Done) }));
        Assert.That(results.Sources.Single(s => s.Name == "SoundCloud").Found, Is.EqualTo(36));
        Assert.That(results.Artists.Select(a => a.Raw.Source).Distinct(), Is.EqualTo(new[] { "SoundCloud" }), "the account is in «Исполнители»");
        Assert.That(results.Tracks.SelectMany(t => new[] { t.Primary }.Concat(t.Alternatives)).Count(c => c.Raw.Source == "SoundCloud"), Is.EqualTo(20));
    }

    [Test]
    public async Task AnEmptyAnswer_IsNothingFoundInTheLineAndTheOtherSourcesShowTheirResults()
    {
        _rig.EmptySearch();
        var youtube = new FakeSource { Results = _ => [Raws.Track("vid00000001", "Archangel", "Burial")] };
        var search = OnlineRig.Create(_rig.Library, [youtube, _rig.NewSearch()]);

        var results = await OnlineRig.RunAsync(search, "Burial Archangel");

        var soundCloud = results.Sources.Single(s => s.Name == "SoundCloud");
        Assert.That((soundCloud.Status, soundCloud.Found), Is.EqualTo((SourceStatus.Done, 0)));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.StatusLine(soundCloud), Is.EqualTo("SoundCloud · ничего не найдено"));
        Assert.That(results.Tracks, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AChangedSite_FailsOnlySoundCloud()
    {
        _rig.Web.Route(u => u.Host == "soundcloud.com", _ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(SoundCloudFixtures.Read("home-changed.html")) });
        var youtube = new FakeSource { Results = _ => [Raws.Track("vid00000001", "Archangel", "Burial")] };
        var search = OnlineRig.Create(_rig.Library, [youtube, _rig.NewSearch()]);

        var results = await OnlineRig.RunAsync(search, "Burial Archangel");

        var soundCloud = results.Sources.Single(s => s.Name == "SoundCloud");
        Assert.That((soundCloud.Status, soundCloud.Failure), Is.EqualTo((SourceStatus.Failed, (SourceFailure?)SourceFailure.SiteChanged)));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.StatusLine(soundCloud), Is.EqualTo("SoundCloud · недоступен"));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.SourceLine(soundCloud),
            Is.EqualTo("SoundCloud изменил сайт. Попробуйте позже или обновите приложение"));
        Assert.That(results.Tracks, Has.Count.EqualTo(1), "YouTube Music shows its results as usual");
    }

    [Test]
    public async Task ABlockedNetwork_IsItsOwnReasonAndTheOtherSourcesShowTheirResults()
    {
        _rig.Web.Offline = true;
        var youtube = new FakeSource { Results = _ => [Raws.Track("vid00000001", "Archangel", "Burial")] };
        var search = OnlineRig.Create(_rig.Library, [youtube, _rig.NewSearch()]);

        var results = await OnlineRig.RunAsync(search, "Burial Archangel");

        var soundCloud = results.Sources.Single(s => s.Name == "SoundCloud");
        Assert.That(soundCloud.Failure, Is.EqualTo(SourceFailure.Blocked));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.StatusLine(soundCloud), Is.EqualTo("SoundCloud · недоступен из текущей сети"));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.SourceLine(soundCloud),
            Is.EqualTo("SoundCloud недоступен из текущей сети. Попробуйте позже или выберите другой источник"));
        Assert.That(results.Tracks, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A429OverTheTimeOfTheSource_DidNotAnswerWithoutAnErrorOverTheResults()
    {
        await using var rig = await SoundCloudRig.CreateAsync(SoundCloudRig.Fast with { SearchTime = TimeSpan.FromMilliseconds(400) });
        await rig.Cache.PutAsync("soundcloud-key", "client_id", SoundCloudFixtures.Key, null);
        rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost, _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var youtube = new FakeSource { Results = _ => [Raws.Track("vid00000001", "Archangel", "Burial")] };
        var search = OnlineRig.Create(rig.Library, [youtube, rig.NewSearch()]);

        var results = await OnlineRig.RunAsync(search, "Burial Archangel");

        var soundCloud = results.Sources.Single(s => s.Name == "SoundCloud");
        Assert.That(soundCloud.Failure, Is.EqualTo(SourceFailure.NoAnswer));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.StatusLine(soundCloud), Is.EqualTo("SoundCloud · не ответил"));
        Assert.That(PocketMusic.Search.OnlineSearchTexts.SourceLine(soundCloud), Is.Empty, "no error over the results");
        Assert.That(rig.Api.Count, Is.GreaterThan(4), "the requests were repeated after a wait");
    }

    [Test]
    public async Task ASwitchedOffSource_IsNotInTheLineAndIsBackAtTheNextSearch()
    {
        AnswerAll();
        var youtube = new FakeSource { Results = _ => [Raws.Track("vid00000001", "Archangel", "Burial")] };
        var search = OnlineRig.Create(_rig.Library, [youtube, _rig.NewSearch()]);
        _rig.Services.SetEnabled(OutboundProvider.SoundCloud, false);

        var off = await OnlineRig.RunAsync(search, "Burial Archangel");

        Assert.That(off.Sources.Select(s => s.Name), Is.EqualTo(new[] { "YouTube Music" }), "no SoundCloud in the line of the sources");
        Assert.That(_rig.Web.Requests, Is.Empty);
        Assert.That((await _rig.Journal.ReadAsync()).Where(r => r.Provider == OutboundProvider.SoundCloud), Is.Empty);
        Assert.That(search.CanPreview("SoundCloud"), Is.False);

        _rig.Services.SetEnabled(OutboundProvider.SoundCloud, true);
        var on = await OnlineRig.RunAsync(search, "Burial Archangel");

        Assert.That(on.Sources.Select(s => s.Name), Does.Contain("SoundCloud"), "without a restart");
        Assert.That(_rig.Api, Is.Not.Empty);
    }

    [Test]
    public async Task AMalformedAnswer_IsABrokenSourceInTheSettingsAfterTheSearch()
    {
        AnswerAll();
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/search/tracks", _ => Metadata.FakeWeb.JsonAnswer("{\"collection\": [ broken"));

        var error = Assert.ThrowsAsync<SourceSearchException>(() => CollectAsync("Burial Archangel"));

        Assert.That(error, Is.Not.Null);
        Assert.That((await _rig.Health.ReadAsync()).Status, Is.EqualTo(SoundCloudStatus.Broken),
            "the answer that came but could not be read is a failure, not a success of the request");
    }

    [Test]
    public async Task OneFailedKindAmongAnswers_IsTheStateOfTheSearchInTheSettings()
    {
        AnswerAll();
        _rig.Web.Status(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/search/users", HttpStatusCode.Forbidden);

        var results = new List<RawResult>();
        var error = Assert.ThrowsAsync<SourceSearchException>(async () =>
        {
            await foreach (var result in _rig.NewSearch().SearchAsync("Burial Archangel", Find("Burial Archangel"), CancellationToken.None))
                results.Add(result);
        });

        Assert.That(error!.Failure, Is.EqualTo(SourceFailure.Blocked));
        Assert.That(results, Is.Not.Empty, "the kinds that answered were given");
        Assert.That((await _rig.Health.ReadAsync()).Status, Is.EqualTo(SoundCloudStatus.Blocked),
            "the answers that came after the failure do not turn it into a success");
        Assert.That(_rig.Library.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM source_health WHERE source = 'soundcloud'")), Is.GreaterThan(0));
    }

    [Test]
    public async Task ATrackAndAnAccountWithTheSameNumber_AreBothGivenAndARepeatedTrackOnce()
    {
        // The account answer gives an account whose number is the number of a track; the Latin answer repeats a track of the first one.
        var users = System.Text.Json.Nodes.JsonNode.Parse(SoundCloudFixtures.Read("search-users.json"))!;
        users["collection"]![0]!["id"] = 693332587;
        _rig.Search("tracks", "search-tracks-cyrillic.json", q => q.Contains("Сплин", StringComparison.Ordinal))
            .Search("tracks", "search-tracks-cyrillic.json", q => q.StartsWith("Splin", StringComparison.Ordinal))
            .Search("albums", "search-tracks-empty.json").Search("playlists", "search-tracks-empty.json");
        _rig.Web.Json(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/search/users", users.ToJsonString());

        var results = await CollectAsync("Сплин Выхода нет");

        Assert.That(results.Where(r => r.Id == "693332587").Select(r => r.Kind), Is.EquivalentTo(new[] { RawKind.Track, RawKind.Artist }),
            "a track and an account are different items, whatever their numbers");
        Assert.That(results.Count(r => r.Kind == RawKind.Track), Is.EqualTo(8), "a track of both queries comes once");
        Assert.That(results.Count(r => r.Kind == RawKind.Artist), Is.EqualTo(8), "an account of both queries comes once");
    }

    [Test]
    public async Task TheAliasesTheCollectionKnows_MakeAnAccountTheArtists()
    {
        // «Выхода нет» by Сплин, uploaded by an account that bears the English name of the band.
        var tracks = System.Text.Json.Nodes.JsonNode.Parse(SoundCloudFixtures.Read("search-tracks-cyrillic.json"))!;
        tracks["collection"]![0]!["user"]!["username"] = "Splean";
        _rig.Web.Json(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/search/tracks", tracks.ToJsonString());
        _rig.Search("users", "search-tracks-empty.json").Search("albums", "search-tracks-empty.json").Search("playlists", "search-tracks-empty.json");
        await _rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO artist(id, name, name_norm, sort_name) VALUES (7001, 'Сплин', 'сплин', 'Сплин')"));
        await _rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("DELETE FROM artist_fts WHERE rowid = 7001");
            c.Execute("INSERT INTO artist_fts(rowid, name, aliases, translit, stems) VALUES (7001, 'сплин', 'Splean', 'splin', 'сплин')");
        });

        async Task<double> OfficialityAsync(SoundCloudSearch search)
        {
            await foreach (var result in search.SearchAsync("Сплин Выхода нет", Find("Сплин Выхода нет"), CancellationToken.None))
                if (result.Id == "693332587")
                    return result.Officiality;
            throw new AssertionException("The track did not come.");
        }

        var without = await OfficialityAsync(_rig.NewSearch());
        var with = await OfficialityAsync(new SoundCloudSearch(_rig.Client, _rig.Services, NullLogger<SoundCloudSearch>.Instance,
            new LibraryArtistAliases(_rig.Library.Database)));

        Assert.That(without, Is.EqualTo(SoundCloudOfficiality.Reupload));
        Assert.That(with, Is.EqualTo(SoundCloudOfficiality.ArtistAccount), "the account bears an alias of the artist of the record");
    }

    [Test]
    public async Task TheFirstSearch_ReadsTheKeyOutsideTheTimeOfTheSource()
    {
        // The page of the site and its scripts take longer than the time SoundCloud has to answer a search.
        AnswerAll();
        var slow = new SlowWeb(_rig.Web, u => u.Host is "soundcloud.com" or "a-v2.sndcdn.com", TimeSpan.FromMilliseconds(250));
        var tuning = SoundCloudRig.Fast with { SearchTime = TimeSpan.FromMilliseconds(600) };
        var search = OnlineRig.Create(_rig.Library, [_rig.NewSearch(slow, tuning)]);

        var results = await OnlineRig.RunAsync(search, "Burial Archangel");

        var soundCloud = results.Sources.Single(s => s.Name == "SoundCloud");
        Assert.That((soundCloud.Status, soundCloud.Failure), Is.EqualTo((SourceStatus.Done, (SourceFailure?)null)), "not «не ответил» on the first search");
        Assert.That(soundCloud.Found, Is.GreaterThan(0));
        Assert.That(_rig.KeyPages, Is.EqualTo(1), "the key is read once");
    }

    [Test]
    public async Task AKeyThatCannotBeRead_IsReadOnceAndTheSearchSaysWhy()
    {
        _rig.Web.Route(u => u.Host == "soundcloud.com", _ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(SoundCloudFixtures.Read("home-changed.html")) });
        var search = OnlineRig.Create(_rig.Library, [_rig.NewSearch()]);

        var results = await OnlineRig.RunAsync(search, "Burial Archangel");

        Assert.That(results.Sources.Single().Failure, Is.EqualTo(SourceFailure.SiteChanged));
        Assert.That(_rig.KeyPages, Is.EqualTo(1), "the preparation and the search share one reading of the page");
    }

    [Test]
    public void TheVariantsOfAQuery()
    {
        Assert.That(SoundCloudSearch.Variants("Burial Archangel"), Is.EqualTo(new[] { "Burial Archangel" }));
        Assert.That(SoundCloudSearch.Variants(" Ляпис Трубецкой "), Is.EqualTo(new[] { "Ляпис Трубецкой", "Lyapis Trubetskoy" }));
    }
}

/// <summary>
/// The catalog of a SoundCloud account, page by page, on the recorded answers.
/// </summary>
public sealed class SoundCloudCatalogTests
{
    private const string Account = "203406920";
    private SoundCloudRig _rig = null!;

    [SetUp]
    public async Task SetUp()
    {
        _rig = await SoundCloudRig.CreateAsync();
        _rig.Answer("/users/" + Account, "user.json").Answer("/users/" + Account + "/albums", "user-albums.json")
            .Answer("/users/" + Account + "/playlists_without_albums", "user-playlists.json");
        // The pages follow the «next_href» of the recorded answers: the second starts at 2010, the third (empty) at 2008.
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/users/" + Account + "/tracks", request =>
            Metadata.FakeWeb.JsonAnswer(SoundCloudFixtures.Read(request.RequestUri!.Query.Contains("offset=2010", StringComparison.Ordinal) ? "user-tracks-2.json"
                : request.RequestUri.Query.Contains("offset=2008", StringComparison.Ordinal) ? "user-tracks-3.json" : "user-tracks-1.json")));
    }

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    [Test]
    public async Task AnAccount_GivesItsReleasesAndTheFirstPageOfItsTracks()
    {
        var catalog = await _rig.NewCatalog().OpenAsync(Account, CancellationToken.None);

        Assert.That(catalog.Account.Username, Is.EqualTo("After The Burial"));
        Assert.That(catalog.Albums, Has.Count.EqualTo(4));
        Assert.That(catalog.Playlists, Is.Empty);
        Assert.That(catalog.Tracks.Items, Has.Count.EqualTo(50));
        Assert.That(catalog.Tracks.HasMore, Is.True);
        Assert.That(_rig.Api.Where(u => u.AbsolutePath.EndsWith("/tracks", StringComparison.Ordinal)).Select(u => u.Query), Has.All.Contain("limit=50"));
        var rows = await _rig.Journal.ReadAsync();
        Assert.That(rows.Select(r => (r.Operation, r.Provider)).Distinct(), Is.EqualTo(new[] { ((OutboundOperation?)OutboundOperation.ArtistCatalog, (OutboundProvider?)OutboundProvider.SoundCloud) }));
    }

    [Test]
    public async Task TheNextPages_ComeUntilTheLast()
    {
        var catalog = _rig.NewCatalog();
        var first = (await catalog.OpenAsync(Account, CancellationToken.None)).Tracks;

        var second = await catalog.MoreTracksAsync(first, CancellationToken.None);
        var third = await catalog.MoreTracksAsync(second, CancellationToken.None);

        Assert.That(second.Items, Has.Count.EqualTo(16));
        Assert.That(second.Items.Select(t => t.Id).Intersect(first.Items.Select(t => t.Id)), Is.Empty);
        Assert.That(third.Items, Is.Empty);
        Assert.That(third.HasMore, Is.False);
        Assert.That((await catalog.MoreTracksAsync(third, CancellationToken.None)).Items, Is.Empty);
        Assert.That(_rig.Api.Count(u => u.AbsolutePath.EndsWith("/tracks", StringComparison.Ordinal)), Is.EqualTo(3), "no request after the last page");
        Assert.That(_rig.Api.Where(u => u.Query.Contains("offset=2010", StringComparison.Ordinal)).Select(SoundCloudRig.KeyOf), Has.All.EqualTo(SoundCloudFixtures.Key),
            "the next page keeps its query and gets the key");
    }

    [Test]
    public void AGoneAccount_IsNotFound()
    {
        var error = Assert.ThrowsAsync<SoundCloudException>(() => _rig.NewCatalog().OpenAsync("1", CancellationToken.None));

        Assert.That(error!.Error, Is.EqualTo(SoundCloudError.NotFound));
    }

    [Test]
    public async Task ATrackOnlyBySubscription_IsNotAvailableInTheCompletenessOfARelease()
    {
        var snip = SoundCloudParser.Track(SoundCloudFixtures.Read("track-snip.json"));
        var free = SoundCloudParser.Track(SoundCloudFixtures.Read("track-mp3.json"));
        var release = new SoundCloudPlaylist(1, "Album", null, true, "album", 3, null, null, null, 2018,
            [free, snip, free with { Id = 9 }]);

        Assert.That(release.Tracks.Count(SoundCloudCatalog.Available), Is.EqualTo(2));
        await Task.CompletedTask;
    }

    [Test]
    public void ATrackGivenOnlyByItsId_IsNotAvailableUntilItIsRead()
    {
        var free = SoundCloudParser.Track(SoundCloudFixtures.Read("track-mp3.json"));
        var stub = free with { Id = 9, IsStub = true };
        var release = new SoundCloudPlaylist(1, "Album", null, true, "album", 2, null, null, null, 2018, [free, stub]);

        Assert.That(release.Tracks.Select(SoundCloudCatalog.Available), Is.EqualTo(new[] { true, false }));
    }

    [Test]
    public async Task TheReleasesAndPlaylistsOfManyPages_ComeWholeInOrderAndOnce()
    {
        // The same two pages for both lists; the next page of each is on its own path.
        static Func<HttpRequestMessage, HttpResponseMessage> Pages() => request => Metadata.FakeWeb.JsonAnswer(SoundCloudFixtures.Read(
            request.RequestUri!.Query.Contains("offset=2", StringComparison.Ordinal) ? "user-albums-2.json" : "user-albums-1.json")
            .Replace("/users/" + Account + "/albums?", request.RequestUri.AbsolutePath + "?", StringComparison.Ordinal));
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/users/" + Account + "/albums", Pages());
        _rig.Web.Route(u => u.Host == SoundCloudClient.ApiHost && u.AbsolutePath == "/users/" + Account + "/playlists_without_albums", Pages());

        var catalog = await _rig.NewCatalog().OpenAsync(Account, CancellationToken.None);

        long[] expected = [2030986269, 1589118721, 1387139281, 757837767];
        Assert.That(catalog.Albums.Select(a => a.Id), Is.EqualTo(expected), "the second page follows the first; the release both give comes once");
        Assert.That(catalog.Playlists.Select(a => a.Id), Is.EqualTo(expected));
        Assert.That(_rig.Api.Count(u => u.AbsolutePath.EndsWith("/albums", StringComparison.Ordinal)), Is.EqualTo(2));
        Assert.That(_rig.Api.Count(u => u.AbsolutePath.EndsWith("/playlists_without_albums", StringComparison.Ordinal)), Is.EqualTo(2));
    }
}
