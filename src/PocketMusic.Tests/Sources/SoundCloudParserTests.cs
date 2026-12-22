using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;

namespace PocketMusic.Tests.Sources;

/// <summary>
/// The answers of api-v2 read from the recorded files: tracks, accounts, releases, the policies of SoundCloud, the choice of the stream.
/// </summary>
public sealed class SoundCloudParserTests
{
    private static SoundCloudPage<SoundCloudTrack> Tracks(string fixture) => SoundCloudParser.Page(SoundCloudFixtures.Read(fixture), SoundCloudParser.Track);

    [Test]
    public void SearchOfTracks_GivesEveryTrackWithItsDurationCoverStreamsAndPage()
    {
        var page = Tracks("search-tracks.json");

        Assert.That(page.Items, Has.Count.EqualTo(20));
        Assert.That(page.Total, Is.EqualTo(1102));
        Assert.That(page.HasMore, Is.True);
        var archangel = page.Items.Single(t => t.Id == 161335611);
        Assert.Multiple(() =>
        {
            Assert.That(archangel.Title, Is.EqualTo("Archangel"));
            Assert.That(archangel.User!.Username, Is.EqualTo("Burial Uk"));
            Assert.That(archangel.DurationMs, Is.EqualTo(242542), "the full duration, not the duration of a snippet");
            Assert.That(archangel.ArtworkUrl, Does.StartWith("https://i1.sndcdn.com/artworks-"));
            Assert.That(archangel.PermalinkUrl, Is.EqualTo("https://soundcloud.com/burial-uk-1/archangel"));
            Assert.That(archangel.Policy, Is.EqualTo(SoundCloudPolicy.Monetize));
            Assert.That(archangel.Transcodings.Select(t => t.Preset), Is.EqualTo(new[] { "aac_160k", "aac_96k", "abr_sq" }));
            Assert.That(archangel.OriginalOnSite, Is.True, "the uploader allowed the download of the original");
            Assert.That(archangel.Restriction, Is.EqualTo(SourceRestriction.None));
            Assert.That(archangel.BestStream!.Preset, Is.EqualTo("aac_160k"));
        });
    }

    [Test]
    public void TrackResult_HasTheSourceTheFormatThePageAndThePictureInTheSizeOfTheRows()
    {
        var track = Tracks("search-tracks.json").Items.Single(t => t.Id == 161335611);

        var raw = SoundCloudResults.Track(track);

        Assert.Multiple(() =>
        {
            Assert.That(raw.Kind, Is.EqualTo(RawKind.Track));
            Assert.That(raw.Ref, Is.EqualTo("SoundCloud:161335611"));
            Assert.That(raw.Artists, Is.EqualTo(new[] { "Burial Uk" }));
            Assert.That(raw.ArtistIsChannel, Is.True);
            Assert.That(raw.ArtistId, Is.EqualTo("107167738"));
            Assert.That(raw.DurationMs, Is.EqualTo(242542));
            Assert.That(raw.Format, Is.EqualTo(new AudioFormat("aac", 160)));
            Assert.That(raw.PageUrl, Is.EqualTo("https://soundcloud.com/burial-uk-1/archangel"));
            Assert.That(raw.ThumbnailUrl, Does.EndWith("-t300x300.jpg"));
            Assert.That(raw.OriginalOnSite, Is.True);
            Assert.That(raw.Restriction, Is.EqualTo(SourceRestriction.None));
        });
    }

    [Test]
    public void GoPlusTrack_IsOnlyBySubscriptionAndHasNoFormat()
    {
        var track = SoundCloudParser.Track(SoundCloudFixtures.Read("track-snip.json"));

        Assert.Multiple(() =>
        {
            Assert.That(track.Policy, Is.EqualTo(SoundCloudPolicy.Snip));
            Assert.That(track.DurationMs, Is.EqualTo(199001), "the full duration of the track");
            Assert.That(track.Transcodings.All(t => t.Snipped), Is.True);
            Assert.That(track.Restriction, Is.EqualTo(SourceRestriction.SubscriptionOnly));
            Assert.That(track.BestStream, Is.Null);
            Assert.That(track.PublisherArtist, Is.EqualTo("Drake"));
        });
        var raw = SoundCloudResults.Track(track);
        Assert.That(raw.Restriction, Is.EqualTo(SourceRestriction.SubscriptionOnly));
        Assert.That(raw.Format, Is.Null);
        Assert.That(raw.Artists, Is.EqualTo(new[] { "Drake" }));
        Assert.That(raw.ArtistIsChannel, Is.False);
    }

