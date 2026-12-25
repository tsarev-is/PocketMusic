using System.Net;
using System.Xml;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Podcasts;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Metadata;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

public sealed class PodcastDataTests
{
    [TestCase("giantbomb-podcast", 10475)]
    [TestCase("item-itunes-episodeType", 114)]
    [TestCase("itunes-category", 4190)]
    [TestCase("itunes-keywords-array", 309)]
    [TestCase("itunes-keywords-astext", 2744)]
    public void RecordedFeeds(string file, int seconds)
    {
        var feed = FeedParser.Parse(Fixture(file + ".rss"));
        Assert.That(feed.Title, Is.Not.Empty);
        Assert.That(feed.Items.Single().Duration, Is.EqualTo(seconds * 1000L));
        Assert.That(feed.Items[0].Published, Is.Positive);
    }

    [Test]
    public void XmlLimitsAndNewestTwoThousand()
    {
        Assert.Throws<XmlException>(() => FeedParser.Parse(Fixture("rejected.rss")));
        Assert.Throws<XmlException>(() => Opml.Read(Fixture("rejected.rss")));
        Assert.Throws<InvalidDataException>(() => FeedParser.Parse(Fixture("video.rss")));
        Assert.Throws<InvalidDataException>(() => FeedParser.Parse(new byte[FeedParser.Limit + 1]));
        var feed = FeedParser.Parse(Feed(2005, true));
        Assert.That(feed.Image!.Host, Is.EqualTo("cover.example"));
        Assert.That(feed.Items, Has.Count.EqualTo(2000));
        Assert.That(feed.Items[0], Is.EqualTo(feed.Items[0] with { Season = 2, Number = 2004, Explicit = true }));
        Assert.That(feed.Items.Last().Number, Is.EqualTo(5));
    }

    [TestCase("<p>One &amp; two</p>\n<p>See <a href=\"https://show.example/?a=1&amp;b=2\">the\n site</a>.<br/>Three</p>", "One & two\nSee the site.\nThree")]
    [TestCase("First line\nSecond line, 1 < 2 and 3 > 2", "First line\nSecond line, 1 < 2 and 3 > 2")]
    [TestCase("<strong>Rock &#39;n&#39; roll</strong><!-- x -->&nbsp;", "Rock 'n' roll")]
    public void ADescriptionInHtmlIsShownAsPlainText(string text, string plain) =>
        Assert.That(FeedParser.PlainText(text), Is.EqualTo(plain));

