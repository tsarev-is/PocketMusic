using System.Text.Json;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Discography;

public sealed class EditionAndCandidateTests
{
    internal static DiscographyEdition Edition(int count = 12, string id = "edition", string title = "OK Computer", string group = "group") =>
        new(id, group, title, "Radiohead", "1997-05-21", "GB", true,
            Enumerable.Range(1, count).Select(i => new DiscographyTrack(i, 1, i, "Track " + i, 120_000L + i * 10_000, id + "-recording-" + i)).ToList(),
            "a74b1b7f-71a5-4011-9441-d0b5e4122711", ReleaseTypes.Album);

    internal static AlbumCopy Copy(DiscographyEdition edition, string id, IEnumerable<DiscographyTrack>? tracks = null,
        AudioFormat? format = null, double officiality = 1, double availability = 1) =>
        new(id, edition.Title, edition.Artist,
            (tracks ?? edition.Tracks).Select((t, i) => new AlbumCopyTrack(i + 1, id + "_" + t.Position, t.Title, t.DurationMs)).ToList(),
            officiality, format, Availability: availability);

    [Test]
    public void OriginalUsesEarliestOfficialDateAndMostCommonRecordingSequenceAtATie()
    {
        var original = Edition(id: "b-original");
        var remaster = Edition(id: "2017", title: "OK Computer Remastered") with { Date = "2017" };
        var bootleg = Edition(id: "bootleg") with { Official = false, Date = "1996" };
        var deluxe = Edition(15, "a-deluxe", "OK Computer Deluxe");
        var secondPressing = original with { Id = "c-another-copy" };
        var undated = Edition(id: "undated") with { Date = "" };
        var editions = new[] { remaster, bootleg, deluxe, secondPressing, original, undated };

        Assert.Multiple(() =>
        {
            Assert.That(DiscographyMatching.SelectEdition(editions, null), Is.EqualTo(original));
            Assert.That(DiscographyMatching.SelectEdition(editions, deluxe.Id), Is.EqualTo(deluxe));
        });
    }

    [Test]
    public async Task DeluxeRecordingsCountForTheOriginalAndAPartialEditionDoesNotCountAsComplete()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var original = Edition();
        var deluxe = original with { Id = "deluxe", Title = "OK Computer Deluxe",
            Tracks = [.. original.Tracks, .. Edition(15, "deluxe").Tracks.Skip(12)] };

        await rig.SeedAlbumAsync(deluxe, 12);
        var entireOriginal = await rig.Downloads.PresenceAsync(original);
        var partialDeluxe = await rig.Downloads.PresenceAsync(deluxe);

