using PocketMusic.Core.Analysis;
using PocketMusic.Core.Metadata.AcoustId;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Credits;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.MusicBrainz;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The sheet «О треке»: one sheet for the format button and for «Подробнее о треке», its sections in their order as headings,
/// «Происхождение и проверка», the states of «Кредиты», «В плейлистах», the actions, the focus and a large type.
/// </summary>
public sealed class AboutTrackSheetTests
{
    private static readonly TrackFileDetails Download = new(1, "/sdcard/Music/PocketMusic/Library/Radiohead/OK Computer/06 Karma Police.webm", 4_200_000, 1_700_000_000_000,
        "download", "webm", "Opus", 160, 48000, null, 2, -7.1, -6.4, "YouTubeMusic:abc", "https://music.youtube.com/watch?v=abc", 1773316800000, "Opus 160", "topic");

    private static MbRecordingCredits Credits() => MusicBrainzCreditsParser.Parse(MusicBrainzAnswers.Read("recording-credits-with-work.json"));

    private static ShellHarness Playing(Action<ShellHarness>? arrange = null, double fontScale = 1)
    {
        var shell = ShellHarness.Create(fontScale: fontScale);
        shell.Facts.Details[1] = Download;
        arrange?.Invoke(shell);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        return shell;
    }

    private static Control OpenFromFormatButton(ShellHarness shell)
    {
        shell.Click("FormatButton");
        ShellHarness.PumpUntil(() => shell.Find<Control>("AboutBody") is not null);
        shell.Pump();
        return shell.Get<Control>("AboutBody");
    }