    [TestCase(true)]
    [TestCase(false)]
    public async Task BackupRestoresSubscriptionsAndOnlyEncryptedProgress(bool history)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        var store = new PodcastStore(library.Writer, library.Time, library.Root);
        await store.SaveAsync(null, new(Link), new(Link), FeedParser.Parse(Feed()), "tag", "date", default);
        var item = (await store.EpisodesAsync()).Single();
        await store.ProgressAsync(item, 60000, true);
        await fixture.Service.RunNowAsync();
        var rig = RestoreRig.For(fixture);
        var build = await rig.Builder.BuildAsync(rig.Latest(), history ? "correct horse" : null, history);
        Assert.That(build.HistoryRestored, Is.EqualTo(history));
        Assert.That(BackupFixture.Text(rig.RestoreDb, "SELECT feed_url FROM podcast"), Is.EqualTo(Link));
        Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM podcast WHERE etag IS NULL AND refreshed_at=0"), Is.EqualTo(1));
        Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM podcast_episode"), Is.Zero);
        Assert.That(BackupFixture.Count(rig.RestoreDb, "SELECT count(*) FROM podcast_progress WHERE position_ms=60000 AND played"), Is.EqualTo(history ? 1 : 0));
        Assert.That(TableClasses.Classify("podcast_download"), Is.EqualTo(TableClass.Excluded));
        Assert.That(TableClasses.Classify("podcast_progress"), Is.EqualTo(TableClass.Private));
        Assert.That(TableClasses.Classify("podcast"), Is.EqualTo(TableClass.Open));
        Assert.That(TableClasses.Classify("podcast_episode"), Is.EqualTo(TableClass.Excluded));
    }

    [Test]
    public async Task MigrationAndRestoredEpisodeIdentity()
    {
        await using var rig = await CreateAsync();
        Assert.That(rig.Library.Read(MigrationRunner.GetVersion), Is.EqualTo(new MigrationRunner().LatestVersion));
        Assert.That(rig.Library.Read(TableClasses.FindUnclassified), Is.Empty);
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Store.ProgressAsync(item, 12345, false);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM podcast_episode"));
        await rig.Refresh.RefreshAsync(true);
        Assert.That((await rig.Store.EpisodesAsync()).Single().Position, Is.EqualTo(12345));
    }

    [TestCase(HttpStatusCode.MovedPermanently, "new.example")]
    [TestCase(HttpStatusCode.Found, "show.example")]
    public async Task ConditionalGetAndRedirect(HttpStatusCode status, string host)
    {
        await using var rig = await CreateAsync();
        rig.Http.Handler = (r, _) =>
        {
            if (r.RequestUri!.Host == "show.example")
                return Task.FromResult(new HttpResponseMessage(status) { Headers = { Location = new("https://new.example/rss") } });
            var value = Reply(Feed());
            value.Headers.ETag = new("\"version\"");
            value.Content.Headers.LastModified = TempLibrary.Start;
            return Task.FromResult(value);
        };
        await rig.Refresh.SubscribeAsync(Link);
        Assert.That((await rig.Store.ShowsAsync()).Single().Feed.Host, Is.EqualTo(host));
        Assert.That(await rig.Journal.ReadAsync(), Has.Count.EqualTo(1));
        rig.Http.Handler = (r, _) =>
        {
            Assert.That(r.Headers.IfNoneMatch.Single().Tag, Is.EqualTo("\"version\""));
            Assert.That(r.Headers.IfModifiedSince, Is.EqualTo(TempLibrary.Start));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        };
        await rig.Refresh.RefreshAsync(true);
        Assert.That((await rig.Store.EpisodesAsync()).Single().Title, Is.EqualTo("Эпизод 0"));
        Assert.That((await rig.Journal.ReadAsync()).First().Ok, Is.True);
    }

    [Test]
    public async Task HourlyOrGestureAndThreeMissingResponses()
    {
        await using var rig = await CreateAsync();
        rig.Http.Handler = (_, _) => Task.FromResult(Reply("<html/>"u8.ToArray()));
        Assert.ThrowsAsync<InvalidDataException>(() => rig.Refresh.SubscribeAsync(Link));
        Assert.That(await rig.Store.ShowsAsync(), Is.Empty);
        rig.Http.Handler = null;
        rig.Http.Cover = true;
        await rig.Refresh.SubscribeAsync(Link);
        Assert.That((await rig.Journal.ReadAsync()).Count(e => e.Ok), Is.EqualTo(1));
        Assert.That(File.Exists(rig.Store.Cover((await rig.Store.ShowsAsync()).Single().Id)));
        rig.Http.Calls.Clear();
        rig.Library.Time.Advance(TimeSpan.FromHours(1));
        await rig.Refresh.RefreshAsync(false);
        Assert.That(rig.Http.Calls, Is.Empty);
        rig.Http.Items = 2;
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        await rig.Refresh.RefreshAsync(false);
        Assert.That((await rig.Store.EpisodesAsync()).Select(e => e.Title), Is.EqualTo(new[] { "Эпизод 1", "Эпизод 0" }));
        rig.Http.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Gone));
        for (var i = 1; i <= 3; i++)
            Assert.That(await rig.Refresh.RefreshAsync(true), Is.False);
        var show = (await rig.Store.ShowsAsync()).Single();
        Assert.That(show.Failures, Is.EqualTo(3));
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(2));
        await rig.Store.RemoveAsync(show.Id);
        Assert.That(await rig.Store.ShowsAsync(), Is.Empty);
    }

    [Test]
    public async Task AtMostFourFeedsWithTwentySecondDeadline()
    {
        await using var rig = await CreateAsync();
        foreach (var row in Opml.Read(Fixture("list.opml")).Take(5))
            await rig.Refresh.SubscribeAsync(row.Feed.AbsoluteUri);
        rig.Http.Calls.Clear();
        var four = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            if (rig.Http.Calls.Count > 4)
                return Reply(Feed());
            if (rig.Http.Calls.Count == 4)
                four.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Reply(Feed());
        };
        var task = rig.Refresh.RefreshAsync(true);
        await four.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Library.Time.Advance(TimeSpan.FromSeconds(19));
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(4));
        rig.Library.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await task.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(5));
    }

    [Test]
    public async Task NoAutomaticSearchAndAtMostThreeNewestPerShowPerNight()
    {
        await using var rig = await CreateAsync(search: true);
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Store.AutomaticAsync((await rig.Store.ShowsAsync()).Single().Id, true);
        rig.Http.Calls.Clear();
        rig.Http.Items = 6;
        var music = new Music();
        rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        rig.Library.Time.Advance(TimeSpan.FromHours(14));
        await rig.Refresh.NightAsync(music, () => true, default);
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        await rig.Refresh.NightAsync(music, () => false, default);
        Assert.That(rig.Http.Calls, Is.Empty);
        await rig.Refresh.NightAsync(music, () => true, default);
        rig.Http.Items = 8;
        await rig.Refresh.NightAsync(music, () => true, default);
        Assert.That(rig.Http.Calls.Select(u => u.AbsolutePath), Is.EqualTo(new[] { "/feed", "/5", "/4", "/3" }));
        Assert.That((await rig.Store.EpisodesAsync()).Count(e => e.Downloaded), Is.EqualTo(3));
        rig.Http.Calls.Clear();
        rig.Library.Time.Advance(TimeSpan.FromHours(3));
        await rig.Refresh.NightAsync(music, () => true, default);
        Assert.That(rig.Http.Calls, Is.Empty);
    }

    [Test]
    public async Task ANightThatWasInterruptedGoesOnWithTheFeedsItHasNotComeTo()
    {
        await using var rig = await CreateAsync();
        foreach (var name in new[] { "first", "second" })
            await rig.Refresh.SubscribeAsync($"https://{name}.example/feed");
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var now = rig.Library.Time.GetLocalNow();
        rig.Library.Time.Advance(now.Date.AddDays(1).AddHours(3) - now.DateTime);
        rig.Http.Calls.Clear();
        var firstIsHere = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (request, token) =>
        {
            if (request.RequestUri!.Host == "second.example")
                await Task.Delay(Timeout.Infinite, token);
            firstIsHere.TrySetResult();
            return Reply(Feed());
        };
        using var stop = new CancellationTokenSource();
        var since = rig.Store.Now;

        var night = rig.Refresh.NightAsync(new Music(), () => true, stop.Token);
        await firstIsHere.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 500 && (await rig.Store.ShowsAsync()).All(s => s.Refreshed < since); i++)
            await Task.Delay(10);
        stop.Cancel();
        try { await night.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }

        rig.Http.Calls.Clear();
        rig.Http.Handler = null;
        rig.Library.Time.Advance(TimeSpan.FromMinutes(10));
        await rig.Refresh.NightAsync(new Music(), () => true, default);
        Assert.That(rig.Http.Calls.Select(u => u.Host), Is.EqualTo(new[] { "second.example" }));

        rig.Http.Calls.Clear();
        rig.Library.Time.Advance(TimeSpan.FromDays(1));
        await rig.Refresh.NightAsync(new Music(), () => true, default);
        Assert.That(rig.Http.Calls.Select(u => u.Host), Is.EquivalentTo(new[] { "first.example", "second.example" }), "the next night asks all of them");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task APassThatMeetsTheEndOfItsConditionsGoesOnTheSameNight(bool atAnEpisode)
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Store.AutomaticAsync((await rig.Store.ShowsAsync()).Single().Id, true);
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var now = rig.Library.Time.GetLocalNow();
        rig.Library.Time.Advance(now.Date.AddDays(1).AddHours(3) - now.DateTime);
        rig.Http.Items = 3;
        var allows = true;
        rig.Http.Handler = (request, _) =>
        {
            // The power goes before anybody is told, and no token is cancelled.
            if (atAnEpisode == (request.RequestUri!.Host == "audio.example"))
                allows = false;
            return Task.FromResult(request.RequestUri.Host == "audio.example" ? Reply("abcdef"u8.ToArray(), "audio/mpeg") : Reply(Feed(3)));
        };

        Assert.That(await rig.Refresh.NightAsync(new Music(), () => allows, default), Is.True);
        Assert.That((await rig.Store.EpisodesAsync()).Count(e => e.Downloaded), Is.LessThan(2));
        Assert.That(await rig.Refresh.NightAsync(new Music(), () => allows, default), Is.True, "still away");

        allows = true;
        rig.Http.Handler = null;
        Assert.That(await rig.Refresh.NightAsync(new Music(), () => allows, default), Is.False);
        Assert.That((await rig.Store.EpisodesAsync()).Count(e => e.Downloaded), Is.GreaterThanOrEqualTo(2));

        rig.Library.Time.Advance(TimeSpan.FromHours(3));
        Assert.That(await rig.Refresh.NightAsync(new Music(), () => false, default), Is.False, "the night is over: the next one begins anew");
    }

    [TestCase(1, 0, false, 60)]
    [TestCase(2, 0, false, 0)]
    [TestCase(4, 59, false, 0)]
    [TestCase(5, 0, false, 21 * 60)]
    [TestCase(14, 0, false, 12 * 60)]
    [TestCase(3, 0, true, 23 * 60)]
    public void TheWaitForTheNight(int hour, int minute, bool completed, int minutes) =>
        Assert.That(PodcastRefresh.UntilNight(new DateTime(2026, 3, 2, hour, minute, 0), completed), Is.EqualTo(TimeSpan.FromMinutes(minutes)));

    [Test]
    public async Task FeedConsentIsCheckedAgainAfterAnInterruptedRefresh()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Reply([]);
        };
        var refresh = rig.Refresh.RefreshAsync(true);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Services.Podcasts.SetAsync(false);
        Assert.That(await refresh.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That(await rig.Refresh.RefreshAsync(true), Is.False);
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(2));
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task LateResponseDoesNotRestoreARemovedSubscription()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var show = (await rig.Store.ShowsAsync()).Single();
        rig.Http.Handler = async (_, _) =>
        {
            await rig.Store.RemoveAsync(show.Id);
            return Reply(Feed());
        };
        Assert.That(await rig.Refresh.RefreshAsync(true), Is.False);
        Assert.That(await rig.Store.ShowsAsync(), Is.Empty);
        Assert.That(await rig.Store.EpisodesAsync(), Is.Empty);
    }

    [Test]
    public async Task StartingMusicCancelsTheNightRequest()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        rig.Library.Time.Advance(TimeSpan.FromHours(15));
        var music = new Music();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (_, token) =>
        {
            sent.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Reply(Feed());
        };
        var task = rig.Refresh.NightAsync(music, () => true, default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        music.Play();
        await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(rig.Http.Calls.All(u => u.Host == "show.example"));
    }

    [Test]
    public void ReadsWindows1251WithoutLoadingOtherParsers()
    {
        var feed = FeedParser.Parse(Fixture("windows1251.rss"));
        Assert.That((feed.Title, feed.Items.Single().Title), Is.EqualTo(("Космос", "Звёзды")));
    }

    [Test]
    public async Task ReopenAfterFailedRefreshRetriesImmediately()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var before = (await rig.Store.ShowsAsync()).Single();
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        rig.Http.Handler = (_, _) => throw new HttpRequestException();
        Assert.That(await rig.Refresh.RefreshAsync(false), Is.False);
        var failed = (await rig.Store.ShowsAsync()).Single();
        Assert.That(failed.Refreshed, Is.EqualTo(before.Refreshed));
        Assert.That(failed.LastFailed, Is.True);
        rig.Http.Handler = null;
        rig.Http.Items = 2;
        Assert.That(await rig.Refresh.RefreshAsync(false), Is.True);
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(2));
        Assert.That((await rig.Store.ShowsAsync()).Single().LastFailed, Is.False);
    }

    [Test]
    public async Task PermanentRedirectToAnotherSubscriptionKeepsBothAndTheirProgress()
    {
        await using var rig = await CreateAsync();
        const string second = "https://new.example/feed";
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Refresh.SubscribeAsync(second);
        var before = await rig.Store.EpisodesAsync();
        foreach (var item in before)
            await rig.Store.ProgressAsync(item, item.PodcastId * 1000, false);
        rig.Http.Handler = (r, _) => Task.FromResult(r.RequestUri!.AbsoluteUri == Link
            ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new(second) } }
            : Reply(Feed()));
        Assert.That(await rig.Refresh.RefreshAsync(true), Is.True);
        Assert.That((await rig.Store.ShowsAsync()).Select(s => s.Feed.AbsoluteUri), Is.EquivalentTo(new[] { Link, second }));
        Assert.That((await rig.Store.EpisodesAsync()).All(e => e.Position == e.PodcastId * 1000));
    }

    [Test]
    public async Task FailedNewCoverLeavesOldBytesAndRetriesEvenOnNotModified()
    {
        await using var rig = await CreateAsync();
        rig.Http.Cover = true;
        await rig.Refresh.SubscribeAsync(Link);
        var first = (await rig.Store.ShowsAsync()).Single();
        var changed = System.Text.Encoding.UTF8.GetString(Feed(cover: true)).Replace("cover.example/art", "cover.example/new");
        rig.Http.Handler = (r, _) => Task.FromResult(r.RequestUri!.Host == "cover.example"
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Reply(System.Text.Encoding.UTF8.GetBytes(changed)));
        await rig.Refresh.RefreshAsync(true);
        var pending = (await rig.Store.ShowsAsync()).Single();
        Assert.That(pending.LoadedImage, Is.EqualTo(first.Image));
        Assert.That(File.ReadAllBytes(rig.Store.Cover(first.Id)), Is.EqualTo(Picture));
        var second = CoverFixtures.Image(20);
        rig.Http.Handler = (r, _) => Task.FromResult(r.RequestUri!.Host == "cover.example"
            ? Reply(second, "image/png") : new HttpResponseMessage(HttpStatusCode.NotModified));
        await rig.Refresh.RefreshAsync(true);
        Assert.That(File.ReadAllBytes(rig.Store.Cover(first.Id)), Is.EqualTo(second));
        Assert.That((await rig.Store.ShowsAsync()).Single().LoadedImage, Is.EqualTo("https://cover.example/new"));
    }

    private static readonly byte[] Photo = CoverFixtures.Image(64);

    private static IEnumerable<TestCaseData> NotPictures()
    {
        yield return new TestCaseData("<html>Wi-Fi</html>"u8.ToArray(), "text/html").SetArgDisplayNames("page");
        yield return new TestCaseData("<html>Wi-Fi</html>"u8.ToArray(), "image/png").SetArgDisplayNames("page called a picture");
        yield return new TestCaseData("{\"error\":1}"u8.ToArray(), "application/json").SetArgDisplayNames("error");
        yield return new TestCaseData(Array.Empty<byte>(), "image/png").SetArgDisplayNames("nothing");
        yield return new TestCaseData(Picture[..^20], "image/png").SetArgDisplayNames("part of a PNG");
        yield return new TestCaseData(Damaged(), "image/png").SetArgDisplayNames("damaged PNG");
        yield return new TestCaseData(Photo[..(Photo.Length / 2)], "image/jpeg").SetArgDisplayNames("part of a JPEG");
    }

    // The header and the end are those of a picture, the pixels between them are lost.
    private static byte[] Damaged()
    {
        var bytes = CoverFixtures.Image(64, format: SkiaSharp.SKEncodedImageFormat.Png);
        bytes.AsSpan(bytes.Length / 3, bytes.Length / 3).Fill(0xAA);
        return bytes;
    }

    [TestCaseSource(nameof(NotPictures))]
    public async Task AnAnswerThatIsNoPictureIsNotKeptAsTheCover(byte[] bytes, string type)
    {
        await using var rig = await CreateAsync();
        rig.Http.Handler = (r, _) => Task.FromResult(r.RequestUri!.Host == "cover.example" ? Reply(bytes, type) : Reply(Feed(cover: true)));
        await rig.Refresh.SubscribeAsync(Link);
        var show = (await rig.Store.ShowsAsync()).Single();
        Assert.That(File.Exists(rig.Store.Cover(show.Id)), Is.False);

        rig.Http.Handler = null;
        rig.Http.Cover = true;
        await rig.Refresh.RefreshAsync(true);
        Assert.That(File.ReadAllBytes(rig.Store.Cover(show.Id)), Is.EqualTo(Picture));
    }

    [Test]
    public async Task ARefreshWritesOnlyTheEpisodesThatChanged()
    {
        await using var rig = await CreateAsync();
        rig.Http.Items = 50;
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("""
            CREATE TABLE written(id);
            CREATE TRIGGER count_written AFTER UPDATE ON podcast_episode BEGIN INSERT INTO written VALUES(new.id); END;
            """));
        rig.Http.Handler = (_, _) => Task.FromResult(Reply(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Encoding.UTF8.GetString(Feed(51)).Replace(">Эпизод 7<", ">Новое имя<"))));

        await rig.Refresh.RefreshAsync(true);

        Assert.That(await rig.Library.Writer.Database.ReadAsync(c => c.Scalar<long>("SELECT count(*) FROM written")), Is.EqualTo(1));
        var titles = (await rig.Store.EpisodesAsync()).Select(e => e.Title).ToList();
        Assert.That(titles, Has.Count.EqualTo(51).And.Contain("Новое имя"));
    }

    [TestCase("Mon, 04 Sep 2023 10:00:00 +0000")]
    [TestCase("Tue, 04 Sep 2023 10:00:00 +0000")]
    [TestCase("Mond, 4 Sept 2023 10:00:00 UTC")]
    [TestCase("Monday, 04 Sep 2023 10:00:00 GMT")]
    [TestCase("September 4, 2023 10:00:00")]
    [TestCase("4 Sep 2023 06:00 EDT")]
    [TestCase("2023-09-04T10:00:00Z")]
    public void AnUnusualDateIsStillADate(string date)
    {
        var feed = System.Text.RegularExpressions.Regex.Replace(System.Text.Encoding.UTF8.GetString(Feed()), "<pubDate>.*?</pubDate>", $"<pubDate>{date}</pubDate>");
        Assert.That(DateTimeOffset.FromUnixTimeMilliseconds(FeedParser.Parse(System.Text.Encoding.UTF8.GetBytes(feed)).Items.Single().Published),
            Is.EqualTo(new DateTimeOffset(2023, 9, 4, 10, 0, 0, TimeSpan.Zero)));
    }

    [Test]
    public void TheAuthorIsNamedBeforeTheAddressOfTheEditor()
    {
        var feed = System.Text.Encoding.UTF8.GetString(Feed());
        var named = feed.Replace("</itunes:author>", "</itunes:author><managingEditor>mail@show.example</managingEditor>");
        var bare = feed.Replace("<itunes:author>Звёзды</itunes:author>", "<managingEditor>mail@show.example</managingEditor>");
        Assert.That(FeedParser.Parse(System.Text.Encoding.UTF8.GetBytes(named)).Author, Is.EqualTo("Звёзды"));
        Assert.That(FeedParser.Parse(System.Text.Encoding.UTF8.GetBytes(bare)).Author, Is.EqualTo("mail@show.example"));
    }

    [Test]
    public async Task DaytimeItemsSurviveInterruptedNightAndOneFailureDoesNotLoseTheBatch()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        await rig.Store.AutomaticAsync((await rig.Store.ShowsAsync()).Single().Id, true);
        rig.Http.Items = 5;
        await rig.Refresh.RefreshAsync(true);
        await rig.Services.PodcastNightRefresh.SetAsync(true);
        rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        rig.Library.Time.Advance(TimeSpan.FromHours(14));
        var music = new Music();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (request, token) =>
        {
            if (request.RequestUri!.Host == "show.example")
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            downloading.TrySetResult();
            await Task.Delay(-1, token);
            return Reply([]);
        };
        var first = rig.Refresh.NightAsync(music, () => true, default);
        await downloading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await rig.Refresh.RefreshAsync(true).WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
        music.Play();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await rig.Downloads.SizeAsync(), Is.Zero);
        rig.Http.Handler = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/feed" => new HttpResponseMessage(HttpStatusCode.NotModified),
            "/3" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => Reply([1, 2], "audio/mpeg"),
        });
        await rig.Refresh.NightAsync(new Music(), () => true, default);
        Assert.That((await rig.Store.EpisodesAsync()).Where(e => e.Downloaded).Select(e => e.Audio.AbsolutePath),
            Is.EqualTo(new[] { "/4", "/2", "/1" }));
        rig.Http.Handler = null;
        rig.Library.Time.Advance(TimeSpan.FromDays(1));
        await rig.Refresh.NightAsync(new Music(), () => true, default);
        Assert.That((await rig.Store.EpisodesAsync()).Count(e => e.Downloaded), Is.EqualTo(4));
    }
}
