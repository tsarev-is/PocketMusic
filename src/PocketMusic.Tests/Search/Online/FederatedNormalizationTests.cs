using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// The cleaning of titles, file names and paths of every source, in Russian and English: a synthetic table
/// (titles of videos and uploads, documents of channels, files of shares).
/// </summary>
public sealed class FederatedNormalizationTests
{
    private const RecordingVersion O = RecordingVersion.Original;

    private static RawResult Raw(string source, string title, string? artist, string? path = null, long? durationMs = 200_000) =>
        new(RawKind.Track, source, Guid.NewGuid().ToString("N")[..12], title, artist is null ? [] : [artist], null, durationMs,
            source is "Soulseek" or "Telegram" ? Officiality.TaggedFile : Officiality.Release) { FilePath = path };

    // Titles of uploads with a known artist: (title, cleaned title, version).
    private static readonly (string Title, string Expected, RecordingVersion Version)[] Titles =
    [
        ("Song (Official Music Video) [4K]", "Song", O),
        ("Creep (Official Audio)", "Creep", O),
        ("Creep [Official Video]", "Creep", O),
        ("Creep (Official HD Video)", "Creep", O),
        ("Creep (Official 4K Video)", "Creep", O),
        ("Creep (Lyrics)", "Creep", O),
        ("Creep (Lyric Video)", "Creep", O),
        ("Creep (Official Lyric Video)", "Creep", O),
        ("Creep (Visualizer)", "Creep", O),
        ("Creep (Official Visualiser)", "Creep", O),
        ("Creep [HD]", "Creep", O),
        ("Creep [HQ]", "Creep", O),
        ("Creep (1080p)", "Creep", O),
        ("Creep (M/V)", "Creep", O),
        ("Creep (Audio)", "Creep", O),
        ("Creep (HD Remastered)", "Creep", O),
        ("Creep (Remastered in 4K)", "Creep", O),
        ("Creep [320 kbps]", "Creep", O),
        ("Creep [MP3]", "Creep", O),
        ("Creep (Free Download)", "Creep", O),
        ("Creep (prod. by Someone)", "Creep", O),
        ("Creep - Official Video", "Creep", O),
        ("Creep | Official Audio", "Creep", O),
        ("Creep - Lyrics", "Creep", O),
        ("Creep #radiohead #90s", "Creep", O),
        ("Creep 🎵🔥", "Creep", O),
        ("\"Creep\"", "Creep", O),
        ("«Creep»", "Creep", O),
        ("NEW: Creep", "Creep", O),
        ("Creep (Live)", "Creep", RecordingVersion.Live),
        ("Creep - Live at Glastonbury 1997", "Creep", RecordingVersion.Live),
        ("Creep (Unplugged)", "Creep", RecordingVersion.Live),
        ("Creep (Acoustic Version)", "Creep", RecordingVersion.Acoustic),
        ("Creep (Remix)", "Creep", RecordingVersion.Remix),
        ("Creep (Club Mix by DJ)", "Creep", RecordingVersion.Remix),
        ("Creep (Radio Edit)", "Creep", RecordingVersion.RadioEdit),
        ("Creep (Extended Mix)", "Creep", RecordingVersion.Extended),
        ("Creep (sped up)", "Creep (sped up)", RecordingVersion.Altered),
        ("Creep (slowed + reverb)", "Creep (slowed + reverb)", RecordingVersion.Altered),
        ("Creep (Nightcore)", "Creep (Nightcore)", RecordingVersion.Altered),
        ("Creep (Cover)", "Creep", RecordingVersion.Cover),
        ("Creep (Instrumental)", "Creep", RecordingVersion.Instrumental),
        ("Creep (Karaoke Version)", "Creep", RecordingVersion.Karaoke),
        ("Creep (Remastered 2009)", "Creep", RecordingVersion.Remaster),
        ("Creep - 2009 Remaster", "Creep", RecordingVersion.Remaster),
        ("Группа крови (Official Audio)", "Группа крови", O),
        ("Группа крови (Официальный клип)", "Группа крови", O),
        ("Группа крови (Официальное видео)", "Группа крови", O),
        ("Группа крови (Официальное аудио)", "Группа крови", O),
        ("Группа крови (Клип)", "Группа крови", O),
        ("Группа крови (Видеоклип)", "Группа крови", O),
        ("Группа крови (Премьера клипа)", "Группа крови", O),
        ("Группа крови (Премьера клипа 2023)", "Группа крови", O),
        ("Группа крови (Премьера песни)", "Группа крови", O),
        ("Группа крови (Текст песни)", "Группа крови", O),
        ("Группа крови (с текстом)", "Группа крови", O),
        ("Группа крови [Аудио]", "Группа крови", O),
        ("Группа крови - Премьера клипа", "Группа крови", O),
        ("Группа крови | Клип", "Группа крови", O),
        ("Группа крови - Текст песни", "Группа крови", O),
        ("Премьера! Группа крови", "Группа крови", O),
        ("ПРЕМЬЕРА КЛИПА: Группа крови", "Группа крови", O),
        ("Новинка | Группа крови", "Группа крови", O),
        ("«Группа крови»", "Группа крови", O),
        ("Группа крови (концерт)", "Группа крови", RecordingVersion.Live),
        ("Группа крови (live, концерт в Лужниках 1990)", "Группа крови", RecordingVersion.Live),
        ("Группа крови (живьём)", "Группа крови", RecordingVersion.Live),
        ("Группа крови (живой звук)", "Группа крови", RecordingVersion.Live),
        ("Группа крови (акустика)", "Группа крови", RecordingVersion.Acoustic),
        ("Группа крови (акустическая версия)", "Группа крови", RecordingVersion.Acoustic),
        ("Группа крови (ремикс)", "Группа крови", RecordingVersion.Remix),
        ("Группа крови (кавер)", "Группа крови", RecordingVersion.Cover),
        ("Группа крови (минус)", "Группа крови", RecordingVersion.Instrumental),
        ("Группа крови (инструментал)", "Группа крови", RecordingVersion.Instrumental),
        ("Группа крови (караоке)", "Группа крови", RecordingVersion.Karaoke),
        ("Группа крови (ускоренная версия)", "Группа крови (ускоренная версия)", RecordingVersion.Altered),
        ("Группа крови (замедленная)", "Группа крови (замедленная)", RecordingVersion.Altered),
        ("Группа крови (ремастер)", "Группа крови", RecordingVersion.Remaster),
        ("Группа крови (расширенная версия)", "Группа крови", RecordingVersion.Extended),
        ("Группа крови (радио версия)", "Группа крови", RecordingVersion.RadioEdit),
        ("Группа крови (радиоверсия)", "Группа крови", RecordingVersion.RadioEdit),
    ];