        Assert.Multiple(() =>
        {
            Assert.That(entireOriginal.Complete, Is.True);
            Assert.That(entireOriginal.Format, Is.EqualTo("MP3 320"));
            Assert.That(partialDeluxe.Complete, Is.False);
            Assert.That((partialDeluxe.Tracks.Count, partialDeluxe.Total), Is.EqualTo((12, 15)));
        });
    }

    [Test]
    public async Task UntaggedNearMatchNeedsReviewUntilBoundAndStillChecksDurations()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = await ImportUntaggedAsync(rig, "OK Computer (Remastered)");
        edition = edition with
        {
            Tracks = [edition.Tracks[0], edition.Tracks[1] with { DurationMs = edition.Tracks[1].DurationMs + 3100 }],
        };

        var unclear = await rig.Downloads.PresenceAsync(edition);
        Assert.Multiple(() =>
        {
            Assert.That(unclear.Tracks, Is.Empty);
            Assert.That(unclear.Review, Is.Not.Null);
        });
        await rig.Store.BindAsync(unclear.Review!, edition);
        var confirmed = await rig.Downloads.PresenceAsync(edition);
        Assert.Multiple(() =>
        {
            Assert.That(confirmed.Review, Is.Null);
            Assert.That(confirmed.Tracks.Keys, Is.EqualTo(new[] { 1 }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task BindingALikedUntaggedAlbumPreservesItsLike(bool groupAlreadyExists)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = await ImportUntaggedAsync(rig, "OK Computer");
        var review = (await rig.Downloads.PresenceAsync(edition)).Review;
        Assert.That(review, Is.Not.Null);
        var release = review!.Id;
        var localGroup = await rig.Work.Library.Writer.ExecuteAsync(c =>
        {
            var artist = c.Scalar<long>("SELECT album_artist_id FROM release WHERE id=@release", ("@release", release));
            var id = c.Insert("INSERT INTO release_group (local_key,title) VALUES(@key,'OK Computer')",
                ("@key", LibraryIndexer.LocalReleaseGroupKey(artist, "ok computer")));
            c.Execute("UPDATE release SET release_group_id=@group WHERE id=@release", ("@group", id), ("@release", release));
            c.Execute("""
                INSERT INTO feedback (target_type,target_id,kind,created_at_utc,surface)
                VALUES ('release_group',@group,'like',0,'library')
                """, ("@group", id));
            return id;
        });
        if (groupAlreadyExists)
            await rig.Store.ChooseEditionAsync(edition);

        Assert.That(await rig.Store.BindAsync(review, edition), Is.True);
        var library = rig.Work.Library;
        var paths = library.Read(c => c.Query("SELECT path FROM file ORDER BY id", r => r.GetString(0)));
        foreach (var path in paths)
        {
            var tags = library.Tags.Read(path, ContainerSniffer.Sniff(path));
            Assert.That((tags.ReleaseMbid, tags.ReleaseGroupMbid), Is.EqualTo((edition.Id, edition.GroupId)));
            await library.IndexAsync(path, tags);
        }
        var present = await rig.Downloads.PresenceAsync(edition);
        Assert.That(present.Review, Is.Null);
        Assert.That(present.Complete, Is.True);
        Assert.That(library.Read(c => c.Query("SELECT DISTINCT release_id FROM track WHERE state='active'", r => r.GetInt64(0))),
            Is.EqualTo(new[] { release }));
        Assert.That(present.Tracks.Values.Select(t => t.Id), Is.EquivalentTo(review.Tracks.Select(t => t.Id)));
        var likedGroup = rig.Work.Library.Read(c => c.Scalar<long>("""
            SELECT g.id FROM release_group g JOIN feedback f ON f.target_id=g.id
            WHERE g.mbid=@mbid AND f.target_type='release_group' AND f.kind='like'
            """, ("@mbid", edition.GroupId)));
        Assert.That(likedGroup, groupAlreadyExists ? Is.Not.EqualTo(localGroup).And.Positive : Is.EqualTo(localGroup));
        Assert.That(await rig.Store.BindAsync(review!, edition), Is.False);
    }

    [Test]
    public async Task BindingReportsAnUnavailableFileBeforeChangingTheAlbum()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = await ImportUntaggedAsync(rig, "OK Computer");
        var album = (await rig.Downloads.PresenceAsync(edition)).Review!;
        var library = rig.Work.Library;
        var paths = library.Read(c => c.Query("SELECT path FROM file ORDER BY id", r => r.GetString(0)));
        File.Delete(paths[1]);

        Assert.That(await rig.Store.BindAsync(album, edition), Is.False);
        Assert.That((await rig.Downloads.PresenceAsync(edition)).Review?.Id, Is.EqualTo(album.Id));
        Assert.That(library.Tags.Read(paths[0], ContainerSniffer.Sniff(paths[0])).ReleaseMbid, Is.Null);
    }

    private static async Task<DiscographyEdition> ImportUntaggedAsync(DiscographyRig rig, string title)
    {
        for (var i = 1; i <= 2; i++)
            await rig.Metadata.ImportAsync($"Track {i}", "Radiohead", title, trackNo: i, source: ProvenanceSource.LocalScan);
        var local = (await rig.Store.CollectionAsync("Radiohead")).Single();
        var edition = Edition(2, "3e5a8f0c-1b6c-4b6e-9b0e-6a2f7c1d9e01", group: "b1392450-e666-3926-a536-22c65f834433");
        return edition with { Tracks = edition.Tracks.Select((track, i) => track with { DurationMs = local.Tracks[i].DurationMs }).ToList() };
    }

    [Test]
    public async Task AnUnderreportedOpusBitrateUsesTheStoredFileSizeAndDuration()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var edition = Edition(1) with { Tracks = [new(1, 1, 1, "Track 1", 232421, "recording")] };
        await rig.SeedAlbumAsync(edition, 1);
        await rig.Work.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE file SET codec='opus', bitrate=16, size=3786729"));

        Assert.That((await rig.Downloads.PresenceAsync(edition)).Format, Is.EqualTo("Opus 130"));
    }

    [TestCase("Live")]
    [TestCase("Cover")]
    public void MatchingRequiresTheVersionOfTheEditionEvenAtTheSameLength(string version)
    {
        var studio = Edition(1);
        var track = studio.Tracks.Single();
        var other = studio with { Tracks = [track with { Title = $"{track.Title} ({version})" }] };
        var marked = Copy(other, "marked");
        Assert.That(DiscographyMatching.Rank(studio, [marked]), Is.Empty);
        var linked = studio with { Tracks = [track with { VideoId = marked.Tracks.Single().Id }] };
        Assert.That(DiscographyMatching.Rank(linked, [marked]), Is.Empty);
        var close = marked with { Tracks = [marked.Tracks.Single() with { Title = $"Track 1a ({version})" }] };
        Assert.That(DiscographyMatching.Rank(studio, [close]), Is.Empty);
        Assert.That(DiscographyMatching.Rank(other, [marked]), Has.Count.EqualTo(1));
        Assert.That(DiscographyMatching.Rank(other, [Copy(studio, "studio")]), Is.Empty);
        Assert.That(DiscographyMatching.Rank(studio, [Copy(studio, "new", [track with { Title = track.Title + " (Remastered)" }])]),
            Has.Count.EqualTo(1));
    }

    [Test]
    public void RickAstleyChannelPlaylistCleansOfficialTitlesButStillRejectsWrongDurations()
    {
        var artist = new DiscographyArtist("Rick Astley");
        var match = Result("whenever", "Whenever You Need Somebody");
        Assert.That(match.Select(c => c.Matches.Count), Is.EqualTo(new[] { 9 }));
        Assert.That(match.Single().Matches.Keys, Does.Not.Contain(2));
        Assert.That(Result("hold-me", "Hold Me in Your Arms"), Is.Empty);

        IReadOnlyList<AlbumCandidate> Result(string name, string title)
        {
            var release = MusicBrainzParser.ParseReleasePage(DiscographyRig.Read($"rick-{name}-musicbrainz.json")).Releases[0];
            var edition = DiscographyCatalog.FromMusicBrainz(release, new(name, title, ReleaseTypes.Album), artist, null);
            using var json = JsonDocument.Parse(DiscographyRig.Read($"rick-{name}-playlist.json"));
            var channel = YouTubeDiscography.ParseTracks(json.RootElement);
            return DiscographyMatching.Rank(edition, [new(name, title, artist.Name, channel, 0.8)]);
        }
    }

    [TestCase("whenever", "Whenever You Need Somebody", 10)]
    [TestCase("hold-me", "Hold Me in Your Arms", 9)]
    public async Task RickAstleyAlbumAudioMatchesKnownPressingsWithoutAcceptingDifferentRecordings(string name, string title, int coverage)
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(Metadata.FakeWeb.Path("/ws/2/release"), DiscographyRig.Read($"rick-{name}-musicbrainz.json"));
        var artist = new DiscographyArtist("Rick Astley");
        var editions = await rig.Catalog.EditionsAsync(artist, new(name, title, ReleaseTypes.Album), null, true, default);
        var edition = editions[0];
        var tracks = JsonSerializer.Deserialize(DiscographyRig.Read($"rick-{name}-audio.json"),
            DiscographyJson.Default.IReadOnlyListAlbumCopyTrack)!;
        var copy = new AlbumCopy(name, title, artist.Name, tracks, 1, IsPlaylist: false);
        var candidate = DiscographyMatching.Rank(edition, [copy]).Single();

        Assert.That(candidate.Matches, Has.Count.EqualTo(coverage));
        if (name == "hold-me")
        {
            Assert.That(candidate.Matches.Keys, Does.Contain(3).And.Not.Contain(4));
            var request = DiscographyDownloads.Request(new(edition, new(new Dictionary<int, OwnedTrack>(), 10), [candidate]), false);
            Assert.That(request.Children!.Single(t => t.Item.Title == "I Don't Want to Lose Her").Item.ExpectedDurationMs, Is.EqualTo(214_000));
        }
    }

    [Test]
    public void TrackOfACandidateOfAnotherSourceIsNeverGivenAYouTubeAddress()
    {
        var edition = Edition(count: 3);
        var folder = Copy(edition, "peer") with { Source = "Soulseek", IsPlaylist = false };
        var candidate = DiscographyMatching.Rank(edition, [folder]).Single();

        var request = DiscographyDownloads.Request(new(edition, new(new Dictionary<int, OwnedTrack>(), 3), [candidate]), false);

        Assert.That(request.Children!.Select(c => c.Item.Source), Is.All.EqualTo("Soulseek"));
        Assert.That(request.Children!.Select(c => c.Item.Url), Is.All.Null, "a source without a downloader gets no address of another source");
    }

    [Test]
    public void MatchingTheOriginalTracklistIgnoresBonusTracksAndPrefersTheClosestRepeatedTitle()
    {
        var edition = Edition(count: 10);
        var original = Copy(edition, "original");
        var bonus = original.Tracks[0] with { Index = 11, Id = "bonus", DurationMs = original.Tracks[0].DurationMs + 2000 };
        var deluxe = original with { Tracks = [bonus, .. original.Tracks, new(12, "extra", "Bonus Track", 120_000)] };

        var candidate = DiscographyMatching.Rank(edition, [deluxe]).Single();
        Assert.That(candidate.Matches.Count, Is.EqualTo(edition.Tracks.Count));
        Assert.That(candidate.Matches[1].Id, Is.EqualTo(original.Tracks[0].Id));
        Assert.That(DiscographyMatching.AlbumKey("Whenever You Need Somebody (2022 Remaster)"),
            Is.EqualTo(DiscographyMatching.AlbumKey("Whenever You Need Somebody")));
    }

    [Test]
    public void CoverageUsesTracksAndDurationsForATranslatedAlbumTitle()
    {
        using var snapshot = JsonDocument.Parse(DiscographyRig.Read("yt-flat-ok-computer.json"));
        var source = YouTubeDiscography.ParseTracks(snapshot.RootElement);
        var edition = Edition(title: "Окей, компьютер") with
        {
            Tracks = source.Select(t => new DiscographyTrack(t.Index, 1, t.Index, t.Title, t.DurationMs)).ToList(),
        };
        var shortList = new AlbumCopy("8", "OK Computer", edition.Artist, source.Take(8).ToList(), 1);
        var clip = source.Select(t => t.Index == 6 ? t with { DurationMs = t.DurationMs + 19_000 } : t).ToList();
        var album = new AlbumCopy("11", "OK Computer", edition.Artist, clip, 1);

        var ranked = DiscographyMatching.Rank(edition, [shortList, album]);
        Assert.Multiple(() =>
        {
            Assert.That(ranked.Select(r => r.Copy.Id), Is.EqualTo(new[] { "11" }));
            Assert.That(ranked[0].Matches, Has.Count.EqualTo(11));
            Assert.That(ranked[0].Matches, Does.Not.ContainKey(6));
            Assert.That(ranked[0].DurationsMatched, Is.EqualTo(11));
            Assert.That(ranked[0].Estimate([1]), Is.EqualTo(284_000 * 20L));
        });
    }

    [Test]
    public void StageTwoOrdersOfficialityThenQualityThenAvailabilityAndKeepsUnknownFormat()
    {
        var edition = Edition();
        var ranked = DiscographyMatching.Rank(edition,
        [
            Copy(edition, "unofficial", officiality: 0.8, format: new("mp3", 320)),
            Copy(edition, "lossless", format: new("flac", null)),
            Copy(edition, "unknown"),
            Copy(edition, "opus", format: new("opus", 160), availability: 0.9),
            Copy(edition, "aac", format: new("aac", 256)),
        ]);
        Assert.That(ranked.Where(c => c.Copy.Format is not null).Select(c => c.Copy.Id),
            Is.EqualTo(new[] { "aac", "opus", "lossless", "unofficial" }));
        Assert.That(ranked.Select(c => c.Copy.Id), Is.EqualTo(new[] { "aac", "opus", "unknown", "lossless", "unofficial" }));
        Assert.That(DiscographyMatching.DurationMatches(100_000, 103_000), Is.True);
    }

    [TestCase("Cosmo's Factory (DCC GZS-1031)", "Cosmo's Factory", true)]
    [TestCase("Chronicle Vol. 2 [CCGCD-23-2]", "Chronicle Vol. 2", true)]
    [TestCase("Trilogy (Live 1971)", "Trilogy", false)]
    [TestCase("Songs (Part-2)", "Songs", false)]
    public void TheNumberOfTheLabelIsNotPartOfTheTitleOfAnAlbum(string written, string title, bool same) =>
        Assert.That(DiscographyMatching.AlbumKey(written) == DiscographyMatching.AlbumKey(title), Is.EqualTo(same));
}
