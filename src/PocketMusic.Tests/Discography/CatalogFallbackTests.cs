using System.Net;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Discography;

/// <summary>
/// The discography of an artist MusicBrainz does not know or that MusicBrainz cannot tell: the catalogs of the sources are shown.
/// </summary>
public sealed class CatalogFallbackTests
{
    // The page of the artist on YouTube Music gives six releases, as the page of Dessar the owner opened did.
    internal static readonly ArtistPage Page = new("Dessar",
    [
        new("MPREb_red", "Red Alert", 2024, "Album"), new("MPREb_biser", "Biser", 2023, "Single"),
        new("MPREb_sun", "Ты мое солнце", 2023, "Single"), new("MPREb_old", "Всё по старому", 2022, "EP"),
        new("MPREb_night", "Ночь", 2022, "Single"), new("MPREb_dawn", "Рассвет", 2021, "Album"),
    ]);

    private static readonly DiscographyArtist Dessar = new("Dessar", NetworkId: "UCdessar");

    // The channel search of YouTube finds no channel with the name of the artist.
    private static void NoChannel(DiscographyRig rig) =>
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UC_other","title":"Someone Else"}]}"""] : [];

    [Test]
    public async Task MusicBrainzThatAnswers503ShowsTheReleasesOfTheYouTubeMusicPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/artist"), HttpStatusCode.ServiceUnavailable);
        NoChannel(rig);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.Multiple(() =>
        {
            Assert.That(catalog.YouTube, Is.True);
            Assert.That(catalog.MusicBrainzUnavailable, Is.True);
            Assert.That(catalog.ArtistMbid, Is.Null);
            Assert.That(catalog.Choices, Is.Empty);
            Assert.That(catalog.FailedSources, Is.Empty);
            Assert.That(catalog.Releases.Select(r => r.Id), Is.EqualTo(Page.Releases.Select(r => r.BrowseId)));
            Assert.That(catalog.Releases.All(r => !r.IsMusicBrainz && r.KnownSources.SequenceEqual(["YouTubeMusic"])), Is.True);
        });
        var red = catalog.Releases[0];
        Assert.That((red.Title, red.Date, red.PrimaryType), Is.EqualTo(("Red Alert", (string?)"2024", (string?)"Album")));
    }

    [Test]
    public async Task ArtistUnknownToMusicBrainzShowsTheSixReleasesOfTheYouTubeMusicPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        NoChannel(rig);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.That(catalog.Releases, Has.Count.EqualTo(6));
        Assert.That(catalog.MusicBrainzUnavailable, Is.False);
        Assert.That(catalog.FailedSources, Is.Empty);
    }

    [Test]
    public async Task ChannelReleasesJoinThePageWithoutRepeatingItsTitles()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UCdessar","title":"Dessar"}]}"""]
            : ["""{"entries":[{"id":"OLAK5uyRed","title":"Red Alert"},{"id":"OLAK5uyOnly","title":"Только на канале"}]}"""];

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.That(catalog.Releases.Select(r => r.Id), Is.EqualTo(Page.Releases.Select(r => r.BrowseId).Append("OLAK5uyOnly")));
        Assert.That(catalog.Releases[0].Aliases, Is.EqualTo(new[] { "OLAK5uyRed" }));
    }

    [Test]
    public async Task ChannelThatFailsIsNotNamedWhenThePageGaveTheCatalog()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        // yt-dlp gives nothing: the listing of YouTube did not answer.
        rig.Runtime.Reply = _ => [];

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.That(catalog.Releases, Has.Count.EqualTo(6));
        Assert.That(catalog.FailedSources, Is.Empty);
    }

    [Test]
    public async Task ChosenArtistWhoseReleasesMusicBrainzCannotGiveFallsBackToTheCatalogs()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/release-group"), HttpStatusCode.ServiceUnavailable);
        NoChannel(rig);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(CatalogTests.Nirvana), false, default, Page);

        Assert.That(catalog.MusicBrainzUnavailable, Is.True);
        Assert.That(catalog.Releases, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task ArtistMusicBrainzKnowsWithoutReleasesShowsTheCatalogs()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[{"id":"same-name","name":"Dessar","score":100}]}""");
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"), """{"release-group-count":0,"release-groups":[]}""");
        NoChannel(rig);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.That(catalog.YouTube, Is.True);
        Assert.That(catalog.MusicBrainzUnavailable, Is.False);
        Assert.That(catalog.Releases, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task MusicBrainzTurnedOffShowsTheCatalogsWithoutTheUnavailableLine()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Services.SetEnabled(OutboundProvider.MusicBrainz, false);
        NoChannel(rig);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.That(catalog.Releases, Has.Count.EqualTo(6));
        Assert.That(catalog.MusicBrainzUnavailable, Is.False);
        Assert.That(catalog.MusicBrainzDisabled, Is.True);
        Assert.That(rig.Metadata.Network.Requests.Any(r => r.Uri.IdnHost == "musicbrainz.org"), Is.False);
    }

    [Test]
    public async Task MusicBrainzTurnedOffIsNotReadFromItsRememberedAnswers()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[{"id":"dessar","name":"Dessar","score":100}]}""");
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/release-group"),
            """{"release-group-count":1,"release-groups":[{"id":"mb-red","title":"Red Alert","primary-type":"Album"}]}""");
        NoChannel(rig);
        var warm = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);
        Assert.That(warm.ArtistMbid, Is.EqualTo("dessar"));
        var asked = rig.Metadata.Network.Requests.Count;

        rig.Metadata.Services.SetEnabled(OutboundProvider.MusicBrainz, false);
        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.That(catalog.MusicBrainzDisabled, Is.True);
        Assert.That(catalog.ArtistMbid, Is.Null);
        Assert.That(catalog.Releases.Select(r => r.Id), Is.EqualTo(Page.Releases.Select(r => r.BrowseId)));
        Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(asked));

        rig.Catalog.EnableMusicBrainz();
        Assert.That(rig.Metadata.Services.IsEnabled(OutboundProvider.MusicBrainz), Is.True);
        Assert.That((await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page)).ArtistMbid, Is.EqualTo("dessar"));
    }

    [Test]
    public async Task ReleasesOfSeveralNamesakesThatMusicBrainzCannotGiveShowTheCatalogsInsteadOfTheChoice()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"),
            """{"artists":[{"id":"one","name":"Dessar","score":100},{"id":"two","name":"Dessar","score":100}]}""");
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/release-group"), HttpStatusCode.ServiceUnavailable);
        NoChannel(rig);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.That(catalog.Choices, Is.Empty);
        Assert.That(catalog.MusicBrainzUnavailable, Is.True);
        Assert.That(catalog.Releases, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task MusicBrainzThatDoesNotAnswerInTimeShowsTheCatalogs()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        // The request outlives its time: the queue gives up on it as on an expired request.
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/artist"), _ => throw new TaskCanceledException("The request timed out."));
        NoChannel(rig);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, Page);

        Assert.That(catalog.MusicBrainzUnavailable, Is.True);
        Assert.That(catalog.Releases, Has.Count.EqualTo(6));
    }

    [Test]
    public async Task LeavingThePageWhileMusicBrainzIsAskedFallsBackToNothing()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        using var leave = new CancellationTokenSource();
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/artist"), _ =>
        {
            leave.Cancel();
            throw new OperationCanceledException(leave.Token);
        });
        NoChannel(rig);

        Assert.CatchAsync<OperationCanceledException>(() => rig.Catalog.OpenAsync(Dessar, new(), false, leave.Token, Page));
        Assert.That(rig.Runtime.Calls, Is.Empty);
    }

    [Test]
    public async Task MusicBrainzAndTheChannelThatDoNotAnswerAreBothNamedInTheEmptyCatalog()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/artist"), HttpStatusCode.ServiceUnavailable);
        rig.Runtime.Reply = _ => [];

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, new ArtistPage("Dessar", []));

        Assert.That(catalog.Releases, Is.Empty);
        Assert.That(catalog.MusicBrainzUnavailable, Is.True);
        Assert.That(catalog.FailedSources, Is.EqualTo(new[] { "YouTubeMusic" }));
    }

    [Test]
    public async Task NoServiceReachableIsTheMissingNetworkRatherThanAnEmptyCatalog()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Offline = true;
        rig.Runtime.Reply = _ => [];

        Assert.CatchAsync<PocketMusic.Core.Metadata.MetadataUnavailableException>(() =>
            rig.Catalog.OpenAsync(Dessar, new(), false, default, new ArtistPage("Dessar", [])));
    }

    [Test]
    public async Task AnArtistPageThatCouldNotBeReadIsNamedWhenNothingElseGivesTheReleases()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Status(FakeWeb.Path("/youtubei/v1/browse"), HttpStatusCode.InternalServerError);
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        NoChannel(rig);

        var page = await rig.Catalog.ArtistPageAsync(Dessar, default);
        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, page);

        Assert.That(page, Is.Not.Null);
        Assert.That(page!.Failed, Is.True);
        Assert.That(catalog.Releases, Is.Empty);
        Assert.That(catalog.FailedSources, Is.EqualTo(new[] { "YouTubeMusic" }));
        Assert.That(await rig.Catalog.ArtistPageAsync(new DiscographyArtist("Dessar"), default), Is.Null, "no page to read is not a failure");
    }

    [Test]
    public async Task EditionsAndSameTitledReleasesOfThePageStayApartAndTheChannelJoinsTheExactTitle()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """{"artists":[]}""");
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UCdessar","title":"Dessar"}]}"""]
            : ["""{"entries":[{"id":"OLAK5uyDeluxe","title":"Red Alert (Deluxe Edition)"},{"id":"OLAK5uyRemaster","title":"Biser (Remastered)"}]}"""];
        var page = new ArtistPage("Dessar",
        [
            new("MPREb_red", "Red Alert", 2024, "Album"), new("MPREb_deluxe", "Red Alert (Deluxe Edition)", 2024, "Album"),
            new("MPREb_single", "Red Alert", 2023, "Single"), new("MPREb_biser", "Biser", 2023, "Single"),
        ]);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, page);

        Assert.That(catalog.Releases.Select(r => (r.Id, r.PrimaryType)), Is.EqualTo(new[]
        {
            ("MPREb_red", (string?)"Album"), ("MPREb_deluxe", "Album"), ("MPREb_single", "Single"), ("MPREb_biser", "Single"),
            ("OLAK5uyRemaster", null),
        }));
        Assert.That(catalog.Releases.Single(r => r.Id == "MPREb_deluxe").Aliases, Is.EqualTo(new[] { "OLAK5uyDeluxe" }));
        Assert.That(catalog.Releases.Single(r => r.Id == "MPREb_red").Aliases, Is.Empty);
    }

    [Test]
    public async Task NoReleaseInAnyCatalogIsAnEmptyCatalogThatNamesMusicBrainz()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Status(FakeWeb.Path("/ws/2/artist"), HttpStatusCode.ServiceUnavailable);
        NoChannel(rig);

        var catalog = await rig.Catalog.OpenAsync(Dessar, new(), false, default, new ArtistPage("Dessar", []));

        Assert.That(catalog.Releases, Is.Empty);
        Assert.That(catalog.MusicBrainzUnavailable, Is.True);
    }

    [Test]
    public async Task ReleasesOfThePageComeBeforeMusicBrainz_WhichTakesTheirPlaceAndKeepsTheirIds()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/release-group"), _ =>
        {
            answer.Task.Wait(TimeSpan.FromSeconds(30));
            return FakeWeb.JsonAnswer("""
                {"release-group-count":3,"release-groups":[
                  {"id":"mb-single","title":"Red Alert","primary-type":"Single","first-release-date":"2024-01-01"},
                  {"id":"mb-album","title":"Red alert","primary-type":"Album","first-release-date":"2024-03-01"},
                  {"id":"mb-new","title":"Новый","primary-type":"Album"}]}
                """);
        });
        NoChannel(rig);
        var steps = new List<ArtistCatalog>();
        await foreach (var step in rig.Catalog.OpenStepsAsync(Dessar, new(CatalogTests.Nirvana), false, Page, default))
        {
            steps.Add(step);
            answer.TrySetResult();
        }

        Assert.That(steps[0].Completing, Is.True);
        Assert.That(steps[0].Releases.Select(r => r.Id), Is.EqualTo(Page.Releases.Select(r => r.BrowseId)));
        var last = steps[^1];
        Assert.Multiple(() =>
        {
            Assert.That(last.Completing, Is.False);
            Assert.That(last.ArtistMbid, Is.EqualTo(CatalogTests.Nirvana));
            Assert.That(last.Releases.Single(r => r.Id == "mb-album").Aliases, Is.EqualTo(new[] { "MPREb_red" }), "the album of the same title, not its single");
            Assert.That(last.Releases.Single(r => r.Id == "mb-single").Aliases, Is.Empty);
            Assert.That(last.Releases.Select(r => r.Id), Is.EqualTo(new[] { "mb-single", "mb-album", "mb-new" }.Concat(Page.Releases.Skip(1).Select(r => r.BrowseId))));
            Assert.That(last.Total, Is.EqualTo(last.Releases.Count));
        });
    }

    [Test]
    public async Task MusicBrainzThatTakesLongIsNotWaitedForWithoutAPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Metadata.Network.Route(FakeWeb.Path("/ws/2/artist"), _ =>
        {
            answer.Task.Wait(TimeSpan.FromSeconds(30));
            return FakeWeb.JsonAnswer("""{"artists":[]}""");
        });
        rig.Runtime.Reply = args => args[^1].Contains("/results?", StringComparison.Ordinal)
            ? ["""{"entries":[{"id":"UCdessar","title":"Dessar"}]}"""] : ["""{"entries":[{"id":"OLAK5uyRed","title":"Red Alert"}]}"""];
        var completing = new List<bool>();
        await foreach (var step in rig.Catalog.OpenStepsAsync(new DiscographyArtist("Dessar"), new(), false, null, default))
        {
            Assert.That(step.Releases.Select(r => r.Id), Is.EqualTo(new[] { "OLAK5uyRed" }));
            completing.Add(step.Completing);
            answer.TrySetResult();
        }

        Assert.That(completing, Is.EqualTo(new[] { true, false }));
        Assert.That(rig.Runtime.Calls, Has.Count.EqualTo(2), "the sources are asked once");
    }
}
