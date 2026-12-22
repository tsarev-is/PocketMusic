using System.IO.Compression;
using System.Text;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Tests.Import;
using PocketMusic.Texts;
using static PocketMusic.Tests.Imports.AccountTransferTests;

namespace PocketMusic.Tests.Imports;

public sealed class VkArchiveTests
{
    internal static Task<LibraryExport> Parse(params (string Name, string Html)[] pages) =>
        ExportArchive.ReadEntriesAsync(pages.Prepend(("index.html", "")).Select(page =>
            (page.Item1, (Func<Stream>)(() => new MemoryStream(Encoding.UTF8.GetBytes(page.Item2))))), null, default);

    [Test]
    public async Task OnlyMusicPagesAreOpenedEvenWithThirtyThousandPrivateEntries()
    {
        await using var library = await HistoryLibrary.Create();
        var entries = Enumerable.Range(1, 30000).Select(i => ($"messages/secret/{i}.html", Array.Empty<byte>()))
            .Concat([("index.html", []), ("photos/album.html", []), ("audio/cover.jpg", []),
                ("docs/audio/audio1.html", []), ("payments/history.html", []), ("profile/info.html", []),
                ("audio/audio0.htm", "<li>Band - First</li>"u8.ToArray())]).ToArray();
        var opened = new List<string>();
        var fake = await ExportArchive.ReadEntriesAsync(entries.Select(entry => (entry.Item1, (Func<Stream>)(() =>
        {
            opened.Add(entry.Item1);
            if (entry.Item1.StartsWith("messages/")) throw new InvalidDataException();
            return new MemoryStream(entry.Item2);
        }))), null, default);
        Assert.That(opened, Is.EqualTo(new[] { "audio/audio0.htm" }));
        Assert.That(fake.Skipped!.Structure, Does.Contain("messages · записей 30000").And.Not.Contain("secret"));
        var path = library.Bytes("big.zip", ZipBuilder.Create(CompressionLevel.NoCompression, entries));
        Assert.That(ExportReader.IsHistoryFile(path), Is.True);
        Assert.That(ExportArchive.Recognize(path), Is.EqualTo(ExportArchiveKind.VkArchive));
        Assert.That((await ExportArchive.ReadLibraryAsync(path, null, default)).SavedTracks, Is.EqualTo(fake.SavedTracks));
        Assert.That((await library.Service.ReadAsync(path, null, null, default)).Problem, Is.EqualTo(ExportProblem.VkNoHistory));
    }

    [Test]
    public async Task EnforcesDirectoryAndMusicLimitsBeforeOpening()
    {
        await using var library = await HistoryLibrary.Create();
        var pages = Enumerable.Range(0, 2001).Select(i => ($"audio/{i}.html", "")).Prepend(("index.html", "")).ToArray();
        var over = Zip(library, "too-many.zip", pages);
        var ratio = Zip(library, "ratio.zip", ("index.html", ""), ("audio/list.html", new string('x', 100000)));
        var encrypted = library.Bytes("encrypted.zip", ZipBuilder.MarkEncrypted(ZipBuilder.Create(("index.html", []), ("audio/a.htm", []))));
        foreach (var path in new[] { over, ratio, encrypted })
            Assert.That((await ExportArchive.ReadLibraryAsync(path, null, default)).Problem, Is.EqualTo(ExportProblem.Unsafe));
        Func<Stream> forbidden = () => throw new AssertionException("opened");
        var many = Enumerable.Repeat(("messages/1.html", forbidden), 199999)
            .Append(("index.html", forbidden)).Append(("audio/0.html", forbidden));
        Assert.That((await ExportArchive.ReadEntriesAsync(many, null, default)).Problem, Is.EqualTo(ExportProblem.Unsafe));
    }