    private static List<string> Headings(Control body) => body.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => AutomationProperties.GetHeadingLevel(t) == 2).OrderBy(t => t.TranslatePoint(default, body)!.Value.Y).Select(t => t.Text!).ToList();

    private static List<string> Texts(Control root) => root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).Select(t => t.Text!).ToList();

    private static T Named<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name) ?? throw new AssertionException($"No {typeof(T).Name} named {name}.");

    private static T? Maybe<T>(Control root, string name) where T : Control => root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);

    private static double Top(Control control, Control body) => control.TranslatePoint(default, body)!.Value.Y;

    // The sections

    [AvaloniaTest]
    public async Task TheSheet_HasItsFourSectionsAsHeadingsInOrder_ThenTheTwoActions()
    {
        await using var shell = Playing(s =>
        {
            s.Credits.States[1] = new CreditsState(CreditsStatus.Loaded, Credits());
            s.Facts.Playlists[1] = [new TrackPlaylist(4, "Вечер"), new TrackPlaylist(9, "Дорога")];
        });

        var body = OpenFromFormatButton(shell);

        var find = Named<Button>(body, "AboutFindBetterCopy");
        var edit = Named<Button>(body, "AboutEditTags");
        Assert.Multiple(() =>
        {
            Assert.That(Headings(body), Is.EqualTo(new[] { "Звук", "Происхождение и проверка", "Кредиты", "В плейлистах" }),
                "TalkBack moves between exactly these headings, in this order");
            Assert.That(AutomationProperties.GetHeadingLevel(shell.View.Sheets.Current!.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "О треке")), Is.EqualTo(1));
            Assert.That(Texts(body), Does.Contain("Формат").And.Contain("Громкость").And.Contain("Файл"), "the parts of «Звук» are captions, not headings");
            Assert.That(new[] { AutomationProperties.GetName(find), AutomationProperties.GetName(edit) }, Is.EqualTo(new[] { "Найти копию лучше", "Изменить теги" }));
            Assert.That(Top(find, body), Is.GreaterThan(Top(Named<Control>(body, "PlaylistsSection"), body)), "the actions come after the sections");
            Assert.That(Top(edit, body), Is.GreaterThan(Top(find, body)));
            Assert.That(find.IsEnabled || edit.IsEnabled, Is.False, "nothing provides them in this version");
            Assert.That(Named<TextBlock>(body, "AboutActionsNote").Text, Is.EqualTo("Недоступно в этой версии"), "and the sheet says so");
            Assert.That(body.FindAncestorOfType<ScrollViewer>(), Is.Not.Null, "the sheet scrolls inside");
        });
    }

    [AvaloniaTest]
    public async Task DetailsOfATrackMenu_OpenTheSameSheet_AsTheFormatButton()
    {
        await using var shell = Playing(s =>
        {
            s.Facts.Details[5] = Download with { TrackId = 5 };
            s.Credits.States[5] = new CreditsState(CreditsStatus.NotLoaded);
            s.Facts.Playlists[5] = [];
        });
        var fromButton = Headings(OpenFromFormatButton(shell));
        shell.View.HandleBack();
        shell.Pump();

        // «Подробнее о треке» of the menu of a track in the library.
        ((ITrackDetailsPresenter)shell.NowPlaying).Show(5);
        ShellHarness.PumpUntil(() => shell.View.Sheets.Current?.GetVisualDescendants().OfType<Control>().Any(c => c.Name == "AboutBody") == true);
        shell.Pump();
        var body = Named<Control>(shell.View.Sheets.Current!, "AboutBody");

        Assert.Multiple(() =>
        {
            Assert.That(Headings(body), Is.EqualTo(fromButton), "the same sections");
            Assert.That(Named<TextBlock>(body, "CreditsNotLoaded").Text, Is.EqualTo("Кредиты ещё не загружены"), "for the chosen track, not for the one that plays");
            Assert.That(Named<TextBlock>(body, "NotInPlaylists").Text, Is.EqualTo("Нет в плейлистах"));
        });
    }

    [AvaloniaTest]
    public async Task DetailsReadTooLate_LeaveTheSheetOpenedMeanwhileAlone()
    {
        await using var shell = Playing();
        var gate = new TaskCompletionSource();
        shell.Facts.DetailsGate = gate;
        shell.Click("FormatButton");
        shell.NowPlaying.OpenLayer(NowPlayingLayer.Queue);
        shell.Pump();
        var queue = shell.View.Sheets.Current;
        Assert.That(queue, Is.Not.Null);

        gate.SetResult();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(100));

        Assert.That(shell.View.Sheets.Current, Is.SameAs(queue));
    }

    [AvaloniaTest]
    public async Task DetailsReadAfterTheActivityIsGone_OpenNoSheetInItsOldShell()
    {
        await using var shell = Playing();
        var gate = new TaskCompletionSource();
        shell.Facts.DetailsGate = gate;
        shell.Click("FormatButton");
        shell.Window.Content = null;
        shell.Pump();

        gate.SetResult();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(100));

        Assert.That(shell.View.Sheets.IsOpen, Is.False);
    }

    [AvaloniaTest]
    public async Task ASheetThatCannotBeOpened_SaysSo()
    {
        await using var shell = Playing();
        var original = App.Services;
        await using var broken = new ServiceCollection().AddSingleton<LibraryEvents>(_ => throw new InvalidOperationException("test")).BuildServiceProvider();
        App.Services = broken;
        try
        {
            shell.Click("FormatButton");
            ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);
        }
        finally
        {
            App.Services = original;
        }

        Assert.That(shell.Snackbars.Current?.Text, Is.EqualTo(PocketMusic.Resources.Strings.LibActionFailed));
        Assert.That(shell.View.Sheets.IsOpen, Is.False);
    }

    // «Происхождение и проверка»

    [AvaloniaTest]
    public async Task Provenance_NamesTheSourceItsLinkTheDateTheFormat_AndSaysWhenNothingWasChecked()
    {
        await using var shell = Playing();

        var body = OpenFromFormatButton(shell);

        var rows = body.GetVisualChildren().OfType<Grid>().Select(g => AutomationProperties.GetName(g)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(rows, Does.Contain("Источник: YouTube Music · 12 марта · Opus 160 · официальный"));
            Assert.That(rows, Does.Contain("Ссылка: https://music.youtube.com/watch?v=abc"));
            Assert.That(rows, Does.Contain("Получен: 12 марта 2026"));
            Assert.That(rows, Does.Contain("Исходный формат: Opus 160"));
            Assert.That(rows, Does.Contain("Проверка: Проверка ещё не выполнена"), "no analysis of the file has run");
            Assert.That(AutomationProperties.GetName(Named<Button>(body, "OpenTrackSource")), Is.EqualTo("Открыть источник"));
            Assert.That(Top(Named<Button>(body, "OpenTrackSource"), body), Is.LessThan(Top(Named<Control>(body, "CreditsSection"), body)), "the link belongs to this section");
        });
    }

    [AvaloniaTest]
    public void HistoricalMessageOpensOnlyItsStoredPageInTheExternalBrowser()
    {
        var browser = new Search.OnlineRowViewTests.RecordingLinks();
        var info = TrackInfo.Build(Download with
        {
            OriginId = "Telegram:c100/5", OriginUrl = "telegram:c100:7100/5", SourcePage = "https://t.me/music_channel/5",
            Account = "Канал", MessageDate = 1678622400000,
        }, null, LoudnessMode.Off);
        var sheet = PlayerSheets.About(info, browser);
        var window = DesignTestApp.Show(sheet);
        try
        {
            Assert.That(info.Origin, Is.EqualTo("Telegram · Канал · сообщение 5 · 12 марта 2023"));
            Assert.That(browser.Opened, Is.Empty);
            var open = Named<Button>(sheet, "OpenTrackSource");
            Assert.That(AutomationProperties.GetName(open), Is.EqualTo("Открыть источник"));
            open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That(browser.Opened, Is.EqualTo(new[] { new Uri("https://t.me/music_channel/5") }));
        }
        finally { window.Close(); }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AFileOfSoulseekNamesItsUserAndItsFile_NeverTheEncodedReference(bool readable)
    {
        var hit = new Core.Sources.Soulseek.SoulseekHit(new("Слушатель 13", true, 0, 0), new(@"music\SCHOKK\2024 - Disscography\13 - до тла.mp3", 4_800_000));
        var id = readable ? Core.Sources.Soulseek.SoulseekReference.Id(hit) : "&&&";
        var info = TrackInfo.Build(Download with { OriginId = "Soulseek:" + id, OriginUrl = Core.Sources.Soulseek.SoulseekReference.Address(hit) }, null, LoudnessMode.Off);

        var shown = info.Provenance.Select(line => line.Label + ": " + line.Value).ToList();
        Assert.That(shown, readable ? Does.Contain("Пользователь: Слушатель 13").And.Contains("Исходное имя: 13 - до тла.mp3") : Has.None.Contains("Пользователь"));
        Assert.That(shown, Has.None.Contains(id).And.None.StartsWith("Идентификатор"));
    }

    [TestCase("inbox", "Из папки Inbox")]
    [TestCase("picker", "Добавлен из файлов")]
    [TestCase("folder_copy", "Скопирован из папки телефона")]
    [TestCase("something_new", "Импортирован из файла")]
    public void Provenance_NamesTheWayAnImportedFileCame(string provenance, string expected)
    {
        var info = TrackInfo.Build(new TrackFileDetails(1, "/sdcard/Music/a.mp3", 10, 1_700_000_000_000, provenance, "mp3", "MP3", 320, 44100, null, 2, null, null),
            null, LoudnessMode.Off);

        Assert.That(info.Provenance[0], Is.EqualTo(new TrackInfoLine("Источник", expected)));
    }

    [Test]
    public void Provenance_OfAFileTheScannerFound_SaysTheSourceIsUnknown_AndTheMarksOfACheckAreShown()
    {
        var scanned = TrackInfo.Build(new TrackFileDetails(1, "/sdcard/Music/a.mp3", 10, 1_700_000_000_000, "local_scan", "mp3", "MP3", 320, 44100, null, 2, null, null),
            null, LoudnessMode.Off);
        var imported = TrackInfo.Build(new TrackFileDetails(1, "/sdcard/Music/a.mp3", 10, 1_700_000_000_000, "share", "mp3", "MP3", 320, 44100, null, 2, null, null),
            null, LoudnessMode.Off);
        // The marks come from the analysis of the audio analyzer: what AcoustID said, and a spectrum cut that suggests a lossy source.
        var flac = Download with { Codec = "flac", Container = "flac", BitrateKbps = 900, SampleRate = 44100, AnalysisState = AnalysisState.Done };
        var verified = TrackInfo.Build(flac with { BandLimitHz = 16_000, Verification = VerificationState.Confirmed }, null, LoudnessMode.Off);
        var fullBand = TrackInfo.Build(flac with { BandLimitHz = 22_000 }, null, LoudnessMode.Off);
        var lossyCut = TrackInfo.Build(Download with { AnalysisState = AnalysisState.Done, BandLimitHz = 16_000 }, null, LoudnessMode.Off);

        Assert.Multiple(() =>
        {
            var found = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000).ToLocalTime().ToString("d MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
            Assert.That(found, Does.EndWith("ноября 2023"));
            Assert.That(scanned.Provenance[0], Is.EqualTo(new TrackInfoLine("Источник", "Источник неизвестен · найден в папке коллекции " + found)));
            Assert.That(scanned.Provenance.Select(l => l.Label), Is.EqualTo(new[] { "Источник", "Получен", "Исходный формат", "Проверка" }), "no link and no ID to show");
            Assert.That(scanned.SourceUri, Is.Null);
            Assert.That(imported.Provenance[0].Value, Is.EqualTo("Получен через «Поделиться»"), "how the file came, not only that it was imported");
            Assert.That(imported.Provenance.Single(l => l.Label == "Исходный формат").Value, Is.EqualTo("MP3 320"));
            Assert.That(verified.Provenance.Single(l => l.Label == "Проверка").Value, Is.EqualTo("Проверено AcoustID · Срез на 16 кГц. Возможно, из 128 кбит/с"));
            Assert.That(fullBand.Provenance.Single(l => l.Label == "Проверка").Value, Is.EqualTo("Полоса частот полная"));
            Assert.That(lossyCut.Provenance.Single(l => l.Label == "Проверка").Value, Is.EqualTo("Срез на 16 кГц"),
                "a cut that the codec of the file explains (Opus 160) is told without a suspicion");
            Assert.That(verified.All.Select(l => l.Label), Does.Not.Contain("Проверка"), "the check is told once, in its own section");
        });
    }

    [AvaloniaTest]
    public void TheMusicBrainzRow_StaysAsItIs_InsideProvenance()
    {
        var candidate = new EnrichmentCandidate(MusicBrainzAnswers.KarmaPoliceRecording, MusicBrainzAnswers.OkComputerRelease, "Karma Police", "Radiohead", "OK Computer", 1997, 261000, null);
        var enrichment = new StubEnrichment(new EnrichmentStatus(1, EnrichmentOutcome.NeedsReview, null, [candidate]));
        var info = TrackInfo.Build(Download, null, LoudnessMode.Off) with
        {
            MusicBrainz = new MusicBrainzRowModel(1, enrichment.Status, enrichment),
            Credits = new CreditsSectionModel(1, new CreditsState(CreditsStatus.NotMatched), new FakeTrackCredits()),
            Playlists = [],
        };
        var sheet = PlayerSheets.About(info);
        var window = DesignTestApp.Show(sheet);
        try
        {
            var body = Named<Control>(sheet, "AboutBody");
            var row = Named<Control>(body, "MusicBrainzRow");
            var headings = body.GetVisualDescendants().OfType<TextBlock>().Where(t => AutomationProperties.GetHeadingLevel(t) == 2).ToDictionary(t => t.Text!, t => Top(t, body));
            Assert.Multiple(() =>
            {
                Assert.That(Top(row, body), Is.InRange(headings["Происхождение и проверка"], headings["Кредиты"]), "the row is part of «Происхождение и проверка»");
                Assert.That(Named<TextBlock>(row, "MusicBrainzState").Text, Is.EqualTo("Нужна проверка"));
                Assert.That(Maybe<Button>(row, "MusicBrainzCandidate0"), Is.Not.Null, "with its candidates");
                Assert.That(Maybe<Button>(row, "MusicBrainzKeep"), Is.Not.Null, "and its actions, as in M2");
                Assert.That(headings.Keys, Does.Not.Contain("MusicBrainz"), "it is not a section of its own any more");
            });
        }
        finally
        {
            window.Close();
        }
    }

    // «Кредиты»

    [AvaloniaTest]
    public async Task Credits_AreGroupedByRole_OnePersonPerLine_AndEmptyGroupsAreLeftOut()
    {
        await using var shell = Playing(s => s.Credits.States[1] = new CreditsState(CreditsStatus.Loaded, Credits()));

        var section = Named<Control>(OpenFromFormatButton(shell), "CreditsSection");

        Assert.That(Texts(section), Is.EqualTo(new[]
        {
            "Авторы музыки и слов", "Radiohead: музыка", "Thom Yorke: слова",
            "Исполнители", "Thom Yorke: вокал, гитара, фортепиано", "Philip Selway: ударные",
            "Продюсеры", "Nigel Godrich",
            "Звукорежиссёры", "Nigel Godrich: сведение", "Chris Blair: мастеринг",
        }));

        var onlyPerformers = CreditsSection.Groups(MusicBrainzCreditsParser.Parse(MusicBrainzAnswers.Read("recording-credits-without-work.json")));
        Assert.That(onlyPerformers.Select(g => g.Title), Is.EqualTo(new[] { "Исполнители", "Звукорежиссёры" }), "a group without people is not shown");
    }

    [AvaloniaTest]
    public async Task AnAnalysisRefreshDuringALoadOfCredits_KeepsTheLoadAndItsAnswer_AndStartsNoSecondRequest()
    {
        await using var shell = Playing(s => s.Credits.States[1] = new CreditsState(CreditsStatus.NotLoaded));
        var section = Named<CreditsSection>(OpenFromFormatButton(shell), "CreditsSection");
        var body = section.FindAncestorOfType<PlayerSheets.AboutBody>()!;
        shell.Credits.Gate = new TaskCompletionSource();
        shell.Credits.Loaded = new CreditsState(CreditsStatus.Loaded, Credits());
        shell.Click(Named<Button>(section, "LoadCredits"));
        shell.Playback.Clock.Advance(TimeSpan.FromMilliseconds(151));
        ShellHarness.PumpUntil(() => Maybe<Control>(section, "CreditsSkeleton") is not null);

        // The analysis of the file finishes while the credits load: the sheet shows the new facts.
        body.Update(await shell.NowPlaying.LoadTrackInfoAsync(1));
        shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(body.GetVisualDescendants().OfType<CreditsSection>().Single(), Is.SameAs(section), "the section that loads stays");
            Assert.That(Maybe<Control>(section, "CreditsSkeleton"), Is.Not.Null, "with its skeletons");
            Assert.That(Maybe<Button>(section, "LoadCredits"), Is.Null, "and no button for a second request");
        });

        shell.Credits.Gate.SetResult();
        ShellHarness.PumpUntil(() => Maybe<Control>(section, "CreditsGroupWriters") is not null);
        Assert.That(shell.Credits.Calls, Is.EqualTo(new[] { "load 1" }), "one request, and its answer is shown");
    }

    [AvaloniaTest]
    public async Task LoadCredits_KeepsTheHeightUnderTheFinger_ShowsSkeletonsAfter150Ms_ThenTheCredits()
    {
        await using var shell = Playing(s => s.Credits.States[1] = new CreditsState(CreditsStatus.NotLoaded));
        var section = Named<CreditsSection>(OpenFromFormatButton(shell), "CreditsSection");
        Assert.That(Named<TextBlock>(section, "CreditsNotLoaded").Text, Is.EqualTo("Кредиты ещё не загружены"));
        Assert.That(shell.Credits.Calls, Is.Empty, "opening the sheet asks nothing");
        shell.Credits.Gate = new TaskCompletionSource();
        shell.Credits.Loaded = new CreditsState(CreditsStatus.Loaded, Credits());
        var before = section.Bounds.Height;

        shell.Click(Named<Button>(section, "LoadCredits"));
        Assert.Multiple(() =>
        {
            Assert.That(shell.Credits.Calls, Is.EqualTo(new[] { "load 1" }), "the request goes at once, though the track plays");
            Assert.That(Named<Button>(section, "LoadCredits").IsEnabled, Is.False);
            Assert.That(Maybe<Control>(section, "CreditsSkeleton"), Is.Null, "no skeleton before 150 ms");
        });

        shell.Playback.Clock.Advance(TimeSpan.FromMilliseconds(151));
        ShellHarness.PumpUntil(() => Maybe<Control>(section, "CreditsSkeleton") is not null);
        shell.Pump();
        Assert.That(section.Bounds.Height, Is.GreaterThanOrEqualTo(before), "the section does not shrink under the finger");
        var sheet = section.FindAncestorOfType<PocketMusic.DesignSystem.Controls.BottomSheet>()!;
        Assert.That(Maybe<Control>(section, "CreditsSkeleton")!.GetVisualDescendants().OfType<PocketMusic.DesignSystem.Controls.Skeleton>()
                .Select(line => Shown(line, sheet.Background).Contrast(Of(sheet.Background))),
            Is.All.GreaterThanOrEqualTo(1.3), "the skeletons stand out from the sheet, not lighter than it and lost in it");

        shell.Credits.Gate.SetResult();
        ShellHarness.PumpUntil(() => Maybe<Control>(section, "CreditsGroupWriters") is not null);
        Assert.That(Maybe<Control>(section, "CreditsSkeleton"), Is.Null);
        Assert.That(Texts(section), Does.Contain("Nigel Godrich"));
    }

    [AvaloniaTest]
    [TestCase(CreditsStatus.NotMatched, "CreditsNotMatched", "Кредитов нет: трек не сопоставлен с MusicBrainz", null)]
    [TestCase(CreditsStatus.Disabled, "CreditsDisabled", "MusicBrainz выключен в настройках", "CreditsEnable")]
    [TestCase(CreditsStatus.Unavailable, "CreditsUnavailable", "MusicBrainz недоступен. Попробуйте позже", "CreditsRetry")]
    [TestCase(CreditsStatus.Loaded, "CreditsEmpty", "Кредитов в MusicBrainz нет", null)]
    public async Task TheStatesWithoutCredits_SayWhy_AndOfferWhatHelps(CreditsStatus status, string name, string text, string? action)
    {
        await using var shell = Playing(s => s.Credits.States[1] = new CreditsState(status, status == CreditsStatus.Loaded ? MbRecordingCredits.Empty : null));

        var section = Named<CreditsSection>(OpenFromFormatButton(shell), "CreditsSection");

        Assert.That(Named<TextBlock>(section, name).Text, Is.EqualTo(text));
        Assert.That(section.GetVisualDescendants().OfType<Button>().Select(b => b.Name), action is null ? Is.Empty : Is.EqualTo(new[] { action }));
        Assert.That(Maybe<Button>(section, "LoadCredits"), Is.Null);
        if (status == CreditsStatus.Disabled)
        {
            shell.Click(Named<Button>(section, "CreditsEnable"));
            ShellHarness.PumpUntil(() => Maybe<Button>(section, "LoadCredits") is not null);
            Assert.That(shell.Credits.Calls, Is.EqualTo(new[] { "enable" }), "«Включить» switches MusicBrainz on and loads nothing by itself");
        }
        else if (status == CreditsStatus.Unavailable)
        {
            shell.Credits.Loaded = new CreditsState(CreditsStatus.Loaded, Credits());
            shell.Click(Named<Button>(section, "CreditsRetry"));
            ShellHarness.PumpUntil(() => Maybe<Control>(section, "CreditsGroupWriters") is not null);
            Assert.That(shell.Credits.Calls, Is.EqualTo(new[] { "load 1" }));
        }
    }

    [AvaloniaTest]
    public async Task ACreditedArtistOfTheLibrary_IsALink_ThatClosesTheSheetAndThePlayerAndOpensTheirPage()
    {
        await using var shell = Playing(s =>
        {
            s.Credits.States[1] = new CreditsState(CreditsStatus.Loaded, Credits());
            s.Credits.LibraryArtists["Radiohead"] = 5;
        });
        var section = Named<CreditsSection>(OpenFromFormatButton(shell), "CreditsSection");
        ShellHarness.PumpUntil(() => Maybe<Button>(section, "CreditArtist5") is not null);

        Assert.That(section.GetVisualDescendants().OfType<Button>().Select(b => AutomationProperties.GetName(b)), Is.EqualTo(new[] { "Radiohead: музыка" }),
            "only a person the library has a page for is a link");
        Assert.That(shell.Credits.Lookups, Is.EqualTo(1), "one question for all the people");
        shell.Pump();
        var link = Named<Button>(section, "CreditArtist5");
        var plain = section.GetVisualDescendants().OfType<ContentControl>().First(c => c is not Button && AutomationProperties.GetName(c) == "Thom Yorke: слова");
        Assert.That(link.Bounds.Height, Is.EqualTo(plain.Bounds.Height).Within(.5), "the link keeps the rhythm of the other names");
        shell.Click(Named<Button>(section, "CreditArtist5"));
        shell.View.FinishTransitions();

        Assert.Multiple(() =>
        {
            Assert.That(shell.View.Sheets.IsOpen, Is.False);
            Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
            Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new ArtistRef(5)));
        });
    }

    // «В плейлистах»

    [AvaloniaTest]
    public async Task APlaylistOfTheTrack_OpensInTheStackOfTheCurrentTab_ClosingTheSheetAndThePlayer()
    {
        await using var shell = Playing(s => s.Facts.Playlists[1] = [new TrackPlaylist(4, "Вечер"), new TrackPlaylist(9, "Дорога")]);
        var section = Named<Control>(OpenFromFormatButton(shell), "PlaylistsSection");
        var tab = shell.Shell.SelectedTab.Id;

        Assert.That(section.GetVisualDescendants().OfType<Button>().Select(b => AutomationProperties.GetName(b)), Is.EqualTo(new[] { "Вечер", "Дорога" }));
        Assert.That(AutomationProperties.GetName(section), Is.EqualTo("В плейлистах: Вечер, Дорога"));

        shell.Click(Named<Button>(section, "AboutPlaylist4"));
        shell.View.FinishTransitions();

        Assert.Multiple(() =>
        {
            Assert.That(shell.View.Sheets.IsOpen, Is.False, "the sheet closes");
            Assert.That(shell.Shell.IsNowPlayingOpen, Is.False, "and «Сейчас играет» with it");
            Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(tab));
            Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new PlaylistRef(4)));
        });
    }

    [AvaloniaTest]
    public async Task ATrackInNoPlaylist_SaysSo_AndOffersToAddIt()
    {
        await using var shell = Playing(s => s.Facts.Playlists[1] = []);
        var section = Named<Control>(OpenFromFormatButton(shell), "PlaylistsSection");

        Assert.That(Named<TextBlock>(section, "NotInPlaylists").Text, Is.EqualTo("Нет в плейлистах"));
        var add = Named<Button>(section, "AboutAddToPlaylist");
        Assert.That(AutomationProperties.GetName(add), Is.EqualTo("В плейлист…"));
        var accent = add.FindResource(add.ActualThemeVariant, "Accent");
        Assert.That(((TextBlock)add.Content!).Foreground, Is.SameAs(accent), "a link in the colour of «Искать снова», not body text");

        shell.Click(add);

        Assert.That(shell.Menu.Shown, Is.EqualTo(new[] { (1L, TrackMenuContext.NowPlaying) }));
        Assert.That(shell.View.Sheets.Current?.GetVisualDescendants().OfType<Control>().Any(c => c.Name == "AboutBody"), Is.Not.True, "the sheet makes room for the playlists");
    }

    // The actions, the focus, a large type

    [AvaloniaTest]
    public void TheSoulseekMark_IsASwitch_AndIsMissingWithoutSoulseek()
    {
        var provider = new RecordingFileActions { Mark = false };
        var host = new SheetHost { Page = new Border() };
        var window = DesignTestApp.Show(host);
        try
        {
            var info = TrackInfo.Build(Download, null, LoudnessMode.Off) with { TrackId = 7 };
            host.Show(PlayerSheets.About(info, null, new TrackSheetActions(FileActions: provider), host));
            var row = Named<SettingsRow>(Named<Control>(host, "AboutBody"), "AboutSoulseekMark");
            Assert.That((row.IsVisible, row.IsOn), Is.EqualTo((true, (bool?)false)));

            ((Button)row.FocusTarget).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That((row.IsOn, provider.Calls.Single(), host.IsOpen), Is.EqualTo(((bool?)true, "mark 7 True", true)), "the sheet stays open");

            provider.Mark = null;
            host.Show(PlayerSheets.About(info, null, new TrackSheetActions(FileActions: provider), host));
            Assert.That(host.Current!.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "AboutSoulseekMark").IsVisible, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void TheFileActions_WorkWhenSomethingProvidesThem()
    {
        var provider = new RecordingFileActions();
        var host = new SheetHost { Page = new Border() };
        var window = DesignTestApp.Show(host);
        try
        {
            var info = TrackInfo.Build(Download, null, LoudnessMode.Off) with { TrackId = 7 };
            host.Show(PlayerSheets.About(info, null, new TrackSheetActions(FileActions: provider), host));
            var body = Named<Control>(host, "AboutBody");

            Assert.That(Named<Button>(body, "AboutFindBetterCopy").IsEnabled && Named<Button>(body, "AboutEditTags").IsEnabled, Is.True);
            Assert.That(Maybe<TextBlock>(body, "AboutActionsNote"), Is.Null);
            Named<Button>(body, "AboutEditTags").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

            Assert.That(provider.Calls, Is.EqualTo(new[] { "edit 7" }));
            Assert.That(host.IsOpen, Is.False, "the action takes over from the sheet");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ClosingTheSheet_ClosesOnlyIt_AndTheFocusGoesBackToTheButtonThatOpenedIt()
    {
        await using var shell = Playing();
        var format = shell.Get<Button>("FormatButton");
        format.Focus();

        OpenFromFormatButton(shell);
        Assert.That(format.IsFocused, Is.False, "the focus is in the sheet");
        Assert.That(shell.View.HandleBack(), Is.True);
        shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(shell.View.Sheets.IsOpen, Is.False);
            Assert.That(shell.Shell.IsNowPlayingOpen, Is.True, "«назад» closes only the sheet");
            Assert.That(format.IsFocused, Is.True, "the focus returns to the format button");
        });

        // A touch on the shade does the same.
        OpenFromFormatButton(shell);
        var shade = shell.View.Sheets.GetVisualDescendants().OfType<Border>().First(b => b.Name == "SheetShadeTapArea");
        var point = shell.BoundsInWindow(shade).TopLeft + new Point(20, 20);
        shell.Window.MouseDown(point, Avalonia.Input.MouseButton.Left);
        shell.Window.MouseUp(point, Avalonia.Input.MouseButton.Left);
        shell.Pump();
        Assert.That(shell.View.Sheets.IsOpen, Is.False);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
        Assert.That(format.IsFocused, Is.True);
    }

    [AvaloniaTest]
    public async Task AtDoubleFontSize_NothingIsCutOff_AndTheSheetScrolls()
    {
        await using var shell = Playing(s =>
        {
            s.Credits.States[1] = new CreditsState(CreditsStatus.Loaded, Credits());
            s.Facts.Playlists[1] = [new TrackPlaylist(4, "Очень длинное название плейлиста для вечерних поездок за город")];
        }, fontScale: 2);

        var body = OpenFromFormatButton(shell);

        var scroller = body.FindAncestorOfType<ScrollViewer>()!;
        var texts = body.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t is not PmIcon && !string.IsNullOrEmpty(t.Text)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(scroller.Extent.Height, Is.GreaterThan(scroller.Viewport.Height), "the sheet scrolls inside");
            Assert.That(texts.Where(t => t.TextTrimming != TextTrimming.None || t.MaxLines != 0).Select(t => t.Text), Is.Empty, "no text is trimmed or limited to a number of lines");
            Assert.That(texts.Where(t => t.TextWrapping != TextWrapping.Wrap).Select(t => t.Text), Is.Empty, "every text wraps");
            Assert.That(texts.Where(t => t.TranslatePoint(new Point(t.Bounds.Width, 0), body)!.Value.X > body.Bounds.Width + 0.5).Select(t => t.Text), Is.Empty,
                "and none runs past the edge of the sheet");
            Assert.That(Headings(body), Is.EqualTo(new[] { "Звук", "Происхождение и проверка", "Кредиты", "В плейлистах" }));
        });
    }

    private sealed class RecordingFileActions : ITrackFileActions
    {
        public List<string> Calls { get; } = [];

        public void FindBetterCopy(long trackId) => Calls.Add("find " + trackId);

        public void EditTags(long trackId) => Calls.Add("edit " + trackId);

        public bool? Mark { get; set; }

        public Task<bool?> ReadMarkAsync(long trackId) => Task.FromResult(Mark);

        public Task<bool> MarkAsync(long trackId, bool marked)
        {
            Calls.Add($"mark {trackId} {marked}");
            return Task.FromResult(marked);
        }
    }

    private sealed class StubEnrichment(EnrichmentStatus status) : ITrackEnrichment
    {
        public EnrichmentStatus Status { get; } = status;

        public event EventHandler? Changed { add { } remove { } }

        public Task<EnrichmentStatus?> GetStatusAsync(long trackId) => Task.FromResult<EnrichmentStatus?>(Status);

        public Task SearchAgainAsync(long trackId) => Task.CompletedTask;

        public Task<bool> ChooseAsync(long trackId, EnrichmentCandidate candidate) => Task.FromResult(true);

        public Task KeepAsync(long trackId) => Task.CompletedTask;

        public void EnableMusicBrainz()
        {
        }

        public void EnableCoverArt()
        {
        }
    }

    private static PocketMusic.Core.Presentation.Color.Rgb Of(IBrush? brush) => brush is ISolidColorBrush { Color: var c }
        ? PocketMusic.Core.Presentation.Color.Rgb.FromBytes(c.R, c.G, c.B)
        : throw new AssertionException("not a solid brush: " + brush);

    /// <summary>
    /// The colour a skeleton shows at the top of its pulse: its own colour through the opacity of it and its parents, over the sheet.
    /// </summary>
    private static PocketMusic.Core.Presentation.Color.Rgb Shown(Control line, IBrush? sheet)
    {
        var opacity = 1.0;
        for (Visual? v = line; v is not null and not PocketMusic.DesignSystem.Controls.BottomSheet; v = v.GetVisualParent())
        {
            opacity *= v.Opacity;
        }

        return Of(sheet).Mix(Of(((Border)line).Background), opacity);
    }
}