    private static IEnumerable<TestCaseData> TitleCases() =>
        Titles.Select(t => new TestCaseData(t.Title, t.Expected, t.Version).SetName("Title: " + t.Title));

    [TestCaseSource(nameof(TitleCases))]
    public void TitleOfAnUploadIsCleanedAndItsVersionRead(string title, string expected, RecordingVersion version)
    {
        var copy = ResultNormalizer.Normalize(Raw("YouTubeMusic", title, "Radiohead"));

        Assert.That(copy.Title, Is.EqualTo(expected));
        Assert.That(copy.Version.HasFlag(version), Is.True, $"{title}: {copy.Version}");
        if (version == O)
            Assert.That(copy.Version, Is.EqualTo(O), title);
    }

    // Files of shares and documents of channels: (source, title as tagged, tagged artist, path, title, artist, version).
    private static readonly (string Source, string Title, string? Artist, string Path, string ExpectedTitle, string ExpectedArtist, RecordingVersion Version)[] Files =
    [
        ("Soulseek", "", null, @"Music\Radiohead\In Rainbows (2007) [FLAC]\06 - Reckoner.flac", "Reckoner", "Radiohead", O),
        ("Soulseek", "", null, @"Music\Radiohead - In Rainbows (2007)\06. Reckoner.mp3", "Reckoner", "Radiohead", O),
        ("Soulseek", "", null, @"shared\Radiohead\2007 - In Rainbows\06 Reckoner.mp3", "Reckoner", "Radiohead", O),
        ("Soulseek", "", null, @"@@abcd\Music\Radiohead\In Rainbows\06 - Radiohead - Reckoner.mp3", "Reckoner", "Radiohead", O),
        ("Soulseek", "", null, @"Downloads\Radiohead - Reckoner.mp3", "Reckoner", "Radiohead", O),
        ("Soulseek", "", null, @"Radiohead\In Rainbows [320]\06_Reckoner.mp3", "Reckoner", "Radiohead", O),
        ("Soulseek", "", null, @"Radiohead\In Rainbows {WEB}\1-06 Reckoner.flac", "Reckoner", "Radiohead", O),
        ("Soulseek", "", null, @"Radiohead\In Rainbows\A1 - Reckoner.flac", "Reckoner", "Radiohead", O),
        ("Soulseek", "", null, @"Radiohead\In Rainbows (24bit)\06 - Reckoner (Live).flac", "Reckoner", "Radiohead", RecordingVersion.Live),
        ("Soulseek", "", null, @"Radiohead\Singles\Creep (Acoustic).mp3", "Creep", "Radiohead", RecordingVersion.Acoustic),
        ("Soulseek", "", null, "Music/Radiohead/OK Computer [MP3 320]/04 - Exit Music (For a Film).mp3", "Exit Music (For a Film)", "Radiohead", O),
        ("Soulseek", "", null, @"Музыка\Кино\Группа крови (1988)\01 - Группа крови.mp3", "Группа крови", "Кино", O),
        ("Soulseek", "", null, @"Музыка\Кино - Группа крови (1988) [FLAC]\01. Группа крови.flac", "Группа крови", "Кино", O),
        ("Soulseek", "", null, @"Музыка\Кино - Группа крови.mp3", "Группа крови", "Кино", O),
        ("Soulseek", "", null, @"Музыка\Сплин\Гранатовый альбом\05 - Сплин - Романс.mp3", "Романс", "Сплин", O),
        ("Soulseek", "", null, @"Музыка\ДДТ\Концерты\Что такое осень (концерт).mp3", "Что такое осень", "ДДТ", RecordingVersion.Live),
        ("Soulseek", "", null, @"Альбомы\Земфира\Земфира (1999)\03 - Ариведерчи.flac", "Ариведерчи", "Земфира", O),
        ("Soulseek", "", null, @"flac\Мумий Тролль\Морская (1997)\02 - Утекай.flac", "Утекай", "Мумий Тролль", O),
        ("Soulseek", "Reckoner", "Radiohead", @"Music\Something\track06.mp3", "Reckoner", "Radiohead", O),
        ("Soulseek", "Романс", "Сплин", @"Music\x\05.mp3", "Романс", "Сплин", O),
        ("Telegram", "", null, "Исполнитель - Песня (концерт).mp3", "Песня", "Исполнитель", RecordingVersion.Live),
        ("Telegram", "", null, "Сплин - Романс.mp3", "Романс", "Сплин", O),
        ("Telegram", "", null, "01. Кино - Группа крови.mp3", "Группа крови", "Кино", O),
        ("Telegram", "", null, "Radiohead - Creep (Acoustic).m4a", "Creep", "Radiohead", RecordingVersion.Acoustic),
        ("Telegram", "", null, "Radiohead_-_Creep.mp3", "Creep", "Radiohead", O),
        ("Telegram", "", null, "Ленинград – WWW (live).ogg", "WWW", "Ленинград", RecordingVersion.Live),
        ("Telegram", "", null, "Би-2 — Полковнику никто не пишет (акустика).mp3", "Полковнику никто не пишет", "Би-2", RecordingVersion.Acoustic),
        ("Telegram", "Creep", "Radiohead", "Radiohead - Creep [320].mp3", "Creep", "Radiohead", O),
    ];

