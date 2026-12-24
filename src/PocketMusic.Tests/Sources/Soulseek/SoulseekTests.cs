using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Library.Health;
using System.Text;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using Soulseek;

namespace PocketMusic.Tests.Sources.Soulseek;

public sealed class SoulseekTests
{
    [TestCase(SoulseekSignIn.Connected, true)]
    [TestCase(SoulseekSignIn.Created, true)]
    [TestCase(SoulseekSignIn.WrongPassword, false)]
    [TestCase(SoulseekSignIn.Unreachable, false)]
    public async Task LoginCommitsOnlyAcceptedCredentialsAndNeverEnablesSharing(SoulseekSignIn answer, bool accepted)
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        fixture.Wire.LoginResult = Enum.Parse<SoulseekLoginResult>(answer.ToString());
        fixture.Session.SetForeground(true);

        Assert.That(await fixture.Session.SignInAsync("fake-owner", "secret-password"), Is.EqualTo(answer));
        Assert.That(fixture.Session.CanUse, Is.EqualTo(accepted));
        Assert.That(fixture.Session.Preferences.Share, Is.False);
        Assert.That(fixture.Wire.Logins.Single(), Is.EqualTo(("fake-owner", false)));
        Assert.That(fixture.Secrets.Values, Has.Count.EqualTo(accepted ? 1 : 0));
        Assert.That(fixture.Library.Read(c => c.Scalar<string>("SELECT settings_json FROM source_account")), accepted
            ? Does.Contain("fake-owner").And.Not.Contain("secret-password") : Is.Null);
        Assert.That((await fixture.Journal.ReadAsync()).Single(), Is.EqualTo(
            new OutboundEntry(OutboundOperation.SoulseekLogin, OutboundProvider.Soulseek, TempLibrary.Start, accepted, false)));