    [Test]
    public void BlockedTrack_IsUnavailableInTheRegion()
    {
        var track = SoundCloudParser.Track(SoundCloudFixtures.Read("track-block.json"));

        Assert.That(track.Policy, Is.EqualTo(SoundCloudPolicy.Block));
        Assert.That(track.Restriction, Is.EqualTo(SourceRestriction.Region));
        Assert.That(SoundCloudResults.Track(track).Restriction, Is.EqualTo(SourceRestriction.Region));
    }

    [Test]
    public void OldUpload_HasOnlyMp3128AndItsHlsStreamIsChosen()
    {
        var track = SoundCloudParser.Track(SoundCloudFixtures.Read("track-mp3.json"));

        Assert.That(track.Transcodings.Select(t => (t.Preset, t.Protocol)), Is.EqualTo(new[] { ("mp3_1_0", "hls"), ("mp3_1_0", "progressive") }));
        Assert.That(track.BestStream!.Protocol, Is.EqualTo("hls"));
        Assert.That(track.BestStream.Format, Is.EqualTo(new AudioFormat("mp3", 128)));
        Assert.That(SoundCloudFormats.Label(track.BestStream), Is.EqualTo("MP3 128"));
    }

    [Test]
    public void SearchOfAccountsAlbumsAndPlaylists_GivesArtistsAndReleases()
    {
        var users = SoundCloudParser.Page(SoundCloudFixtures.Read("search-users.json"), SoundCloudParser.User).Items;
        var albums = SoundCloudParser.Page(SoundCloudFixtures.Read("search-albums.json"), SoundCloudParser.Playlist).Items;
        var playlists = SoundCloudParser.Page(SoundCloudFixtures.Read("search-playlists.json"), SoundCloudParser.Playlist).Items;

        Assert.That(users, Has.Count.EqualTo(8));
        Assert.That(users.Select(SoundCloudResults.Account).All(r => r.Kind == RawKind.Artist && r.Source == "SoundCloud"), Is.True);
        Assert.That(albums.Select(a => SoundCloudResults.Playlist(a).ReleaseType), Is.EqualTo(new[] { "Album", "Album", "Single", "Compilation" }));
        Assert.That(playlists.Select(p => SoundCloudResults.Playlist(p).ReleaseType).Distinct(), Is.EqualTo(new[] { "Playlist" }));
        Assert.That(albums[0].TrackCount, Is.EqualTo(13));
    }

    [Test]
    public void LongPlaylist_KeepsTheStubsOfItsTail()
    {
        var album = SoundCloudParser.Page(SoundCloudFixtures.Read("user-albums.json"), SoundCloudParser.Playlist).Items
            .First(a => a.TrackCount > 5);

        Assert.That(album.Tracks, Has.Count.EqualTo(album.TrackCount));
        Assert.That(album.Tracks.Count(t => t.IsStub), Is.GreaterThan(0));
    }

    [Test]
    public void AnAnswerWithoutAList_IsAFormatError()
    {
        Assert.Throws<SoundCloudFormatException>(() => SoundCloudParser.Page("{\"data\":[]}", SoundCloudParser.Track));
        Assert.Throws<SoundCloudFormatException>(() => SoundCloudParser.Page("<html>", SoundCloudParser.Track));
        Assert.Throws<SoundCloudFormatException>(() => SoundCloudParser.Track("{\"kind\":\"user\",\"id\":1}"));
    }

    [Test]
    public void ThePageOfTheSite_NamesItsScriptsTheLastFirst()
    {
        var scripts = SoundCloudClient.Scripts(SoundCloudFixtures.Read("home.html"));

        Assert.That(scripts, Has.Count.EqualTo(9));
        Assert.That(scripts[0], Is.EqualTo("https://a-v2.sndcdn.com/assets/55-fea20d8c.js"));
        Assert.That(SoundCloudClient.FindKey(SoundCloudFixtures.Read("app-key.js")), Is.EqualTo(SoundCloudFixtures.Key));
        Assert.That(SoundCloudClient.FindKey(SoundCloudFixtures.Read("app-nokey.js")), Is.Null);
    }
}

/// <summary>
/// The choice of the stream: only the streams SoundCloud gives without an account, by the quality profile; the original never.
/// </summary>
public sealed class SoundCloudFormatTests
{
    private static SoundCloudTranscoding Stream(string preset, string protocol = "hls", bool snipped = false) =>
        new("https://api-v2.soundcloud.com/media/soundcloud:tracks:1/x/" + (snipped ? "preview" : "stream") + "/" + protocol, preset, protocol,
            preset.StartsWith("aac", StringComparison.Ordinal) ? "audio/mp4; codecs=\"mp4a.40.2\"" : preset.StartsWith("abr", StringComparison.Ordinal) ? "audio/mpegurl" : "audio/mpeg",
            snipped);

    private static SoundCloudTrack Track(bool downloadable, params SoundCloudTranscoding[] streams) =>
        new(1, "Track", null, 240_000, null, null, SoundCloudPolicy.Allow, downloadable, downloadable, streams);

