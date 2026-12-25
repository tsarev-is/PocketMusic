using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The rules that find noise in the names of a track: what the safe rules take out, what only the owner may, and the names they leave alone.
/// </summary>
public sealed class TagNoiseTests
{
    private static TidyProposal Propose(string title, string? artist = null, string? album = null, int? track = null, string? fileName = null,
        int? position = null, bool numbered = false, bool vinyl = false, string? comment = null, int? disc = null) =>
        TagNoise.Propose(new TidyInput
        {
            Title = title,
            Artists = artist is null ? [] : [artist],
            Album = album,
            TrackNumber = track,
            DiscNumber = disc,
            FileName = fileName,
            Position = position,
            AlbumNumbered = numbered,
            AlbumVinyl = vinyl,
            Comment = comment,
        });

    [TestCase("01 - Пачка сигарет", "Кино", 1, "Пачка сигарет")]
    [TestCase("01. Karma Police", "Radiohead", 1, "Karma Police")]
    [TestCase("06_Karma Police", "Radiohead", 6, "Karma Police")]
    [TestCase("(03) Группа крови", "Кино", 3, "Группа крови")]
    [TestCase("[12] Song", "Artist", 12, "Song")]
    [TestCase("09 – Звезда по имени Солнце", "Кино", 9, "Звезда по имени Солнце")]
    public void ANumberThatRepeatsTheTrackNumberGoes(string title, string artist, int track, string expected)
    {
        var proposal = Propose(title, artist, track: track);

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.Title, Is.EqualTo(expected));
            Assert.That(proposal.Reasons, Is.EqualTo(TidyReason.TrackNumber));
            Assert.That(proposal.HasDoubt, Is.False);
        });
    }

    [TestCase("1.Kla$ x kraenkova - Черный гранит", "1.Kla$, kraenkova", "Черный гранит")]
    [TestCase("Artist feat. Guest - Song", "Artist & Guest", "Song")]
    [TestCase("Artist x Stranger - Song", "Artist", null)]
    public void AJointCreditInFrontOfTheTitleGoesWhenAllItsNamesAreOfTheTrack(string title, string artist, string? expected) =>
        Assert.That(Propose(title, artist).Sure.Title, Is.EqualTo(expected));

    // «6. Schokk - Бамберг» and «01. Change - live» of SoundCloud, cut at the dash with the number left in the artist.
    [TestCase("Бамберг", "6. Schokk", "Бамберг", "SCHOKK", null, "Schokk", null)]
    [TestCase("live", "01. Change", null, "Aparatba", "Change - live", "Aparatba", null)]
    [TestCase("live", "01. Change", "live", "Aparatba", "Change - live", "Aparatba", "Change - live")]
    public void ANumberLeftInTheArtistOfAnUploadGoesAndASongTakenForAnArtistComesBack(string title, string artist, string? album, string account,
        string? newTitle, string newArtist, string? newAlbum)
    {
        var input = new TidyInput { Title = title, Artists = [artist], Album = album, UploadAccount = account };

        var proposal = TagNoise.Propose(input);

        Assert.That((proposal.Sure.Title, proposal.Sure.Artist, proposal.Sure.Album), Is.EqualTo((newTitle, newArtist, newAlbum)));
        Assert.That(proposal.HasDoubt, Is.False);
        Assert.That(TagNoise.Propose(input with { Album = null, ShownAlbum = title }).Sure.Album, Is.EqualTo(newTitle), "an album the library made of the song alone");
        Assert.That(TagNoise.Propose(input with { UploadAccount = null }).Sure.Artist, Is.Null, "an artist of the owner's own file is not touched");
        Assert.That(TagNoise.Propose(input with { Title = newTitle ?? title, Artists = [newArtist], Album = newAlbum ?? album }).IsUntidy, Is.False, "once is enough");
    }

    [Test]
    public void AnUploadThatNamesSeveralArtistsOrIsCalledLikeItsAccountStays()
    {
        var input = new TidyInput { Title = "Song", Artists = ["1. Fest"], UploadAccount = "Uploader" };

        Assert.That(TagNoise.Propose(input).Sure.Artist, Is.EqualTo("Fest"));
        Assert.That(TagNoise.Propose(input with { Credits = ["1. Fest", "Guest"] }).Sure.Artist, Is.Null);
        Assert.That(TagNoise.Propose(input with { UploadAccount = "1. FEST" }).Sure.Artist, Is.Null);
    }

    [TestCase("50 Cent")]
    [TestCase("03 Greedo")]
    [TestCase("1.Kla$")]
    [TestCase("2 Chainz")]
    [TestCase("0dB")]
    public void AnArtistWhoseNameBeginsWithANumberStays(string artist) =>
        Assert.That(TagNoise.Propose(new TidyInput { Title = "live", Artists = [artist], UploadAccount = "Uploader" }).Sure.Artist, Is.Null);

    [Test]
    public void ANumberThatRepeatsTheFileOrderOrTheFileNameGoesWithoutATrackNumber()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Propose("03 - Song", "Artist", position: 3).Sure.Title, Is.EqualTo("Song"), "the third file of its album");
            Assert.That(Propose("03. Song", "Artist", fileName: "03 Song.mp3").Sure.Title, Is.EqualTo("Song"), "the number of the file name");
            Assert.That(Propose("1-02 Song", "Artist", track: 2, disc: 1).Sure.Title, Is.EqualTo("Song"), "the disc and the track");
        });
    }

    [Test]
    public void ANumberTakenOutBecomesTheTrackNumberOfAnAlbumThatHasNone()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Propose("03 - Song", "Artist", album: "Album", position: 3).Sure.TrackNumber, Is.EqualTo(3));
            Assert.That(Propose("03 - Song", "Artist", album: "Album", track: 3).Sure.TrackNumber, Is.Null, "the tag has it");
            Assert.That(Propose("03 - Song", "Artist", position: 3).Sure.TrackNumber, Is.Null, "no album to be a number of");
            Assert.That(Propose("03 - Song", "Artist", album: "YouTube", position: 3).Sure.TrackNumber, Is.Null, "nor is this one an album");
        });
    }

    [Test]
    public void ABareSpaceAfterTheNumberCountsOnlyInAnAlbumNumberedSo()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Propose("1 Song", "Artist", track: 1, numbered: true).Sure.Title, Is.EqualTo("Song"));
            Assert.That(Propose("1 Song", "Artist", track: 1).IsUntidy, Is.False, "one title alone may well start with a number");
        });
    }

    [Test]
    public void TheSidesOfARecordGoWhenTheAlbumHasThem()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Propose("A1 Intro", "Artist", vinyl: true).Sure.Title, Is.EqualTo("Intro"));
            Assert.That(Propose("B2 - Outro", "Artist", vinyl: true).Sure.Title, Is.EqualTo("Outro"));
            var alone = Propose("A1 Intro", "Artist");
            Assert.That((alone.Sure.Title, alone.Full.Title), Is.EqualTo(((string?)null, "Intro")), "a single title only offers it");
        });
    }

    [Test]
    public void ANumberThatRepeatsNothingIsOnlyOffered()
    {
        var proposal = Propose("05 - Song", "Artist", track: 2);

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.IsEmpty, Is.True);
            Assert.That(proposal.Full.Title, Is.EqualTo("Song"));
            Assert.That(proposal.HasDoubt, Is.True);
        });
    }

    [TestCase("Кино - Пачка сигарет", "Кино", "Пачка сигарет")]
    [TestCase("Кино — Группа крови", "Кино", "Группа крови")]
    [TestCase("Kino - Пачка сигарет", "Кино", "Пачка сигарет")]
    [TestCase("Radiohead_-_Karma_Police", "Radiohead", "Karma Police")]
    [TestCase("Radiohead -- Creep", "Radiohead", "Creep")]
    [TestCase("01 - Radiohead - Creep", "Radiohead", "Creep")]
    [TestCase("Би-2 - Полковнику никто не пишет", "Би-2", "Полковнику никто не пишет")]
    public void TheArtistOfTheTagsGoesFromTheTitle(string title, string artist, string expected)
    {
        var proposal = Propose(title, artist, track: 1);

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.Title, Is.EqualTo(expected));
            Assert.That(proposal.Reasons.HasFlag(TidyReason.ArtistInTitle), Is.True);
        });
    }

    [Test]
    public void TheArtistOfAJointCreditOrOfTheAlbumGoesToo()
    {
        var joint = TagNoise.Propose(new TidyInput { Title = "Artist A & Artist B - Song", Artists = ["Artist A", "Artist B"] });
        var album = TagNoise.Propose(new TidyInput { Title = "Various - Song", Artists = ["Singer"], AlbumArtist = "Various" });

        Assert.Multiple(() =>
        {
            Assert.That(joint.Sure.Title, Is.EqualTo("Song"));
            Assert.That(album.Sure.Title, Is.EqualTo("Song"));
        });
    }

    [Test]
    public void WithoutAnArtistTheDashIsOnlyOffered()
    {
        var proposal = Propose("Земфира - Искала");

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.IsEmpty, Is.True, "a title may have a dash of its own");
            Assert.That((proposal.Full.Title, proposal.Full.Artist), Is.EqualTo(("Искала", "Земфира")));
        });
    }

    [Test]
    public void TheTitleInTheArtistGoesBackToTheTitle()
    {
        var fromFile = Propose("Кино - Пачка сигарет", "Кино - Пачка сигарет", fileName: "Кино - Пачка сигарет.mp3");
        var sameTitle = Propose("Creep", "Radiohead - Creep");

        Assert.Multiple(() =>
        {
            Assert.That((fromFile.Sure.Title, fromFile.Sure.Artist), Is.EqualTo(("Пачка сигарет", "Кино")));
            Assert.That(fromFile.Reasons, Is.EqualTo(TidyReason.TitleInArtist));
            Assert.That((sameTitle.Sure.Title, sameTitle.Sure.Artist), Is.EqualTo(((string?)null, "Radiohead")));
        });
    }

    [TestCase("karma_police.mp3", "karma police")]
    [TestCase("Karma Police.flac", "Karma Police")]
    [TestCase("06_karma_police", "karma police")]
    public void TheNameOfTheFileLosesItsExtensionAndUnderscores(string title, string expected) =>
        Assert.That(Propose(title, "Radiohead", track: 6).Sure.Title, Is.EqualTo(expected));

    [TestCase("Creep (Official Video)", "Creep")]
    [TestCase("Creep [Official Audio]", "Creep")]
    [TestCase("Creep (Official Music Video) [4K]", "Creep")]
    [TestCase("Creep (Lyrics)", "Creep")]
    [TestCase("Creep (Lyric Video)", "Creep")]
    [TestCase("Creep HQ", "Creep")]
    [TestCase("Creep 320 kbps", "Creep")]
    [TestCase("Creep [320 kbps]", "Creep")]
    [TestCase("Creep - Official Video", "Creep")]
    [TestCase("Hold Me In Your Arms [4K Remaster]", "Hold Me In Your Arms")]
    [TestCase("Группа крови (Official Audio)", "Группа крови")]
    [TestCase("Группа крови (клип)", "Группа крови")]
    [TestCase("Группа крови (текст песни)", "Группа крови")]
    [TestCase("Группа крови (премьера клипа 2019)", "Группа крови")]
    public void TheJunkOfADownloadGoes(string title, string expected)
    {
        var proposal = Propose(title, "Artist");

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.Title, Is.EqualTo(expected));
            Assert.That(proposal.Reasons, Is.EqualTo(TidyReason.DownloadNoise));
        });
    }

    [Test]
    public void ExplicitIsOnlyOffered()
    {
        var proposal = Propose("Song [Explicit]", "Artist");

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.IsEmpty, Is.True, "an explicit cut may be the version the owner keeps");
            Assert.That(proposal.Full.Title, Is.EqualTo("Song"));
        });
    }

    [TestCase("Song (zaycev.net)", "Song")]
    [TestCase("Song [www.muzofond.fm]", "Song")]
    [TestCase("Song - zaycev.net", "Song")]
    [TestCase("Song | muzofond", "Song")]
    [TestCase("Song (Скачано с zaycev.net)", "Song")]
    [TestCase("Song vk.com/club123", "Song")]
    public void SitesGoFromTheTitle(string title, string expected)
    {
        var proposal = Propose(title, "Artist");

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.Title, Is.EqualTo(expected));
            Assert.That(proposal.Reasons, Is.EqualTo(TidyReason.Watermark));
        });
    }

    [Test]
    public void SitesGoFromTheArtistTheAlbumAndTheComment()
    {
        var artist = Propose("Пачка сигарет", "Кино (www.zaycev.net)");
        var album = Propose("Пачка сигарет", "Кино", album: "Группа крови [muzofond.fm]");
        var siteAlbum = Propose("Пачка сигарет", "Кино", album: "zaycev.net");
        var comment = Propose("Пачка сигарет", "Кино", comment: "Скачано с zaycev.net");
        var mixed = Propose("Пачка сигарет", "Кино", comment: "Любимая песня vk.com/club123");

        Assert.Multiple(() =>
        {
            Assert.That(artist.Sure.Artist, Is.EqualTo("Кино"));
            Assert.That(album.Sure.Album, Is.EqualTo("Группа крови"));
            Assert.That(siteAlbum.Sure.ClearAlbum, Is.True);
            Assert.That(comment.Sure.ClearComment, Is.True);
            Assert.That(mixed.Sure.Comment, Is.EqualTo("Любимая песня"));
            Assert.That(new[] { artist, album, siteAlbum, comment, mixed }.Select(p => p.Reasons), Is.All.EqualTo(TidyReason.Watermark));
        });
    }

    [TestCase("Unknown Album")]
    [TestCase("unknown")]
    [TestCase("Неизвестный альбом")]
    [TestCase("YouTube")]
    [TestCase("Без альбома")]
    public void AnAlbumThatNamesNoAlbumGoes(string album)
    {
        var proposal = Propose("Song", "Artist", album: album);

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.ClearAlbum, Is.True);
            Assert.That(proposal.Reasons, Is.EqualTo(TidyReason.JunkAlbum));
        });
    }

    [TestCase("Song (Remix)")]
    [TestCase("Song (Live)")]
    [TestCase("Song (Acoustic)")]
    [TestCase("Song (Radio Edit)")]
    [TestCase("Song (Remastered 2011)")]
    [TestCase("Song (feat. Guest)")]
    [TestCase("Love Story (Taylor's Version)")]
    [TestCase("Hey Jude - Remastered 2009")]
    [TestCase("Song - Live at Wembley")]
    [TestCase("Группа крови (концертная версия)")]
    [TestCase("Song (Extended Mix)")]
    public void AVersionIsPartOfTheName(string title) => Assert.That(Propose(title, "Artist", track: 1).IsUntidy, Is.False);

    [TestCase("99 Problems", "Jay-Z", 2)]
    [TestCase("1979", "The Smashing Pumpkins", 5)]
    [TestCase("Song 2", "Blur", 2)]
    [TestCase("7 Rings", "Ariana Grande", 7)]
    [TestCase("4 Minutes", "Madonna", 4)]
    [TestCase("2 + 2 = 5", "Radiohead", 1)]
    [TestCase("22", "Taylor Swift", 22)]
    [TestCase("1-800-273-8255", "Logic", 1)]
    [TestCase("1. Allegro", "Vivaldi", 5)]
    [TestCase("Пачка сигарет", "Кино", 1)]
    [TestCase("Группа крови", "Кино", 1)]
    [TestCase("T.N.T.", "AC/DC", 1)]
    [TestCase("AC/DC – T.N.T.", "Hayseed Dixie", 1)]
    [TestCase("Izzo (H.O.V.A.)", "Jay-Z", 1)]
    [TestCase("Mr. Blue Sky", "Electric Light Orchestra", 1)]
    [TestCase("Полковнику никто не пишет", "Би-2", 1)]
    [TestCase("St. Anger", "Metallica", 1)]
    [TestCase("Part 1 - Intro", "Artist", 1)]
    [TestCase("B.Y.O.B.", "System of a Down", 1)]
    [TestCase("Sk8er Boi", "Avril Lavigne", 1)]
    public void CleanNamesStayClean(string title, string artist, int track)
    {
        var proposal = Propose(title, artist, track: track, fileName: $"{track:D2} {title}.mp3", position: track);

        Assert.Multiple(() =>
        {
            Assert.That(proposal.IsUntidy, Is.False, $"{artist} - {title}");
            Assert.That(proposal.Reasons, Is.EqualTo(TidyReason.None));
        });
    }

    [TestCase("Music")]
    [TestCase("Группа крови")]
    [TestCase("1979")]
    [TestCase("Live at Wembley")]
    public void RealAlbumsStay(string album) => Assert.That(Propose("Song", "Artist", album: album).IsUntidy, Is.False);

    [TestCase("will.i.am")]
    [TestCase("Jay-Z")]
    [TestCase("AC/DC")]
    [TestCase("Ke$ha")]
    [TestCase("Mr.Kitty")]
    public void ArtistsWithDotsAndDashesStay(string artist) => Assert.That(Propose("Song", artist).IsUntidy, Is.False);

    [Test]
    public void NothingIsLeftEmpty()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Propose("(Official Video)", "Artist").IsUntidy, Is.False, "the junk is all there is");
            Assert.That(Propose("zaycev.net", "Artist").IsUntidy, Is.False);
            Assert.That(Propose("Artist - ", "Artist").IsUntidy, Is.False);
        });
    }

    [Test]
    public void SeveralKindsOfNoiseGoTogether()
    {
        var proposal = Propose("02. Кино - Пачка сигарет (Official Video) [zaycev.net]", "Кино", album: "Unknown Album", track: 2);

        Assert.Multiple(() =>
        {
            Assert.That(proposal.Sure.Title, Is.EqualTo("Пачка сигарет"));
            Assert.That(proposal.Sure.ClearAlbum, Is.True);
            Assert.That(proposal.Reasons, Is.EqualTo(TidyReason.TrackNumber | TidyReason.ArtistInTitle | TidyReason.DownloadNoise | TidyReason.Watermark
                | TidyReason.JunkAlbum));
            Assert.That(proposal.HasDoubt, Is.False);
        });
    }

    [TestCase("Track 01", true)]
    [TestCase("Дорожка 3", true)]
    [TestCase("Без названия", true)]
    [TestCase("Karma Police", false)]
    public void AGenericTitleSaysNothingOfTheSong(string title, bool generic) => Assert.That(TagNoise.IsGenericTitle(title), Is.EqualTo(generic));

    [TestCase("1. Allegro")]
    [TestCase("1 - Allegro")]
    [TestCase("1) Allegro")]
    [TestCase("(1) Allegro")]
    [TestCase("1. Molto allegro")]
    [TestCase("1. Langsam")]
    [TestCase("1. Sehr lebhaft")]
    [TestCase("1. Très vif")]
    [TestCase("1. Аллегро")]
    [TestCase("1. Kyrie")]
    public void TheNumberOfAMovementIsNotEvenOffered(string title)
    {
        foreach (var numbered in new[] { false, true })
        {
            foreach (var track in new int?[] { null, 1, 5 })
            {
                var proposal = TagNoise.Propose(new TidyInput
                {
                    Title = title, Artists = ["Artist"], Album = "Album", TrackNumber = track, FileName = "1. x.mp3", Position = 1, AlbumNumbered = numbered,
                });
                Assert.That(proposal.IsUntidy, Is.False, $"{title}, {numbered}, {track}");
            }
        }
    }

    [Test]
    public void ANumberThatMayBeThePlaceOfTheSongIsAQuestionForTheOwner()
    {
        var proposal = TagNoise.Propose(new TidyInput { Title = "1. Song", Artists = ["Artist"], Album = "Album", TrackNumber = 1, FileName = "1. x.mp3" });
        Assert.That((proposal.Sure.Title, proposal.Full.Title), Is.EqualTo(((string?)null, "Song")));
    }

    [TestCase("01. Song", false)]
    [TestCase("1. Song", true)]
    public void ANumberWithEvidenceOfItsOwnGoes(string title, bool numbered) =>
        Assert.That(TagNoise.Propose(new TidyInput { Title = title, Artists = ["Artist"], Album = "Album", TrackNumber = 1, AlbumNumbered = numbered }).Sure.Title, Is.EqualTo("Song"));

    [TestCase("\u0661 - Song")]
    [TestCase("\uff11\uff12. Song")]
    [TestCase("A\u0661 Song")]
    public void DigitsOfOtherScriptsAreLetters(string title)
    {
        Assert.That(TagNoise.Propose(new TidyInput { Title = title, Artists = ["Artist"], FileName = title + ".mp3", TrackNumber = 1 }).IsUntidy, Is.False);
        Assert.That(TagNoise.NumberAtStart(title), Is.Null);
    }
}