    private static IEnumerable<TestCaseData> FileCases() =>
        Files.Select(f => new TestCaseData(f.Source, f.Title, f.Artist, f.Path, f.ExpectedTitle, f.ExpectedArtist, f.Version).SetName("File: " + f.Path));

    [TestCaseSource(nameof(FileCases))]
    public void FileGivesItsTitleArtistAndVersion(string source, string title, string? artist, string path, string expectedTitle, string expectedArtist,
        RecordingVersion version)
    {
        var copy = ResultNormalizer.Normalize(Raw(source, title, artist, path));

        Assert.That(copy.Title, Is.EqualTo(expectedTitle));
        Assert.That(copy.AllArtistNames, Does.Contain(expectedArtist));
        Assert.That(copy.Version.HasFlag(version), Is.True, $"{path}: {copy.Version}");
    }

    [Test]
    public void TheTableHasMoreThanAHundredNames()
    {
        Assert.That(Titles.Length + Files.Length, Is.GreaterThanOrEqualTo(100));
    }

    [Test]
    public void FolderOfTheFileNamesTheAlbum()
    {
        var copy = ResultNormalizer.Normalize(Raw("Soulseek", "", null, @"Music\Radiohead\In Rainbows (2007) [FLAC]\06 - Reckoner.flac"));

        Assert.That(copy.FolderAlbum, Is.EqualTo("In Rainbows"));
        Assert.That(copy.Artists, Is.EqualTo(new[] { "Radiohead" }));
    }