    [TestCase(new[] { "aac_160k", "aac_96k", "abr_sq" }, "AAC 160", TestName = "Only AAC: AAC 160")]
    [TestCase(new[] { "aac_96k", "abr_sq" }, "AAC 96", TestName = "Only AAC 96: AAC 96")]
    [TestCase(new[] { "mp3_1_0" }, "MP3 128", TestName = "Only MP3 128: MP3 128")]
    [TestCase(new[] { "aac_96k", "mp3_1_0" }, "AAC 96", TestName = "AAC 96 before MP3 128")]
    [TestCase(new[] { "abr_sq" }, null, TestName = "Only adaptive: nothing")]
    public void TheBestFreeStream(string[] presets, string? expected)
    {
        var track = Track(false, presets.Select(p => Stream(p)).ToArray());

        Assert.That(track.BestStream is { } best ? SoundCloudFormats.Label(best) : null, Is.EqualTo(expected));
    }

    [Test]
    public void OriginalAllowed_TheStreamIsStillChosen()
    {
        var track = Track(true, Stream("aac_160k"), Stream("aac_96k"));

        Assert.That(track.OriginalOnSite, Is.True);
        Assert.That(SoundCloudFormats.Label(track.BestStream!), Is.EqualTo("AAC 160"));
    }

    [Test]
    public void Snippets_AreNeverChosen()
    {
        var track = Track(false, Stream("mp3_0_1", snipped: true), Stream("mp3_0_1", "progressive", snipped: true));

        Assert.That(track.BestStream, Is.Null);
        Assert.That(track.Restriction, Is.EqualTo(SourceRestriction.SubscriptionOnly));
    }

    [Test]
    public void TheChoiceOfTheStream_TakesAacBeforeTheMp3OfAnOldUploadAndHlsBeforeProgressive()
    {
        var track = Track(false, Stream("mp3_1_0", "progressive"), Stream("mp3_1_0"), Stream("aac_96k"));
        var legacy = Track(false, Stream("mp3_1_0", "progressive"), Stream("mp3_1_0"));

        Assert.That(track.BestStream!.Preset, Is.EqualTo("aac_96k"), "AAC 96 is taken before the MP3 128 of an old upload");
        Assert.That((legacy.BestStream!.Preset, legacy.BestStream.IsHls), Is.EqualTo(("mp3_1_0", true)));
        Assert.That(SoundCloudFormats.Label(legacy.BestStream), Is.EqualTo("MP3 128"));
        Assert.That(SoundCloudFormats.FormatId(legacy.BestStream), Is.EqualTo("hls_mp3_1_0"));
    }

    [Test]
    public void TheRanking_NeverPrefersACopyThatCannotBeHad()
    {
        var official = new CopyRank(0.7, new("aac", 160), Restricted: true);
        var reupload = new CopyRank(0.2, new("aac", 96));

        Assert.That(CopyRanking.Instance.Compare(reupload, official), Is.LessThan(0));
    }
}

/// <summary>
/// The officiality of a SoundCloud copy.
/// </summary>
public sealed class SoundCloudOfficialityTests
{
    private static SoundCloudUser Account(string name, bool verified = false, string? fullName = null) => new(1, name, fullName, verified, null, null);

    [TestCase("Burial", true, new string[0], 0.7, TestName = "Verified account: artist account")]
    [TestCase("Hyperdub", true, new[] { "Burial" }, 0.7, TestName = "Verified label account: artist account")]
    [TestCase("Burial", false, new[] { "Burial" }, 0.7, TestName = "Name of the artist: artist account")]
    [TestCase("BURIAL ", false, new[] { "burial" }, 0.7, TestName = "Case and spaces do not matter")]
    [TestCase("Splin", false, new[] { "Сплин" }, 0.7, TestName = "Transliteration: artist account")]
    [TestCase("Ляпис Трубецкой", false, new[] { "Lyapis Trubetskoy" }, 0.7, TestName = "Cyrillic account, Latin artist")]
    [TestCase("Burial Uk", false, new[] { "Burial" }, 0.2, TestName = "Similar name: reupload")]
    [TestCase("uploader 7", false, new[] { "Burial" }, 0.2, TestName = "Another account: reupload")]
    [TestCase("Burial Uk", false, new string[0], 0.2, TestName = "Only the account names the artist: reupload")]
    public void Officiality(string account, bool verified, string[] artists, double expected)
    {
        Assert.That(SoundCloudOfficiality.Of(Account(account, verified), artists), Is.EqualTo(expected));
    }