        await fixture.Session.SignOutAsync();
        Assert.That(fixture.Secrets.Values, Is.Empty);
        Assert.That(fixture.Wire.Connected, Is.False);
        Assert.That(fixture.Session.Status, Is.EqualTo(SoulseekAccountStatus.SignedOut));
    }

    [Test]
    public async Task TheAccountPasswordNeverEntersEitherBackupPart()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        var reference = fixture.Secrets.Values.Keys.Single();

        foreach (var part in new[] { TableClass.Open, TableClass.Private })
        {
            var database = Path.Combine(fixture.Library.Root, part + ".db");
            PartBuilder.BuildDatabase(fixture.Library.Database.Path, part, database);
            var bytes = Encoding.UTF8.GetString(await System.IO.File.ReadAllBytesAsync(database));
            Assert.That(bytes, Does.Not.Contain("secret-password").And.Not.Contain(reference));
            if (part == TableClass.Open)
                Assert.That(bytes, Does.Contain("fake-owner").And.Contain("needs-login"));
            else
                Assert.That(bytes, Does.Not.Contain("fake-owner"));
        }
    }

    [Test]
    public async Task DisablingTheSourceExcludesItFromPublicSearch()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetEnabledAsync(false);
        Assert.That(fixture.Search.IsEnabled, Is.False);
        Assert.That(fixture.Wire.Connected, Is.False);
        var intent = OutboundIntent.Search(true, SearchTrigger.Find, "Artist Title")!;
        var error = Assert.ThrowsAsync<SourceSearchException>(async () =>
            await Collect(fixture.Search.SearchAsync("Artist Title", intent, CancellationToken.None)));
        Assert.That(error?.Failure, Is.EqualTo(SourceFailure.Disabled));
        Assert.That(fixture.Wire.Searches, Is.Empty);
    }

    [Test]
    public async Task RestartIsLazyAndIdleConnectionClosesAtFiveMinutes()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        var wire = new FakeSoulseekWire();
        using var session = fixture.NewSession(wire);
        await session.Ready;
        Assert.That(session.Status, Is.EqualTo(SoulseekAccountStatus.Idle));
        Assert.That(wire.Logins, Is.Empty);
        using (session.Use(download: false))
            await session.ConnectAsync(CancellationToken.None);
        fixture.Library.Time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.That(wire.Connected, Is.True);
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        await DownloadHarness.WaitUntilAsync(() => !wire.Connected, "idle disconnection");
        Assert.That(session.Status, Is.EqualTo(SoulseekAccountStatus.Idle));
    }

    [Test]
    public async Task APasswordThatCannotBeReadNow_IsNotASignOut()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Secrets.IsUnavailable = true;
        var wire = new FakeSoulseekWire();
        using var session = fixture.NewSession(wire);
        await session.Ready;
        Assert.That((session.Status, session.SignedIn), Is.EqualTo((SoulseekAccountStatus.SecretUnavailable, true)));
        await session.SetLimitsAsync(2, 0);
        Assert.ThrowsAsync<SoulseekTransferException>(() => session.ConnectAsync(CancellationToken.None));
        Assert.ThrowsAsync<IOException>(() => session.SignOutAsync());
        Assert.That(session.Status, Is.EqualTo(SoulseekAccountStatus.SecretUnavailable));
        Assert.That(fixture.Library.Read(c => c.Scalar<string>("SELECT secret_ref FROM source_account")), Is.EqualTo(fixture.Secrets.Values.Keys.Single()));

        fixture.Secrets.IsUnavailable = false;
        await session.RetryAsync();
        Assert.That(session.Status, Is.EqualTo(SoulseekAccountStatus.Connected));
    }

    [Test]
    public async Task APasswordThatWillNotComeBack_CanBeForgotten()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        using var session = fixture.NewSession(new FakeSoulseekWire());
        await session.Ready;
        await session.ForgetAsync();
        Assert.That(fixture.Secrets.Values, Has.Count.EqualTo(1), "one that can be read is not given up");

        fixture.Secrets.IsUnavailable = true;
        using var locked = fixture.NewSession(new FakeSoulseekWire());
        await locked.Ready;
        await locked.ForgetAsync();

        Assert.That((locked.Status, locked.SignedIn, locked.Preferences.Enabled), Is.EqualTo((SoulseekAccountStatus.SignedOut, false, true)));
        Assert.That(fixture.Library.Read(c => c.Scalar<string>("SELECT secret_ref FROM source_account")), Is.Null);
        Assert.That(await locked.SignInAsync("name", "new password"), Is.EqualTo(SoulseekSignIn.Connected));
    }

    [Test]
    public async Task ADisconnectedSessionRetriesAfterBackoff()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Disconnect();
        using var lease = fixture.Session.Use(download: true);
        var retry = fixture.Session.ConnectAsync(CancellationToken.None);
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fixture.Wire.Logins.Count, Is.EqualTo(1));
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await retry.WaitAsync(TimeSpan.FromSeconds(5)), Is.SameAs(fixture.Wire));
        Assert.That(fixture.Session.Status, Is.EqualTo(SoulseekAccountStatus.Connected));
    }

    [Test]
    public async Task AServerThatWasAwayIsAskedAgainAMinuteLater()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        var clock = new WatchedClock();
        using var session = fixture.NewSession(fixture.Wire, clock);
        session.SetForeground(true);
        Assert.That(await session.SignInAsync("fake-owner", "secret-password"), Is.EqualTo(SoulseekSignIn.Connected));
        using var lease = session.Use(download: true);
        fixture.Wire.LoginResult = SoulseekLoginResult.Unreachable;
        fixture.Wire.Disconnect();
        var first = session.ConnectAsync(CancellationToken.None);
        foreach (var seconds in new[] { 2, 4, 8, 16, 32 })
            await clock.PassAsync(TimeSpan.FromSeconds(seconds), first);
        Assert.ThrowsAsync<SoulseekTransferException>(() => first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(fixture.Wire.Logins, Has.Count.EqualTo(6), "the sign-in and five attempts");

        fixture.Wire.LoginResult = SoulseekLoginResult.Connected;
        Assert.ThrowsAsync<SoulseekTransferException>(() => session.ConnectAsync(CancellationToken.None), "right after them nothing is asked");
        Assert.That(fixture.Wire.Logins, Has.Count.EqualTo(6));

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(await session.ConnectAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)), Is.SameAs(fixture.Wire));
    }

    [Test]
    public async Task ATitleOfAShortWordDoesNotBringEveryTrackOfItsArtist()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Search = (_, found, _) =>
        {
            found(SoulseekFixture.Hit(path: @"Music\Moby\Everything\03. Porcelain.mp3"));
            found(SoulseekFixture.Hit(path: @"Music\Moby\Everything\05. Go.mp3"));
            return Task.CompletedTask;
        };

        var hits = await Collect(fixture.Search.FindAsync(SoulseekQuery.FromText("Moby - Go"), CancellationToken.None));

        Assert.That(hits.Single().Hit.File.Path, Does.EndWith("Go.mp3"));
        Assert.That(fixture.Wire.Searches, Is.EqualTo(new[] { "moby" }));
    }

    [TestCase("The Beatles Here Comes The Sun - Remastered 2009", "the beatles here comes the sun")]
    [TestCase("Song - 2011 Remaster", "song")]
    [TestCase("Song - Single Version", "song")]
    [TestCase("Song - Remastered Version", "song")]
    [TestCase("Song - 2003 Remastered Version", "song")]
    [TestCase("Song - Mono Version", "song")]
    [TestCase("Song - Mono / Remastered 2012", "song")]
    [TestCase("Love Story (Taylor's Version)", "love story taylors version")]
    [TestCase("All Too Well (10 Minute Version)", "all too well 10 minute version")]
    [TestCase("Song - Mono", "song")]
    [TestCase("Song – Deluxe Edition", "song")]
    [TestCase("Song (2011 Remaster)", "song")]
    [TestCase("Massive Attack Teardrop - Live", "massive attack teardrop live")]
    [TestCase("Song (Acoustic Version)", "song acoustic version")]
    [TestCase("Song (Piano Version)", "song piano version")]
    [TestCase("Song - Remix", "song remix")]
    [TestCase("AC/DC – Back in Black (Remastered)", "ac dc back black")]
    [TestCase("Studio 2 et Live", "studio 2 live")]
    [TestCase("Сплин Выхода нет", "сплин выхода нет|splin vykhoda net")]
    [TestCase("Liquit Walker Trümmerkönig", "liquit walker trummerkonig|liquit walker trümmerkönig")]
    [TestCase("Liquit Walker Tru\u0308mmerko\u0308nig", "liquit walker trummerkonig|liquit walker trümmerkönig")]
    [TestCase("Beyoncé – Don’t Hurt Yourself (2016 Remaster)", "beyonce dont hurt yourself|beyoncé dont hurt yourself")]
    [TestCase("Кино Ёлка", "кино елка|kino elka|кино ёлка")]
    [TestCase("Don't Stop", "dont stop")]
    public void NormalizesQueries(string input, string expected) =>
        Assert.That(SoulseekQuery.Variants(input), Is.EqualTo(expected.Split('|')));

    [Test]
    public async Task LadderFiltersResultsAndSkipsExcludedVariants()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        fixture.Wire.Excluded = ["artist title"];
        await fixture.SignInAsync();
        fixture.Wire.Search = (text, found, _) =>
        {
            if (text == "artist")
            {
                found(SoulseekFixture.Hit(path: @"Music\Artist\Album\01. Wrong.mp3"));
                found(SoulseekFixture.Hit());
            }
            return Task.CompletedTask;
        };
        var results = await Collect(fixture.Search.FindAsync(new("Artist", "Title", "Album"), CancellationToken.None));
        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(fixture.Wire.Searches, Is.EqualTo(new[] { "artist" }));

        fixture.Wire.UpdatePhrases("restricted");
        var blocked = Assert.ThrowsAsync<SourceSearchException>(async () =>
            await Collect(fixture.Search.FindAsync(new(null, "restricted"), CancellationToken.None)));
        Assert.That(blocked?.Failure, Is.EqualTo(SourceFailure.ExcludedPhrase));
        Assert.That(fixture.Wire.Searches, Has.Count.EqualTo(1));
        Assert.That(fixture.Library.Read(c => c.Query("SELECT DISTINCT operation FROM outbound_log", r => r.GetString(0))),
            Is.EquivalentTo(new[] { "soulseek.login", "soulseek.search" }));
    }

    [Test]
    public async Task ShortArtistSurvivesTheLadderAndRemasterDoesNotHideTheOriginal()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Search = (text, found, _) =>
        {
            if (text == "ac dc")
            {
                found(SoulseekFixture.Hit(path: @"Rock\AC DC\Back in Black\01. Back in Black (Live).mp3"));
                found(SoulseekFixture.Hit(path: @"Rock\AC DC\Back in Black\01. Back in Black.mp3"));
            }
            return Task.CompletedTask;
        };

        var hits = await Collect(fixture.Search.FindAsync(SoulseekQuery.FromText("AC/DC – Back in Black (Remastered)"), CancellationToken.None));
        Assert.That(fixture.Wire.Searches, Is.EqualTo(new[] { "ac dc back black", "ac dc" }));
        Assert.That(hits.Single().Hit.File.Path, Does.EndWith("Back in Black.mp3"));
    }

    [Test]
    public async Task TemporaryLoginFailurePreservesTheSavedPassword()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        using var session = fixture.NewSession(new FakeSoulseekWire { LoginResult = SoulseekLoginResult.Unreachable });
        await session.Ready;

        Assert.ThrowsAsync<SoulseekTransferException>(() => session.ConnectAsync(CancellationToken.None));
        Assert.That(session.SignedIn, Is.True);
        Assert.That(fixture.Secrets.Values.Values, Is.EqualTo(new[] { "secret-password" }));
    }

    [Test]
    public async Task ListenerFailureKeepsTheSourceConnectedWithoutAdvertisingShares()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.LoginResult = SoulseekLoginResult.ConnectedWithoutListener;
        await fixture.Session.SetShareAsync(true, confirmed: true);

        Assert.That(fixture.Session.SharingUnavailable, Is.True);
        Assert.That(fixture.Session.SharingActive, Is.False);
        Assert.That(fixture.Wire.Connected, Is.True);
        Assert.That(fixture.Wire.Shares.Last().Files, Is.Zero);
        Assert.That(fixture.Wire.Logins.Count, Is.EqualTo(2));
        Assert.That(await fixture.Session.ConnectAsync(CancellationToken.None), Is.SameAs(fixture.Wire));
        Assert.That(fixture.Wire.Logins.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task StreamsAndClosesAnEighteenSecondSearchWindow()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Search = async (_, found, token) =>
        {
            found(SoulseekFixture.Hit());
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        await using var results = fixture.Search.FindAsync(new("Artist", "Title"), CancellationToken.None).GetAsyncEnumerator();
        Assert.That(await results.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        var last = results.MoveNextAsync().AsTask();
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(17));
        Assert.That(last.IsCompleted, Is.False);
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await last.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
        Assert.That(fixture.Wire.Searches, Is.EqualTo(new[] { "artist title" }));
    }

    [Test]
    public async Task MissingPhraseListWaitsAndMarksResults()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        fixture.Wire.Excluded = null;
        await fixture.SignInAsync();
        fixture.Wire.Search = (_, found, _) =>
        {
            found(SoulseekFixture.Hit());
            return Task.CompletedTask;
        };
        var work = Collect(fixture.Search.FindAsync(new("Artist", "Title"), CancellationToken.None));
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(4));
        Assert.That(fixture.Wire.Searches, Is.Empty);
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That((await work.WaitAsync(TimeSpan.FromSeconds(5))).Single().PhrasesReceived, Is.False);
    }

    [Test]
    public async Task CancellingCollectionStopsTheOldQueryAndDeduplicatesCyrillicVariants()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Search = async (text, found, token) =>
        {
            if (text == "artist title")
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { cancelled.TrySetResult(); }
            }
            found(SoulseekFixture.Hit(path: @"Music\Сплин\Альбом\01. Выхода нет.mp3"));
        };
        using var stop = new CancellationTokenSource();
        var previous = Collect(fixture.Search.FindAsync(new("Artist", "Title"), stop.Token));
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Searches.Contains("artist title"), "first query");
        await stop.CancelAsync();
        try { await previous; }
        catch (OperationCanceledException) { }
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var results = await Collect(fixture.Search.FindAsync(new(null, "Сплин Выхода нет"), CancellationToken.None));
        Assert.That(results, Has.Count.EqualTo(1));
    }

    [TestCase(@"Music\Artist\2003 - Album [FLAC 16-44]\01. Artist - Title.flac", 1, null, "Artist", "Title", "Album", 2003)]
    [TestCase(@"Music\Artist\Album [FLAC 24-96 WEB]\1-03 Another.flac", 3, 1, "Artist", "Another", "Album", null)]
    [TestCase(@"Artist\Album [Vinyl]\A1 First.flac", 1, null, "Artist", "First", "Album", null)]
    [TestCase(@"Artist\Album\B2 - Second.flac", 2, null, "Artist", "Second", "Album", null)]
    [TestCase(@"Music\Rock\U2 - One.mp3", null, null, "U2", "One", "Rock", null)]
    [TestCase(@"Music\Mix\M83 - Midnight City.mp3", null, null, "M83", "Midnight City", "Mix", null)]
    [TestCase(@"Music\Mix\07. D12 - My Band.mp3", 7, null, "D12", "My Band", "Mix", null)]
    [TestCase(@"Rap\D12\Devils Night\D12 - My Band.mp3", null, null, "D12", "My Band", "Devils Night", null)]
    [TestCase(@"Music\Mix\D12 - My Band.mp3", 12, null, "Music", "My Band", "Mix", null)]
    [TestCase(@"Artist\Album [Vinyl]\A10 Last Song.flac", 10, null, "Artist", "Last Song", "Album", null)]
    [TestCase(@"Artist\Album [Vinyl]\A10 - Last Song.flac", 10, null, "Artist", "Last Song", "Album", null)]
    [TestCase(@"Artist\Box Set [Vinyl]\J3 Song.flac", 3, null, "Artist", "Song", "Box Set", null)]
    [TestCase(@"Artist\Box Set [Vinyl]\Q1 - First.flac", 1, null, "Artist", "First", "Box Set", null)]
    [TestCase(@"Artist\Album (9LP)\Side R\R2 - Second.flac", 2, null, "Album (9LP)", "Second", "Side R", null)]
    [TestCase(@"Rap\D12\Devils Night [Vinyl]\D12 - My Band.mp3", 12, null, "D12", "My Band", "Devils Night", null)]
    [TestCase(@"Music\Taylor Swift\1989 (Deluxe) [FLAC]\01. Welcome.flac", 1, null, "Taylor Swift", "Welcome", "1989 (Deluxe)", null)]
    [TestCase(@"Music\Van Halen\1984 [FLAC]\02 Jump.flac", 2, null, "Van Halen", "Jump", "1984", null)]
    [TestCase(@"Music\Oasis\1995 (What's the Story) Morning Glory\01 Hello.flac", 1, null, "Oasis", "Hello", "(What's the Story) Morning Glory", 1995)]
    [TestCase("song.mp3", null, null, null, "song", null, null)]
    public void ParsesPeerPaths(string path, int? number, int? disc, string? artist, string title, string? album, int? year)
    {
        var parsed = SoulseekPaths.Parse(new SoulseekFile(path, 1_000_000));
        Assert.That((parsed.Number, parsed.Disc, parsed.Artist, parsed.Title, parsed.Album, parsed.Year),
            Is.EqualTo((number, disc, artist, title, album, year)));
        Assert.That(parsed.Bitrate, Is.Null);
        Assert.That(parsed.DurationMs, Is.Null);
    }

    [Test]
    public void DiscSubfoldersUseTheSameReleaseFolder()
    {
        const string release = @"Music\Artist\Album";
        Assert.That(SoulseekPaths.ReleaseFolder(release + @"\CD 2\01. Title.mp3"), Is.EqualTo(release));
        Assert.That(SoulseekPaths.IsReleaseDirectory("Music/Artist/Album/Disc 2", release), Is.True);
        Assert.That(SoulseekPaths.IsReleaseDirectory("Music/Artist/Other Album", release), Is.False);
    }

    [Test]
    public void EstimatesBitrateAndFlagsImplausiblySmallFlac()
    {
        var file = new SoulseekFile(@"Artist\Album\Track.flac", 960_000);
        var parsed = SoulseekPaths.Parse(file, 60_000);
        Assert.That((parsed.Bitrate, parsed.Estimated, parsed.Suspicious), Is.EqualTo((128, true, true)));
        Assert.That(SoulseekPaths.Parse(file with { Size = 6_000_000 }, 60_000).Suspicious, Is.False);
    }

    [TestCase(12, 12)]
    [TestCase(6, 6)]
    [TestCase(3, 3)]
    [TestCase(2, 0)]
    public void AFolderWithAPartOfTheAlbumIsACopyForTheLibraryAlone(int files, int matched)
    {
        var peer = SoulseekFixture.Hit().Peer;

        Assert.That(SoulseekAlbums.Match(Edition(), peer, Files(files), owned: true)?.Matches.Count ?? 0, Is.EqualTo(matched));
        Assert.That(SoulseekAlbums.Match(Edition(), peer, Files(files)) is not null, Is.EqualTo(files == 12), "a new album is downloaded whole");
    }

    [TestCase(2_400_000, null, 320)]
    [TestCase(2_340_000, null, 320)]
    [TestCase(1_900_000, null, null)]
    [TestCase(2_400_000, 319, 320)]
    public void TheSizeTellsTheBitrateTheFolderDoesNot(int lastSize, int? lastBitrate, int? expected)
    {
        var files = Enumerable.Range(1, 12).Select(n => new SoulseekFile($@"Music\Artist\Album\{n:00} Track {n}.mp3", n == 12 ? lastSize : 2_400_000, null,
            lastBitrate is null ? null : n == 12 ? lastBitrate : 320)).ToArray();

        var copy = SoulseekAlbums.Match(Edition(), SoulseekFixture.Hit().Peer, files);

        Assert.That(copy?.Copy.Format?.BitrateKbps, Is.EqualTo(expected));
    }

    [Test]
    public void AFolderWithMoreTracksThanTheLibraryHasIsACopyOfItsAlbum()
    {
        var whole = Edition();
        var library = whole with { Tracks = [.. whole.Tracks.Where(track => track.Position != 3)] };
        var peer = SoulseekFixture.Hit().Peer;

        var copy = SoulseekAlbums.Match(library, peer, Files(12), owned: true);

        Assert.That(copy?.Matches.Keys.Order(), Is.EqualTo(library.Tracks.Select(track => track.Position)));
        Assert.That(SoulseekAlbums.Match(library, peer, Files(12)), Is.Null, "a download of an edition takes only its own folder");
    }

    [TestCase(12, 12)]
    [TestCase(11, 11)]
    [TestCase(10, 0)]
    public void AlbumRequiresNinetyPercentOfOneEdition(int count, int matches)
    {
        var edition = Edition();
        var files = Files(count);
        var result = SoulseekAlbums.Match(edition, SoulseekFixture.Hit().Peer, files);
        Assert.That(result?.Matches.Count ?? 0, Is.EqualTo(matches));
        if (result is not null)
        {
            Assert.That(result.Total, Is.EqualTo(12));
            Assert.That(result.Copy.Format, Is.EqualTo(new AudioFormat("mp3", 320)));
        }
    }

    [TestCase("mixed")]
    [TestCase("version")]
    [TestCase("cue")]
    public void AlbumRejectsMixedFormatsOtherVersionsAndCueImages(string kind)
    {
        var edition = Edition();
        var files = Files(12);
        files[0] = kind switch
        {
            "mixed" => files[0] with { Path = Path.ChangeExtension(files[0].Path, ".flac") },
            _ => files[0] with { Path = files[0].Path.Replace(".mp3", " (Live).mp3", StringComparison.Ordinal) },
        };
        if (kind == "cue")
        {
            edition = edition with { Tracks = [edition.Tracks[0]] };
            files = [Files(1)[0], new SoulseekFile(@"Artist\Album\Album.cue", 100)];
        }
        Assert.That(SoulseekAlbums.Match(edition, SoulseekFixture.Hit().Peer, files), Is.Null);
    }

    [Test]
    public void AFreeSlotOutranksSpeedAndShorterQueuesBreakTies()
    {
        var hits = new[]
        {
            SoulseekFixture.Hit("fast", freeSlot: false, queue: 4, speed: 500000),
            SoulseekFixture.Hit("slow", freeSlot: false, queue: 3, speed: 1000),
            SoulseekFixture.Hit("free", freeSlot: true, speed: 1000),
        };
        Assert.That(SoulseekReference.Order(hits).Select(x => x.Peer.Name), Is.EqualTo(new[] { "free", "slow", "fast" }));
        Assert.That(hits.OrderByDescending(x => x.Peer.Availability).Select(x => x.Peer.Name), Is.EqualTo(new[] { "free", "slow", "fast" }));
    }

    [Test]
    public async Task SharesTrackPublishedChangesAndApplyNewExcludedPhrases()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        var library = fixture.Library;
        var path = AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "Artist", "Album", "first.mp3"), "First", "Artist", "Album");
        AudioFiles.Tagged(Path.Combine(library.InboxRoot, "second.mp3"), "Second", "Artist");
        await library.ScanAsync();
        await fixture.SignInAsync();

        Assert.That(await fixture.Session.ShareSummaryAsync(), Is.EqualTo(new SoulseekShareSummary(1, new FileInfo(path).Length)));
        Assert.That(fixture.Shares.Search(42, new SearchQuery("first")), Is.Null);
        Assert.ThrowsAsync<DownloadEnqueueException>(() => fixture.Shares.EnqueueAsync(fixture.Wire, "peer", @"Library\Artist\Album\first.mp3"));
        await fixture.Session.SetShareAsync(true);
        Assert.That(fixture.Session.Preferences.Share, Is.False);

        await fixture.Session.SetShareAsync(true, confirmed: true);
        Assert.That(fixture.Wire.Shares.Last(), Is.EqualTo((true, 1, 1, 500)));
        Assert.That(fixture.Shares.Browse().Single().Files.Single().Filename, Is.EqualTo("first.mp3"));
        Assert.That(fixture.Shares.Search(42, new SearchQuery("first"))?.Files, Has.Count.EqualTo(1));
        fixture.Wire.UpdatePhrases("album");
        Assert.That(fixture.Shares.Search(42, new SearchQuery("first")), Is.Null);
        fixture.Wire.UpdatePhrases([]);

        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state='trashed'"));
        library.Events.Raise(new LibraryChange([1], LibraryChangeKind.Trashed));
        library.Time.Advance(TimeSpan.FromSeconds(2));
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Shares.Last().Files == 0, "trash to leave shares");
        Assert.That(fixture.Shares.Search(42, new SearchQuery("first")), Is.Null);
        AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "Artist", "Album", "third.mp3"), "Third", "Artist", "Album");
        await library.ScanAsync();
        library.Time.Advance(TimeSpan.FromSeconds(2));
        await DownloadHarness.WaitUntilAsync(() => fixture.Shares.Search(42, new SearchQuery("third")) is not null, "new published file in shares");
        Assert.That((await fixture.Journal.ReadAsync()).Count(entry => entry.Operation == OutboundOperation.SoulseekShare), Is.EqualTo(1));
    }

    [Test]
    public async Task LibraryChangeBurstKeepsUnrelatedUploadsQueuedAndSwapsOnce()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        var library = fixture.Library;
        AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "first.mp3"), "First", "Artist");
        await library.ScanAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        await fixture.Session.SetLimitsAsync(1, 500);

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Upload = async (peer, _, slot, token) =>
        {
            await slot(token);
            if (peer == "one")
            {
                firstStarted.TrySetResult();
                await finishFirst.Task.WaitAsync(token);
            }
            else
                secondStarted.TrySetResult();
        };
        const string file = @"Library\first.mp3";
        await fixture.Shares.EnqueueAsync(fixture.Wire, "one", file);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Shares.EnqueueAsync(fixture.Wire, "two", file);
        var advertised = fixture.Wire.Shares.Count;
        library.Events.Raise(new LibraryChange([1], LibraryChangeKind.Updated));
        library.Events.Raise(new LibraryChange([1], LibraryChangeKind.Hidden));
        library.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.That(fixture.Wire.Shares, Has.Count.EqualTo(advertised));

        AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "second.mp3"), "Second", "Artist");
        await library.ScanAsync();
        library.Time.Advance(TimeSpan.FromSeconds(1));
        library.Events.Raise(new LibraryChange([2], LibraryChangeKind.Restored));
        library.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(fixture.Shares.Search(1, new SearchQuery("first"))?.Files, Has.Count.EqualTo(1));
        Assert.That(fixture.Shares.Position("two", file), Is.EqualTo(1));
        Assert.That(fixture.Wire.Shares, Has.Count.EqualTo(advertised));

        finishFirst.TrySetResult();
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        library.Time.Advance(TimeSpan.FromSeconds(1));
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Shares.Count == advertised + 1, "one share catalogue announcement");
        Assert.That(fixture.Shares.Search(1, new SearchQuery("second"))?.Files, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AFileAPeerReceivesOrWaitsForIsHeldAndItsNewNameIsShared()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        var library = fixture.Library;
        var path = AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "Song (Official Video).mp3"), "Song (Official Video)", "Artist");
        await library.ScanAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        await fixture.Session.SetLimitsAsync(1, 500);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Upload = async (_, _, slot, token) =>
        {
            await slot(token);
            started.TrySetResult();
            await finish.Task.WaitAsync(token);
        };
        IUploadingFiles uploads = fixture.Shares;
        var ended = 0;
        uploads.TransferEnded += () => Interlocked.Increment(ref ended);
        const string shared = @"Library\Song (Official Video).mp3";
        Assert.That(uploads.IsUploading(path), Is.False);

        await fixture.Shares.EnqueueAsync(fixture.Wire, "one", shared);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Shares.EnqueueAsync(fixture.Wire, "two", shared);
        Assert.That(uploads.IsUploading(path), Is.True);
        Assert.That(uploads.IsUploading(path + "x"), Is.False);
        finish.SetResult();
        await DownloadHarness.WaitUntilAsync(() => !uploads.IsUploading(path) && Volatile.Read(ref ended) > 0, "both peers have the file");

        var metadata = fixture.Metadata;
        var file = library.Read(c => c.Scalar<long>("SELECT id FROM file"));
        var fixes = new TidyFixes(library.Writer, metadata.Rewriter, library.Tags, metadata.Services, library.Time, library.Log.For<TidyFixes>(), analysisOn: () => false);
        Assert.That(await fixes.TidyAsync(file, OutboundIntent.AutomaticEnrichment(() => true, wifiOnly: true), default), Is.EqualTo(TidyStep.Fixed));

        library.Time.Advance(TimeSpan.FromSeconds(2));
        await DownloadHarness.WaitUntilAsync(() => fixture.Shares.Search(1, new SearchQuery("song"))?.Files.Single().Filename == @"Library\Song.mp3",
            "peers see the tidy name");
        var renamed = library.Read(c => c.Scalar<string>("SELECT path FROM file WHERE id = @f", ("@f", file)))!;
        Assert.That(fixture.Shares.Search(1, new SearchQuery("song"))!.Files.Single().Size, Is.EqualTo(new FileInfo(renamed).Length));
    }

    [Test]
    public async Task HeldFilesAreNotGivenOutAndAFileAPeerReceivesCannotBeHeld()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        var library = fixture.Library;
        var path = AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "Song.mp3"), "Song", "Artist");
        await library.ScanAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Upload = async (_, _, slot, token) =>
        {
            await slot(token);
            started.TrySetResult();
            await finish.Task.WaitAsync(token);
        };
        IUploadingFiles uploads = fixture.Shares;

        using (var hold = uploads.TryHold([path]))
        {
            Assert.That(hold, Is.Not.Null);
            Assert.ThrowsAsync<DownloadEnqueueException>(() => fixture.Shares.EnqueueAsync(fixture.Wire, "one", @"Library\Song.mp3"));
        }

        await fixture.Shares.EnqueueAsync(fixture.Wire, "one", @"Library\Song.mp3");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(uploads.TryHold([path]), Is.Null);
        finish.SetResult();
        await DownloadHarness.WaitUntilAsync(() => !uploads.IsUploading(path), "the peer has the file");
    }

    [Test]
    public async Task AFileThatChangesIsShownAgainOnlyInAListReadAfterwards()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        var library = fixture.Library;
        var path = AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "Song.mp3"), "Song", "Artist");
        AudioFiles.Tagged(Path.Combine(library.LibraryRoot, "Other.mp3"), "Other", "Artist");
        await library.ScanAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        IUploadingFiles uploads = fixture.Shares;
        string[] Listed() => [.. fixture.Shares.Browse().SelectMany(d => d.Files).Select(f => f.Filename).Order(StringComparer.Ordinal)];
        Assert.That(Listed(), Is.EqualTo(new[] { "Other.mp3", "Song.mp3" }));

        uploads.TryHold([path])!.Dispose();
        Assert.That(Listed(), Has.Length.EqualTo(2), "nothing changed under that hold");

        var old = await fixture.Shares.ReadAsync(default);
        var before = fixture.Shares.Changes;
        using (var hold = uploads.TryHold([path])!)
        {
            Assert.That(Listed(), Is.EqualTo(new[] { "Other.mp3" }));
            Assert.That(fixture.Shares.Search(1, new SearchQuery("song")), Is.Null);
            Assert.That(fixture.Shares.Counts().Files, Is.EqualTo(1));
            hold.Changed();
        }

        Assert.That(Listed(), Is.EqualTo(new[] { "Other.mp3" }), "the list of before the change does not name it any more");
        Assert.ThrowsAsync<DownloadEnqueueException>(() => fixture.Shares.EnqueueAsync(fixture.Wire, "one", @"Library\Song.mp3"));
        fixture.Shares.UpdateIndex(old, before);
        Assert.That(Listed(), Is.EqualTo(new[] { "Other.mp3" }), "a list read before the change was over is no better");

        library.Time.Advance(TimeSpan.FromSeconds(2));
        await DownloadHarness.WaitUntilAsync(() => Listed().Length == 2, "the list that is read again by itself");
    }

    [Test]
    public async Task PeersSeeAGatheredAlbumInItsOneFolder()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        var albums = PocketMusic.Tests.Health.AlbumRig.Over(fixture.Metadata);
        var songs = PocketMusic.Tests.Health.AlbumRig.Songs(3);
        albums.Knows("group", "Out of It", "Brad Sucks", ("edition", "2008", [songs]));
        await albums.AddAsync("Mess/a.mp3", songs[0]);
        await albums.AddAsync("Other mess/b.mp3", songs[1]);
        await albums.AddAsync("Mess/a.flac", songs[0], basis: "plain.flac");
        await albums.ImportedTogetherAsync([.. fixture.Library.Read(c => c.Query("SELECT f.id, tf.track_id, f.path FROM file f JOIN track_file tf ON tf.file_id = f.id",
            r => new PocketMusic.Tests.Health.AlbumRig.Added(r.GetInt64(0), r.GetInt64(1), r.GetString(2))))]);
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        IReadOnlyList<string> Seen() => [.. (fixture.Shares.Search(1, new SearchQuery("song"))?.Files ?? []).Select(f => f.Filename).Order(StringComparer.Ordinal)];
        await DownloadHarness.WaitUntilAsync(() => fixture.Shares.Search(1, new SearchQuery("mess")) is not null, "the scattered files are shared");

        Assert.That(await albums.PassAsync(), Is.EqualTo(1));
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(2));

        await DownloadHarness.WaitUntilAsync(() => Seen().Any(name => name.Contains("Out of It", StringComparison.Ordinal)), "peers see the album");
        Assert.That(Seen(), Is.EqualTo(new[]
        {
            @"Library\Brad Sucks\2008 - Out of It\01 - rec song A.flac", @"Library\Brad Sucks\2008 - Out of It\02 - rec song B.mp3",
        }));
        Assert.That(fixture.Shares.Search(1, new SearchQuery("mess")), Is.Null);
        await fixture.Shares.EnqueueAsync(fixture.Wire, "one", @"Library\Brad Sucks\2008 - Out of It\02 - rec song B.mp3");
    }

    [Test]
    public async Task AnswersForSharesWaitForTheServersPhraseList()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        AudioFiles.Tagged(Path.Combine(fixture.Library.LibraryRoot, "restricted.mp3"), "Restricted", "Artist");
        await fixture.Library.ScanAsync();
        fixture.Wire.Excluded = null;
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        Assert.That(fixture.Session.SharingActive, Is.True);
        Assert.That(fixture.Shares.Search(1, new SearchQuery("restricted")), Is.Null);
        fixture.Wire.UpdatePhrases("restricted");
        Assert.That(fixture.Shares.Search(1, new SearchQuery("restricted")), Is.Null);
        fixture.Wire.UpdatePhrases([]);
        Assert.That(fixture.Shares.Search(1, new SearchQuery("restricted"))?.Files, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AlbumBrowseLimitsTheNumberOfPeersAndPrioritizesKnownMatches()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        var files = Files(12);
        fixture.Wire.Search = (_, found, _) =>
        {
            foreach (var peer in Enumerable.Range(0, 20))
                found(new(new($"peer-{peer}", true, 0, peer), files[0]));
            foreach (var file in files)
                found(new(new("complete", false, 10, 0), file));
            return Task.CompletedTask;
        };
        var browsed = new System.Collections.Concurrent.ConcurrentQueue<string>();
        fixture.Wire.Folder = (peer, _, _) =>
        {
            browsed.Enqueue(peer);
            return Task.FromResult<IReadOnlyList<SoulseekFile>>(files);
        };

        var result = await fixture.Search.AlbumsAsync(Edition(), CancellationToken.None);
        Assert.That(result, Has.Count.EqualTo(SoulseekSearch.AlbumFolderLimit));
        Assert.That(browsed, Is.EquivalentTo(new[] { "complete" }.Concat(Enumerable.Range(11, 9).Select(peer => $"peer-{peer}"))));
    }

    [Test]
    public async Task AFolderNamedWithMarksOverItsLettersIsFound()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Search = (text, found, _) =>
        {
            // The peer compares the words as they are.
            if (text == "artist trümmerkönig")
                found(new(new("peer", true, 0, 1), new(@"Music\Artist\Trümmerkönig (2017)\01 Title.mp3", 8_000_000, 200, 320)));
            return Task.CompletedTask;
        };
        var hits = new List<SoulseekHit>();
        await foreach (var (hit, _) in fixture.Search.FindAsync(new("Artist", "Trümmerkönig", "Trümmerkönig"), CancellationToken.None))
            hits.Add(hit);
        Assert.That(hits, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AlbumBrowseStopsAfterOneSharedTimeBudget()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Search = (_, found, _) =>
        {
            foreach (var peer in Enumerable.Range(0, 20))
                found(new(new($"peer-{peer}", true, 0, peer), Files(1)[0]));
            return Task.CompletedTask;
        };
        var browsed = 0;
        fixture.Wire.Folder = async (_, _, token) =>
        {
            Interlocked.Increment(ref browsed);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        };
        var result = fixture.Search.AlbumsAsync(Edition(), CancellationToken.None);
        await DownloadHarness.WaitUntilAsync(() => Volatile.Read(ref browsed) == SoulseekDownload.MaxPeers, "first folder batch");
        fixture.Library.Time.Advance(SoulseekSearch.AlbumBrowseBudget);
        Assert.That(await result.WaitAsync(TimeSpan.FromSeconds(5)), Is.Empty);
        Assert.That(browsed, Is.EqualTo(SoulseekDownload.MaxPeers));
    }

    [Test]
    public async Task SingleTrackFallbackKeepsFlacCopiesWithDifferentEstimatedBitrates()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Search = (_, found, _) =>
        {
            found(new(new("first", true, 0, 100), new(@"Artist\Album\01. Track 1.flac", 7_000_000, 60)));
            found(new(new("second", true, 0, 90), new(@"Artist\Album\01. Track 1.flac", 6_000_000, 60)));
            found(new(new("other-codec", true, 0, 80), Files(1)[0]));
            return Task.CompletedTask;
        };

        var edition = Edition();
        var copies = await fixture.Search.CopiesAsync(edition, edition.Tracks[0], CancellationToken.None);
        Assert.That(copies.Select(copy => SoulseekReference.Read(copy.Url)?.Peer.Name), Is.EqualTo(new[] { "first", "second" }));
        Assert.That(copies.Select(copy => copy.Quality).Distinct(), Has.Exactly(2).Items);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SharingStopsActiveAndQueuedUploadsOnToggleOrWifiLoss(bool useToggle)
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        AudioFiles.Tagged(Path.Combine(fixture.Library.LibraryRoot, "first.mp3"), "First", "Artist");
        await fixture.Library.ScanAsync();
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        await fixture.Session.SetLimitsAsync(1, 100);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Upload = async (peer, _, slot, token) =>
        {
            await slot(token);
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { stopped.TrySetResult(); }
        };
        const string file = @"Library\first.mp3";
        await fixture.Shares.EnqueueAsync(fixture.Wire, "one", file);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.Shares.EnqueueAsync(fixture.Wire, "two", file);
        Assert.That(fixture.Shares.Position("two", file), Is.EqualTo(1));
        await fixture.Session.SetLimitsAsync(1, 200);
        Assert.That(fixture.Wire.Shares.Last().Speed, Is.EqualTo(200));
        Assert.That(stopped.Task.IsCompleted, Is.False);

        if (useToggle)
            await fixture.Session.SetShareAsync(false);
        else
        {
            fixture.Network.IsUnmetered = false;
            fixture.Network.Raise();
        }

        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.That(fixture.Shares.QueueLength, Is.Zero);
        Assert.That(fixture.Shares.Active, Is.False);
        Assert.ThrowsAsync<DownloadEnqueueException>(() => fixture.Shares.EnqueueAsync(fixture.Wire, "three", file));
        await DownloadHarness.WaitUntilAsync(() => fixture.Wire.Shares.Last().Files == 0, "zero shares sent");
        if (!useToggle)
        {
            using var next = fixture.NewSession(new FakeSoulseekWire());
            await next.Ready;
            Assert.That(next.Preferences.Share, Is.True);
        }
    }

    internal static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> stream)
    {
        var result = new List<T>();
        await foreach (var item in stream)
            result.Add(item);
        return result;
    }

    private static DiscographyEdition Edition() => new("edition", "group", "Album", "Artist", "2003", null, true,
        Enumerable.Range(1, 12).Select(n => new DiscographyTrack(n, 1, n, $"Track {n}", 60_000)).ToArray(), Types: ReleaseTypes.Album);

    private static SoulseekFile[] Files(int count) => Enumerable.Range(1, count).Select(n =>
        new SoulseekFile($@"Artist\2003 - Album [MP3 320]\{n:00}. Track {n}.mp3", 2_400_000, 60, 320)).ToArray();
}