    [TestCase("audio/../../db/library.db")]
    [TestCase(@"audio\..\outside.htm")]
    [TestCase("/audio/page.html")]
    [TestCase("C:/music/page.htm")]
    public async Task RejectsUnsafePaths(string name)
    {
        await using var library = await HistoryLibrary.Create();
        var simulated = await Parse(("audio/audio0.html", "<p>A - B</p>"), (name, ""));
        Assert.That(simulated.Problem, Is.EqualTo(ExportProblem.Unsafe));
        var zip = ZipBuilder.Create(("index.html", []), ("audio/audio0.html", "<p>A - B</p>"u8.ToArray()), (name, []));
        var path = library.Bytes("unsafe.zip", zip);
        Assert.That(ExportReader.IsHistoryFile(path), Is.True);
        var result = await ExportArchive.ReadLibraryAsync(path, null, default);
        Assert.That(result.Problem, Is.EqualTo(ExportProblem.Unsafe));
        Assert.That(AccountTransferTexts.Problem(result), Is.EqualTo("Архив повреждён или небезопасен"));
        Assert.That(result.Empty, Is.True);
    }

    [Test]
    public async Task CorruptPrivatePageIsIgnoredAndCorruptMusicStopsTheWholeRead()
    {
        await using var library = await HistoryLibrary.Create();
        var zip = ZipBuilder.Create(CompressionLevel.NoCompression, ("index.html", []),
            ("messages/0.htm", "private"u8.ToArray()), ("audio/audio0.html", "<p>Example - Title</p>"u8.ToArray()));
        zip[zip.AsSpan().IndexOf("private"u8)]++;
        var result = await ExportArchive.ReadLibraryAsync(library.Bytes("one.zip", zip), null, default);
        Assert.That(result.SavedTracks.Single().Artist, Is.EqualTo("Example"));
        zip[zip.AsSpan().IndexOf("Example"u8)]++;
        foreach (var bytes in new[] { zip, zip[..(zip.Length / 2)] })
        {
            var damaged = await ExportArchive.ReadLibraryAsync(library.Bytes("bad.zip", bytes), null, default);
            Assert.That(damaged.Empty, Is.True);
            Assert.That(AccountTransferTexts.Problem(damaged), Is.EqualTo("Архив повреждён · Скачайте его заново"));
        }
    }

    [Test]
    public async Task PerPageEncodingsEntitiesNaturalOrderAndDurations()
    {
        await using var library = await HistoryLibrary.Create();
        var cp = ExportReader.Windows1251;
        var path = library.Bytes("mixed.zip", ZipBuilder.Create(
            ("index.html", []),
            ("audio/audio10.html", Encoding.UTF8.GetBytes("""<meta charset=windows-1251><div>Звук — Конец 1:02:03</div>""")),
            ("audio/audio2.html", cp.GetBytes("""<meta charset="utf-8"><p>Кино – Группа крови 4:01</p>""")),
            ("audio/audio1.html", cp.GetBytes("""<meta http-equiv="Content-Type" content="text/html; charset=windows-1251"><div>Маяк - Свет</div>""")),
            ("audio/audio0.html", [.. Encoding.UTF8.Preamble, .. "<li>Simon &amp; Garfunkel - &quot;One&#33;&#x21;&quot;</li>"u8]),
            ("audio_playlists/1.html", Encoding.UTF8.GetBytes("""
                <h1>Дорога</h1><div class='audio_row'><a class='artist'>Синтез - дуэт</a>
                <span class=title>Вода</span><span class="duration">3:20</span></div>
                """)),
            ("audio/index.html", [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes("<a href='audio0.html'>Список</a>")])));
        var export = await ExportArchive.ReadLibraryAsync(path, null, default);
        Assert.That(export.SavedTracks.Select(t => (t.Artist, t.Title, t.DurationMs)), Is.EqualTo(new (string, string, long?)[]
        {
            ("Simon & Garfunkel", "\"One!!\"", null), ("Маяк", "Свет", null),
            ("Кино", "Группа крови", 241000), ("Звук", "Конец", 3723000),
        }));
        Assert.That(export.Playlists.Single().Tracks.Single(), Is.EqualTo(new ExportTrack("Синтез - дуэт", "Вода", null, 200000, null, null)));
        Assert.That(export.Skipped!.Details, Is.Empty);
        Assert.That(export.Skipped.Structure, Does.Contain("UTF-16LE").And.Contain("windows-1251").And.Contain("UTF-8"));
    }

