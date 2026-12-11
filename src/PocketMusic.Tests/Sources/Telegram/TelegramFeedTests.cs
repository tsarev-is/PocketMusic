using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Telegram;

namespace PocketMusic.Tests.Sources.Telegram;

public sealed class TelegramFeedTests
{
    private static readonly TelegramChannel Channel = TelegramFixture.Channel();

    [TestCase("audio/mpeg", "song.mp3", true, TelegramItemKind.Audio, "mp3")]
    [TestCase("application/octet-stream", "Album - 01.flac", false, TelegramItemKind.Audio, "flac")]
    [TestCase("audio/mp4", null, false, TelegramItemKind.Audio, "m4a")]
    [TestCase("audio/ogg", "track.opus", false, TelegramItemKind.Audio, "opus")]
    [TestCase("audio/webm", "track.webm", false, TelegramItemKind.Audio, "webm")]
    [TestCase("audio/x-wav", "track.wav", false, TelegramItemKind.Unsupported, "wav")]
    [TestCase("application/octet-stream", "Album.rar", false, TelegramItemKind.Unsupported, "rar")]
    [TestCase("application/x-7z-compressed", null, false, TelegramItemKind.Unsupported, "7z")]
    [TestCase("application/zip", "Album (2003).zip", false, TelegramItemKind.Archive, "zip")]
    [TestCase("audio/x-ms-wma", null, true, TelegramItemKind.Unsupported, "wma")]
    public void AudioAndDocumentsAreSortedByTypeAndExtension(string mime, string? name, bool attribute, TelegramItemKind kind, string extension)
    {
        var audio = TelegramFixture.Audio(Channel, 1, mime: mime, fileName: name, audioAttribute: attribute);
        Assert.That(TelegramFormats.Classify(audio), Is.EqualTo((kind, extension)));
    }

    [TestCase("application/pdf", "notes.pdf")]
    [TestCase("image/jpeg", "cover.jpg")]
    [TestCase("video/mp4", "clip.mp4")]
    public void FilesThatAreNotMusicAreNotInTheFeed(string mime, string name)
    {
        Assert.That(TelegramFormats.Classify(TelegramFixture.Audio(Channel, 1, mime: mime, fileName: name, audioAttribute: false)), Is.Null);
        Assert.That(TelegramFormats.Classify(TelegramFixture.Audio(Channel, 2, mime: "audio/ogg", fileName: null, voice: true)), Is.Null);
    }

    [Test]
    public void TagsComeFromTheAudioAttributeAndTheBitrateIsAnEstimate()
    {
        var track = TelegramFormats.Parse(TelegramFixture.Audio(Channel, 1, size: 9_600_000, seconds: 240))!;
        Assert.That(track.Artist, Is.EqualTo("Кино"));
        Assert.That(track.Title, Is.EqualTo("Кукушка"));
        Assert.That(track.DurationMs, Is.EqualTo(240_000));
        Assert.That(track.TagsRecognized, Is.True);
        Assert.That(track.BitrateKbps, Is.EqualTo(320));
        Assert.That(track.Quality, Is.EqualTo("MP3 ≈320"));

        var raw = TelegramResults.Raw(TelegramFixture.Audio(Channel, 1), track);
        Assert.That(raw.Source, Is.EqualTo(SourceIds.Telegram));
        Assert.That(raw.Id, Is.EqualTo("c100/1"));
        Assert.That(raw.Officiality, Is.EqualTo(0.5));
        Assert.That(raw.Format, Is.EqualTo(new AudioFormat("mp3", 320)));
        // No preview (the source has none), but the copy is downloadable from the results.
        Assert.That(PocketMusic.Search.NetworkSearchActions.CanDownload(Core.Search.Online.ResultNormalizer.Normalize(raw)), Is.True);
        var request = Core.Search.Online.NetworkDownloads.Track(Core.Search.Online.ResultNormalizer.Normalize(raw));
        Assert.That((request.Item.Source, request.Item.SourceId, request.Item.Url, request.Item.ExpectedSize),
            Is.EqualTo((SourceIds.Telegram, "c100/1", "telegram:c100:7100/1", 9_600_000L)));
        Assert.That(request.Item.Link?.Account, Is.EqualTo(Channel.Title));
        Assert.That(TelegramReference.Read(raw.Url), Is.EqualTo((Channel.Peer, 1)));
    }