    [Test]
    public void AnAliasOfTheArtist_MakesTheAccountTheArtists()
    {
        Assert.That(SoundCloudOfficiality.Of(Account("Kode9"), ["Kode9 & The Spaceape", "Kode9"]), Is.EqualTo(0.7));
        Assert.That(SoundCloudOfficiality.Of(Account("dj-x", fullName: "Steve Goodman"), ["Kode9", "Steve Goodman"]), Is.EqualTo(0.7),
            "the full name of the account counts as its name");
    }

    [Test]
    public void ArtistInTheTitle_DecidesForAnUploadWithoutTheLabelsArtist()
    {
        var reupload = SoundCloudResults.Track(new SoundCloudTrack(1, "Burial - Archangel", Account("uploader 3"), 240_000, null, null,
            SoundCloudPolicy.Allow, false, false, []));
        var own = SoundCloudResults.Track(new SoundCloudTrack(2, "Burial - Archangel", Account("Burial"), 240_000, null, null,
            SoundCloudPolicy.Allow, false, false, []));

        Assert.That(reupload.Officiality, Is.EqualTo(SoundCloudOfficiality.Reupload));
        Assert.That(own.Officiality, Is.EqualTo(SoundCloudOfficiality.ArtistAccount));
        Assert.That(SoundCloudOfficiality.Label(own.Officiality), Is.EqualTo("artist_account"));
        Assert.That(SoundCloudOfficiality.Label(reupload.Officiality), Is.EqualTo("reupload"));
    }

    [TestCase("Jay-Z - 99 Problems", "Jay-Z", "99 Problems")]
    [TestCase("blink-182 – Dammit - Live", "blink-182", "Dammit - Live")]
    [TestCase("Burial - Archangel", "Burial", "Archangel")]
    [TestCase("Archangel", "uploader", "Archangel")]
    [TestCase("- - Archangel", "uploader", "- - Archangel")]
    [TestCase("Re-Edit", "uploader", "Re-Edit")]
    // An album uploaded track by track: the number is no part of an artist, and «live» after it is no song.
    [TestCase("01. Change - live", "uploader", "Change - live")]
    [TestCase("10. Peter a Ana - live (bonus)", "uploader", "Peter a Ana - live (bonus)")]
    [TestCase("6. Schokk - Бамберг", "Schokk", "Бамберг")]
    [TestCase("03 - Oasis - Live Forever", "Oasis", "Live Forever")]
    [TestCase("03. Nezabudne", "uploader", "Nezabudne")]
    [TestCase("1. Allegro", "uploader", "1. Allegro")]
    [TestCase("50 Cent - In Da Club", "50 Cent", "In Da Club")]
    [TestCase("Bonobo - Live", "Bonobo", "Live")]
    // Numbers and words that belong to the names.
    [TestCase("03 Greedo - Trap House", "03 Greedo", "Trap House")]
    [TestCase("311 - Amber", "311", "Amber")]
    [TestCase("01. Prince - 1999", "Prince", "1999")]
    [TestCase("01. Rammstein - Radio", "Rammstein", "Radio")]
    [TestCase("01. Prince - 1999 (Remastered 2019)", "Prince", "1999 (Remastered 2019)")]
    [TestCase("01. Rammstein - Radio (Live)", "Rammstein", "Radio (Live)")]
    [TestCase("2. Leprous - Original", "Leprous", "Original")]
    [TestCase("7. Change - Radio Edit", "uploader", "Change - Radio Edit")]
    [TestCase("7. Change - (remastered 2011)", "uploader", "Change - (remastered 2011)")]
    [TestCase("7. Change - live 11111111111111111111111111111111111111111111x", "Change", "live 11111111111111111111111111111111111111111111x")]
    public void TheFirstDashBetweenSpaces_DividesTheArtistFromTheTitle(string text, string artist, string title)
    {
        var track = new SoundCloudTrack(1, text, Account("uploader"), 240_000, null, null, SoundCloudPolicy.Allow, false, false, []);

        Assert.That(SoundCloudResults.Named(track), Is.EqualTo((title, artist)));
    }

    [Test]
    public void AnAlbumWithoutAPictureOfItsOwnShowsThatOfItsFirstTrack()
    {
        static string? Picture(string own) => SoundCloudParser.Playlist(System.Text.Json.JsonDocument.Parse($$"""
            {"kind":"playlist","id":1,"title":"Album","is_album":true,"artwork_url":{{own}},"tracks":[
              {"kind":"track","id":2,"title":"One","artwork_url":null},
              {"kind":"track","id":3,"title":"Two","artwork_url":"https://i1.sndcdn.com/two-large.jpg"}]}
            """).RootElement)!.ArtworkUrl;
        Assert.That(Picture("null"), Is.EqualTo("https://i1.sndcdn.com/two-large.jpg"));
        Assert.That(Picture("\"https://i1.sndcdn.com/own-large.jpg\""), Is.EqualTo("https://i1.sndcdn.com/own-large.jpg"));
    }
}