    [TestCase("playlist2.html")]
    [TestCase("playlists/3.html")]
    [TestCase("playlist_5")]
    [TestCase("playlist/12_34")]
    [TestCase("next.html?playlist_id=34")]
    [TestCase("https://vk.com/music/playlist/34")]
    [TestCase("https://vk.com/playlist2.html")]
    [TestCase("https://vk.com.example.org/music/playlist/12_34")]
    [TestCase("https://example.org/music?playlist_id=34")]
    [TestCase("https://vk.com/music#?playlist_id=34")]
    public async Task NavigationDoesNotMergePlaylists(string href)
    {
        var navigation = $"<a href='{href}'>Next</a>";
        var export = await Parse(("music/playlist1.html", $"<h1>Road</h1>{navigation}<li>One - A</li>"),
            ("music/playlist3.html", $"<h1>Water</h1>{navigation}<li>Two - B</li>"));
        Assert.That(export.Playlists.Select(list => list.Name), Is.EqualTo(new[] { "Road", "Water" }));
        Assert.That(export.Playlists.Select(list => list.SourceId), Is.All.Null);
    }

    [Test]
    public async Task ExplicitVkPlaylistLinksUseOnlyThePlaylistNumberAndIgnoreFileLinks()
    {
        async Task<string?> Key(string href)
        {
            var export = await Parse(("music/playlist1.html",
                $"<a href='playlist2.html'>Next</a><h1><a href='{href}'>Road</a></h1><li>One - A</li>"));
            return export.Playlists.Single().SourceId;
        }

        var key = await Key("https://vk.com/music/playlist/-12_34");
        Assert.That(key, Does.StartWith("vkh:").And.Length.EqualTo(68));
        Assert.That(await Key("https://vk.ru/audio_playlist-12_34?view=all"), Is.EqualTo(key));
        Assert.That(await Key("https://vk.com/music?view=all&amp;playlist_id=-12_34"), Is.EqualTo(key));
        Assert.That(await Key("https://vk.com/music/playlist/12_34"), Is.EqualTo(key));
        Assert.That(await Key("https://vk.ru/music?playlist_id=34"), Is.EqualTo(key));
        Assert.That(await Key("https://vk.com/music/playlist/-12_35"), Is.Not.Null.And.Not.EqualTo(key));
    }

    [Test]
    public async Task ConflictingVkLinksLeaveThePlaylistUnidentified()
    {
        var export = await Parse(("music/playlist.html", """
            <h1>Road</h1>
            <a href="https://vk.com/music/playlist/12_3">Previous</a>
            <a href="https://vk.com/music/playlist/12_5">Next</a>
            <li>One - A</li>
            <a href="https://vk.com/music/playlist/12_3">Previous</a>
            """));
        Assert.That(export.Playlists.Single().SourceId, Is.Null);
    }

    [Test]
    public async Task UnknownPagesAndBrokenRowsAreCountedButReportHasOnlyStructure()
    {
        var export = await Parse(("музыка/audio34.html", """
            <script><div>Private - Script</div></script><style>Private - Style</style>
            <div class="track"><span class="artist">Кино</span><span class="title">Группа крови</span><span class="duration">3:09</span></div>
            <li class="Owner12345"> - Нет</li><li> - Нет</li><div class="audio"><span class="title">Нет</span></div>
            <li>Строка без разделителя</li>
            """), ("music/Дорога/playlist78349.html", """
            <h1><a href='https://vk.com/music/playlist/45363_78349'>Дорога</a></h1>
            <div class='Owner12345'>Море - Пена</div>
            """), ("music/unknown.html", "<article>???</article>"), ("music/secret.html", "<h1>Secret</h1>"),
            ("photos/user12345.html", "Secret"));
        Assert.That(export.SavedTracks.Single().Title, Is.EqualTo("Группа крови"));
        Assert.That(export.Playlists.Single().SourceId, Does.StartWith("vkh:").And.Length.EqualTo(68));
        var report = export.Skipped!;
        Assert.That((report.Pages, report.Rows), Is.EqualTo((2, 4)));
        Assert.That(report.Details, Does.Contain(new VkSkip("audio34.html", "нет исполнителя или названия", 3))
            .And.Contain(new VkSkip("audio34.html", "не удалось разобрать строку", 1)));
        Assert.That(report.Structure, Does.Contain("музыка/audioN.html").And.Contain("<имя>/playlistN.html")
            .And.Contain("[текст 4]").And.Contain("[m:ss]").And.Contain("<span.artist>").And.Contain("нет исполнителя или названия · страниц 1 · строк 3"));
        foreach (var value in new[] { "Кино", "Группа крови", "Дорога", "Secret", "Море", "Пена", "Owner", "12345", "78349", "45363", "vk.com", "href", "https" })
            Assert.That(report.Structure, Does.Not.Contain(value).IgnoreCase);
    }