    [Test]
    public void WithoutAnAudioAttributeTheFileNameGivesTheArtistAndTitle()
    {
        var audio = TelegramFixture.Audio(Channel, 3, performer: null, title: null, seconds: null, mime: "audio/mpeg",
            fileName: "Аквариум - Город золотой.mp3", audioAttribute: false);
        var track = TelegramFormats.Parse(audio)!;
        Assert.That(track.Artist, Is.EqualTo("Аквариум"));
        Assert.That(track.Title, Is.EqualTo("Город золотой"));
        Assert.That(track.TagsRecognized, Is.False);
        Assert.That(track.BitrateKbps, Is.Null);
        Assert.That(TelegramResults.Raw(audio, track).Officiality, Is.EqualTo(0.2));
    }

    [Test]
    public async Task TheFeedAsksOnlyForNewerMessagesAndKeepsTheNewestFiveHundred()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var newest = 600;
        fixture.Wire.Search = (channel, _, filter, minId, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(filter == TelegramFilter.Music
            ? Enumerable.Range(minId + 1, newest - minId).Reverse().Select(id => TelegramFixture.Audio(channel, id)).ToList()
            : [TelegramFixture.Audio(channel, 10_000, mime: "application/pdf", fileName: "notes.pdf", audioAttribute: false)]);
        var feed = fixture.Feed;

        // Pages of 100 go down from the newest message to the window of 500; older messages are not asked for.
        Assert.That(await feed.RefreshAsync(Channel, CancellationToken.None), Is.EqualTo(TelegramFeed.Limit));
        Assert.That(fixture.Wire.Calls.Where(call => call.Contains(":Music:", StringComparison.Ordinal)), Is.EqualTo(new[]
        {
            "search:100:Music:0", "search:100:Music:0:501", "search:100:Music:0:401", "search:100:Music:0:301", "search:100:Music:0:201",
        }));
        var items = await feed.ItemsAsync(Channel.Id, 0, CancellationToken.None);
        Assert.That(items, Has.Count.EqualTo(TelegramFeed.Limit));
        Assert.That(items.Select(item => item.Audio.MessageId), Is.EqualTo(Enumerable.Range(101, 500).Reverse()));
        Assert.That(items.All(item => item.New), Is.True);

        newest = 603;
        fixture.Wire.Calls.Clear();
        Assert.That(await feed.RefreshAsync(Channel, CancellationToken.None), Is.EqualTo(3));
        Assert.That(fixture.Wire.Calls, Is.EqualTo(new[] { "search:100:Music:600", "search:100:Document:600" }));

        // The messages of the previous visit are no longer «новое».
        await feed.MarkSeenAsync(Channel.Id, 600);
        var state = await feed.StateAsync(Channel.Id);
        var marked = await feed.ItemsAsync(Channel.Id, state.SeenId, CancellationToken.None);
        Assert.That(marked.Where(item => item.New).Select(item => item.Audio.MessageId), Is.EqualTo(new[] { 603, 602, 601 }));
        Assert.That(state.RefreshedAt, Is.EqualTo(Library.TempLibrary.Start));

        // More than a page since the previous refresh: every new message comes, page by page down to the newest known one, and only
        // then the newest known message moves.
        newest = 853;
        fixture.Wire.Calls.Clear();
        Assert.That(await feed.RefreshAsync(Channel, CancellationToken.None), Is.EqualTo(250));
        Assert.That(fixture.Wire.Calls, Is.EqualTo(new[]
        {
            "search:100:Music:603", "search:100:Music:603:754", "search:100:Music:603:654", "search:100:Document:603",
        }));
        Assert.That((await feed.StateAsync(Channel.Id)).NewestId, Is.EqualTo(853));
        Assert.That((await feed.ItemsAsync(Channel.Id, 0, CancellationToken.None)).Select(item => item.Audio.MessageId),
            Is.EqualTo(Enumerable.Range(354, 500).Reverse()));
    }

    [Test]
    public async Task AFeedThatStopsHalfwayKeepsItsCursorSoTheNextRefreshAsksTheWholeRangeAgain()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var fail = false;
        fixture.Wire.Search = (channel, _, filter, minId, _) =>
        {
            if (fail && filter == TelegramFilter.Document)
                throw new TelegramException(TelegramProblem.Unreachable, "timeout");
            return Task.FromResult<IReadOnlyList<TelegramAudio>>(filter == TelegramFilter.Music
                ? Enumerable.Range(minId + 1, 250 - minId).Select(id => TelegramFixture.Audio(channel, id)).ToList() : []);
        };
        fail = true;
        Assert.ThrowsAsync<TelegramException>(() => fixture.Feed.RefreshAsync(Channel, CancellationToken.None));
        Assert.That((await fixture.Feed.StateAsync(Channel.Id)).NewestId, Is.Zero, "the cursor moves only after the whole range");
        Assert.That(await fixture.Feed.ItemsAsync(Channel.Id, 0, CancellationToken.None), Is.Empty);