    [Test]
    public void TaggedArtistStaysAndTheFolderIsAnotherField()
    {
        var copy = ResultNormalizer.Normalize(Raw("Soulseek", "Reckoner", "Radiohead", @"Music\Various Artists\Best of 2007\06 - Reckoner.mp3"));

        Assert.That(copy.Artists, Is.EqualTo(new[] { "Radiohead" }));
        Assert.That(copy.ArtistFields, Does.Contain("Various Artists"));
    }

    [Test]
    public void GuestsMoveToTheArtistsInBothLanguages()
    {
        Assert.That(ResultNormalizer.Normalize(Raw("SoundCloud", "Song (при участии Гость)", "Артист")).Artists, Is.EqualTo(new[] { "Артист", "Гость" }));
        Assert.That(ResultNormalizer.Normalize(Raw("SoundCloud", "Song [ft. Guest]", "Artist")).Artists, Is.EqualTo(new[] { "Artist", "Guest" }));
    }

    [Test]
    public void DocumentWithoutTagsIsSplitAtTheDash()
    {
        var copy = ResultNormalizer.Normalize(Raw("Telegram", "Сплин - Романс", null));

        Assert.That(copy.Title, Is.EqualTo("Романс"));
        Assert.That(copy.Artists, Is.EqualTo(new[] { "Сплин" }));
    }

    [TestCase(200_000, 200_000, false)]
    [TestCase(229_000, 200_000, false)]
    [TestCase(231_000, 200_000, true)]
    [TestCase(169_000, 200_000, true)]
    [TestCase(400_000, null, false)]
    public void DurationDiffersAboveFifteenPercent(long duration, long? canonical, bool differs)
    {
        var copy = ResultNormalizer.Normalize(Raw("YouTubeMusic", "Creep", "Radiohead", durationMs: duration)) with { CanonicalDurationMs = canonical };

        Assert.That(copy.DurationDiffers, Is.EqualTo(differs));
    }
}