    [Test]
    public async Task TheReportIsWhollyInTheLanguageOfTheApp()
    {
        using var _ = TestLanguage.Use("en");

        var export = await Parse(("music/audio0.html", """
            <div class="track"><span class="artist">Band</span><span class="title">First</span><span class="duration">3:09</span></div>
            <li> - None</li><li>A row without a separator</li>
            """), ("music/road/playlist1.html", "<h1>Road</h1><li>Sea - Foam</li>"), ("music/index.html", "<a href='audio0.html'>Open</a>"),
            ("music/unknown.html", "<article>???</article>"), ("music/list.json", "{}"), ("secret/user.html", "Secret"));

        var report = export.Skipped!.Structure;
        Assert.That(report, Does.Not.Match("[а-яё]").IgnoreCase);
        Assert.That(report, Does.Contain("<name> · entries 1").And.Contain("JSON · files in the music section 1 · not opened")
            .And.Contain("music/<name>/playlistN.html · UTF-8 · playlist · rows 1").And.Contain("[text 4]").And.Contain("table of contents · pages 1 · rows 0")
            .And.Contain("audio tracks · pages 1 · rows 3").And.Contain("unknown page · pages 1"));
    }

    [Test]
    public async Task PaginatedPlaylistAndUnknownPagesDoNotDisturbSavedList()
    {
        var result = await Parse(("music/audio.html", string.Concat(Enumerable.Repeat("<li>Sea - Foam</li>", 1840))),
            ("music/playlists/index.html", "<h1>Playlists</h1><a href='list.htm'>Open</a>"),
            ("music/playlists/list_page10.htm", "<h2>Trip</h2><li>Sea - Last</li>"),
            ("music/playlists/list_page2.htm", "<h2>Trip</h2><li>Sea - First<li>Sea - Second"),
            ("music/unknown1.htm", "<h1>Unclear</h1>"), ("music/unknown2.htm", "<h1>Other</h1>"));
        Assert.That(result.SavedTracks, Has.Count.EqualTo(1840));
        Assert.That(result.Playlists.Single().Tracks.Select(track => track.Title), Is.EqualTo(new[] { "First", "Second", "Last" }));
        Assert.That(AccountTransferTexts.Skipped(result.Skipped!.Pages, result.Skipped.Rows), Is.EqualTo("Пропущено: 2 страницы"));
        Assert.That(AccountTransferTexts.Skipped(0, 3), Is.EqualTo("Пропущено: 3 строки"));
    }

    [Test]
    public async Task EmptyMissingChangedAndForeignAreDistinct()
    {
        var missing = await Parse(("friends/list.html", ""));
        var empty = await Parse(("audios/audio.html", "<h1>Мои аудиозаписи</h1><ul></ul>"));
        var changed = await Parse(("аудиозаписи/audio0.html", "<div>changed</div>"));
        var foreign = await Parse(("unrelated/file.html", ""));
        Assert.That(AccountTransferTexts.Problem(missing), Is.EqualTo("В архиве нет музыки · Запросите архив заново и отметьте раздел с музыкой"));
        Assert.That(AccountTransferTexts.Problem(empty), Is.EqualTo("В архиве нет музыки для переноса"));
        Assert.That(AccountTransferTexts.Problem(changed), Is.EqualTo("Не удалось разобрать музыку в архиве · Возможно, VK изменил формат"));
        Assert.That(changed.Skipped!.Structure, Does.Contain("[текст 7]"));
        Assert.That(AccountTransferTexts.Problem(foreign, true), Is.EqualTo("Не похоже на архив данных VK"));
        Assert.That(ExportArchive.Recognize(["index.html", "audio/x.htm", "YourLibrary.json"]), Is.EqualTo(ExportArchiveKind.SpotifyAccount));
        Assert.That(ExportArchive.Recognize(["index.html", "audio/x.htm", "Takeout/YouTube and YouTube Music/"]), Is.EqualTo(ExportArchiveKind.Takeout));
    }
}