        fail = false;
        Assert.That(await fixture.Feed.RefreshAsync(Channel, CancellationToken.None), Is.EqualTo(250));
        Assert.That((await fixture.Feed.StateAsync(Channel.Id)).NewestId, Is.EqualTo(250));
    }

    [Test]
    public async Task ARefreshTellsTheScreensOfTheChannelThatItsFeedChanged()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var changed = new List<long>();
        fixture.Session.FeedChanged += (_, id) => changed.Add(id);
        await fixture.Feed.RefreshAsync(Channel, CancellationToken.None);
        Assert.That(changed, Is.EqualTo(new[] { Channel.Id }));
    }

    [Test]
    public async Task UnsupportedFilesAreListedWithoutDownloadAndArchivesCanBeDownloaded()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Search = (channel, _, filter, _, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(filter == TelegramFilter.Music
            ? [TelegramFixture.Audio(channel, 1)]
            : [TelegramFixture.Audio(channel, 2, mime: "application/x-rar-compressed", fileName: "album.rar", audioAttribute: false),
                TelegramFixture.Audio(channel, 3, mime: "application/zip", fileName: "album.zip", audioAttribute: false)]);
        await fixture.Feed.RefreshAsync(Channel, CancellationToken.None);

        var items = await fixture.Feed.ItemsAsync(Channel.Id, 0, CancellationToken.None);
        Assert.That(items.Select(item => (item.Audio.MessageId, item.Track.Kind, item.CanDownload)), Is.EqualTo(new[]
        {
            (3, TelegramItemKind.Archive, true), (2, TelegramItemKind.Unsupported, false), (1, TelegramItemKind.Audio, true),
        }));
    }

    [Test]
    public async Task ASearchInAChannelReturnsItsAudioAsTheFeedDoes()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        string? asked = null;
        fixture.Wire.Search = (channel, query, filter, _, _) =>
        {
            asked = query;
            return Task.FromResult<IReadOnlyList<TelegramAudio>>(filter == TelegramFilter.Music && query == "кукушка" ? [TelegramFixture.Audio(channel, 7)] : []);
        };

        var found = await fixture.Feed.SearchAsync(Channel, " кукушка ", CancellationToken.None);
        Assert.That(found.Single().Track.Title, Is.EqualTo("Кукушка"));
        Assert.That(asked, Is.EqualTo("кукушка"));
        Assert.That(await fixture.Feed.SearchAsync(Channel, "нет такого", CancellationToken.None), Is.Empty);
        Assert.That((await fixture.Journal.ReadAsync()).Count(entry => entry.Operation == OutboundOperation.TelegramSearch), Is.EqualTo(2));
    }

    [Test]
    public async Task TheBackgroundRefreshRunsAtMostEverySixHoursForTheSelectedChannelsWithOneJournalRow()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        var feed = fixture.Feed;
        await fixture.Session.Ready;
        Assert.That(await feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.NotDue), "signed out");

        await fixture.SignInAsync();
        Assert.That(await feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.NotDue), "no channels");

        var second = TelegramFixture.Channel(200, "Второй");
        await fixture.SelectAsync(Channel, second);
        fixture.Wire.Search = (channel, _, filter, minId, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(
            filter == TelegramFilter.Music ? [TelegramFixture.Audio(channel, minId + 1)] : []);
        fixture.Wire.Calls.Clear();
        Assert.That(await feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.Done));
        Assert.That(fixture.Wire.Calls.Where(call => call.StartsWith("search", StringComparison.Ordinal)), Is.EqualTo(new[]
        {
            "search:100:Music:0", "search:100:Document:0", "search:200:Music:0", "search:200:Document:0",
        }));
        Assert.That((await fixture.Journal.ReadAsync()).Count(entry => entry.Operation == OutboundOperation.TelegramFeed), Is.EqualTo(1));
        Assert.That((await feed.ItemsAsync(Channel.Id, (await feed.StateAsync(Channel.Id)).SeenId, CancellationToken.None)).Single().New, Is.True);
        Assert.That(fixture.Wire.Calls.Any(call => call.StartsWith("chunk", StringComparison.Ordinal)), Is.False, "files are never downloaded");

        fixture.Wire.Calls.Clear();
        fixture.Library.Time.Advance(TimeSpan.FromHours(6) - TimeSpan.FromMinutes(1));
        Assert.That(await feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.NotDue));
        Assert.That(fixture.Wire.Calls, Is.Empty);
        fixture.Library.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(feed.IsDue(fixture.Library.Time.GetUtcNow()), Is.True);

        await fixture.Session.SetBackgroundRefreshAsync(false);
        Assert.That(await feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.NotDue), "switched off");
        await fixture.Session.SetBackgroundRefreshAsync(true);

        fixture.Services.SetTelegramFeedEnabled(false);
        Assert.That(await feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.NotDue), "«Telegram: лента» off");
        var refused = Assert.ThrowsAsync<TelegramException>(() => feed.RefreshAsync(Channel, CancellationToken.None));
        Assert.That(refused!.Problem, Is.EqualTo(TelegramProblem.NotAllowed));
        Assert.That(fixture.Wire.Calls, Is.Empty);

        fixture.Services.SetTelegramFeedEnabled(true);
        Assert.That(await feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.Done));
        // The connection closed while idle; the saved session opens it again without a sign-in.
        Assert.That(fixture.Wire.Calls.Take(2), Is.EqualTo(new[] { "resume", "search:100:Music:1" }));
    }

    [Test]
    public async Task AWaitAskedDuringTheBackgroundRefreshStopsTheRun()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(Channel, TelegramFixture.Channel(200, "Второй"));
        fixture.Wire.Search = (_, _, _, _, _) => throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_60", TimeSpan.FromMinutes(1));

        Assert.That(await fixture.Feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.Stopped));
        Assert.That(fixture.Wire.Calls.Count(call => call.StartsWith("search", StringComparison.Ordinal)), Is.EqualTo(1));
        // The run counted from its start: a run that stopped halfway is not repeated before six hours.
        Assert.That(fixture.Session.Preferences.LastBackgroundRefresh, Is.EqualTo(Library.TempLibrary.Start.ToUnixTimeMilliseconds()));
        fixture.Library.Time.Advance(TimeSpan.FromMinutes(2));
        fixture.Wire.Calls.Clear();
        Assert.That(await fixture.Feed.RefreshInBackgroundAsync(CancellationToken.None), Is.EqualTo(TelegramFeedRun.NotDue));
        Assert.That(fixture.Wire.Calls, Is.Empty);
    }

    [Test]
    public async Task TwoBackgroundRunsThatStartTogetherSendTheRequestsOfOne()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(Channel);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Search = async (channel, _, filter, _, token) =>
        {
            await release.Task.WaitAsync(token);
            return filter == TelegramFilter.Music ? [TelegramFixture.Audio(channel, 1)] : [];
        };
        fixture.Wire.Calls.Clear();

        var first = fixture.Feed.RefreshInBackgroundAsync(CancellationToken.None);
        var second = fixture.Feed.RefreshInBackgroundAsync(CancellationToken.None);
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Any(call => call.StartsWith("search", StringComparison.Ordinal)), "a request");
        release.SetResult();
        var runs = await Task.WhenAll(first, second);
        Assert.That(runs, Is.EquivalentTo(new[] { TelegramFeedRun.Done, TelegramFeedRun.NotDue }));
        Assert.That(fixture.Wire.Calls.Where(call => call.StartsWith("search", StringComparison.Ordinal)),
            Is.EqualTo(new[] { "search:100:Music:0", "search:100:Document:0" }));
    }

    [Test]
    public async Task WithTheFeedSwitchedOffTheSearchOfTheOwnerStillAsksTheChannels()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(Channel);
        fixture.Services.SetTelegramFeedEnabled(false);
        fixture.Wire.Search = (channel, _, filter, _, _) => Task.FromResult<IReadOnlyList<TelegramAudio>>(
            filter == TelegramFilter.Music ? [TelegramFixture.Audio(channel, 1)] : []);

        var results = new List<RawResult>();
        await foreach (var result in fixture.Search.SearchAsync("Кукушка", OutboundIntent.Search(true, SearchTrigger.Find, "Кукушка")!, CancellationToken.None))
            results.Add(result);
        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That((await fixture.Journal.ReadAsync()).Select(entry => entry.Operation).Distinct(),
            Is.EquivalentTo(new[] { OutboundOperation.TelegramLogin, OutboundOperation.TelegramSearch }));
    }
}
