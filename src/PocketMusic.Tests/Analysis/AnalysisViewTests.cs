using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Interactivity;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Settings;
using PocketMusic.Tests.Settings;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.AcoustId;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Player;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Extractor;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;
using PocketMusic.ViewModels;
using PocketMusic.Views;

namespace PocketMusic.Tests.Analysis;

public sealed class AnalysisViewTests
{
    [AvaloniaTest]
    public async Task TrackSheetShowsMeasured128WhenTheFileDeclared320()
    {
        await using var library = await TempLibrary.CreateAsync();
        var indexed = await library.IndexAsync(library.Lib("track.mp3"), new TagSnapshot { Title = "Track", Bitrate = 320 });
        var store = new AnalysisStore(library.Writer, library.Time, library.Events);
        var measured = AnalysisWorkTests.Measure() with { Profile = new(128, new("mp3", 320)) };
        await store.CompleteAsync(indexed.FileId, 0, measured, AnalysisState.Done, default);
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO provenance(file_id,source,fetched_at,original_format,original_bitrate,original_codec)
            VALUES(@id,'download',1,'tag profile',320,'mp3')
            """, ("@id", indexed.FileId)));
        var details = await new ShellQueries(library.Database).GetTrackDetailsAsync(indexed.TrackId!.Value);
        var sheet = PlayerSheets.About(TrackInfo.Build(details, null, LoudnessMode.Auto));
        var window = DesignTestApp.Show(sheet);
        try
        {
            var text = sheet.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.That(text, Does.Contain("128 кбит/с").And.Not.Contain("320 кбит/с").And.Not.Contain("MP3 320"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TrackSheetShowsTheGainSourceAndAdvisoryObservation()
    {
        var file = new TrackFileDetails(1, "/Library/music.flac", 100, 1, "share", "flac", "flac", 800, 44100, 16, 2, null, null);
        foreach (var (details, label) in new[]
        {
            (file, "ещё не рассчитана"),
            (file with { AnalysisState = "done", CalculatedTrackGain = -10, BandLimitHz = 16000 }, "рассчитано"),
            (file with { AnalysisState = "done", TrackGainDb = -3 }, "из тегов"),
            (file with { AnalysisState = "done" }, "не определена"),
        })
        {
            var sheet = PlayerSheets.About(TrackInfo.Build(details, null, LoudnessMode.Auto));
            var window = DesignTestApp.Show(sheet);
            try
            {
                var lines = sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.That(lines, Does.Contain(label));
                if (details.BandLimitHz.HasValue)
                    Assert.That(lines, Does.Contain("Срез на 16 кГц. Возможно, из 128 кбит/с").And.Contain("−10,0 дБ"));
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaTest]
    public void LoudnessSectionSeparatesSourceAndAppliedGainAndUsesTheModePickerWording()
    {
        var file = new TrackFileDetails(1, "/album/silent.flac", 100, 1, "share", "flac", "flac", 800, 44100, 16, 2, null, null)
            { AnalysisState = AnalysisState.Done, CalculatedAlbumGain = -3.3 };
        var silent = TrackInfo.Build(file, null, LoudnessMode.Off);
        Assert.That(silent.Loudness, Does.Contain(new TrackInfoLine("Источник", "не определена"))
            .And.Contain(new TrackInfoLine("Альбом", "−3,3 дБ")).And.Contain(new TrackInfoLine("Режим", "Выкл")));
        Assert.That(silent.All.Select(l => l.Value), Does.Not.Contain("Нет данных, усиление не применяется"));
        var playing = TrackInfo.Build(file, new LoudnessInfo(LoudnessBasis.Album, -3.3), LoudnessMode.Auto);
        Assert.That(playing.Loudness.Single(l => l.Label == "Применено").Value, Does.Contain("−3,3 дБ"));
        Assert.That(playing.Format.Select(l => l.Label), Does.Not.Contain("Громкость").And.Not.Contain("Источник"));
    }

    [AvaloniaTest]
    public void RefreshKeepsScrollAndQueuedFeedbackByItsSection()
    {
        var file = new TrackFileDetails(1, "/song.mp3", 100, 1, "share", "mp3", "mp3", 128, 44100, 16, 2, null, null);
        var info = TrackInfo.Build(file with { AnalysisState = "failed" }, null, LoudnessMode.Auto) with { CheckAgain = () => Task.CompletedTask };
        var sheet = PlayerSheets.About(info);
        sheet.MaxHeight = 350;
        var window = DesignTestApp.Show(sheet);
        try
        {
            var body = (PlayerSheets.AboutBody)sheet.Body.Content!;
            var button = body.Children.OfType<Button>().Single();
            var headings = body.Children.OfType<TextBlock>().ToDictionary(t => t.Text!, t => body.Children.IndexOf(t));
            Assert.That(body.Children.IndexOf(button), Is.InRange(headings["Формат"] + 1, headings["Громкость"] - 1));
            sheet.Body.Offset = new Avalonia.Vector(0, 100);
            window.UpdateLayout();
            var offset = sheet.Body.Offset;
            Assert.That(offset.Y, Is.GreaterThan(0));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            body.Update(TrackInfo.Build(file with { AnalysisState = "pending" }, null, LoudnessMode.Auto));
            window.UpdateLayout();
            Assert.That(sheet.Body.Offset, Is.EqualTo(offset));
            Assert.That(body.Children, Does.Contain(button));
            Assert.That(button.Content, Is.EqualTo("В очереди"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ChargingSwitchWritesThePolicyAndProgressDisappearsWhenComplete()
    {
        await using var library = await TempLibrary.CreateAsync();
        var store = new AnalysisStore(library.Writer, library.Time, library.Events);
        var preferences = new AnalysisPreferences(new MemorySettings());
        var first = await library.IndexAsync(library.Lib("first.mp3"), new TagSnapshot { Title = "First" });
        await library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<1000)
            INSERT INTO file(path,size,mtime,container,codec,tags_read_at) SELECT 'track-'||i,1,1,'mp3','mp3',1 FROM n;
            UPDATE file_analysis SET state='done' WHERE file_id<>@first;
            """, ("@first", first.FileId)));
        using var settings = new SettingsViewFixture(analysisPreferences: preferences, analysis: store, library: library.Events);
        var view = new StorageSettingsView(settings.Model);
        var window = DesignTestApp.Show(view);
        try
        {
            ShellHarness.PumpUntil(() => settings.Model.AnalysisProgress != null);
            var text = settings.Model.AnalysisProgress!;
            Assert.That(text.Replace(' ', ' ').Replace(' ', ' '), Is.EqualTo("Анализ библиотеки: 1 000 из 1 001"));
            Assert.That(text, Does.Not.Contain("1 000"));
            var row = SettingsViewTests.Row(view, "Анализ только на зарядке");
            Assert.That(row.IsOn, Is.True);
            ((Button)row.FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(preferences.OnlyCharging, Is.False);
            var progress = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == settings.Model.AnalysisProgress);
            Assert.That(progress.IsVisible, Is.True);
            await store.CompleteAsync(first.FileId, 0, AnalysisWorkTests.Measure(), AnalysisState.Done, default);
            ShellHarness.PumpUntil(() => !progress.IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AFileTheAppClosedOnSaysSoAndOffersOnlyTheManualRetry()
    {
        var file = new TrackFileDetails(1, "/Library/music.mp3", 100, 1, "share", "mp3", "mp3", 64, 22050, 16, 1, null, null);
        var retried = 0;
        var info = TrackInfo.Build(file with { AnalysisState = "failed", AnalysisError = "app_exited" }, null, LoudnessMode.Auto) with
        {
            CheckAgain = () => { retried++; return Task.CompletedTask; },
        };
        Assert.That(info.Format, Does.Contain(new TrackInfoLine("Анализ", "Анализ прервался: приложение закрылось")));
        var sheet = PlayerSheets.About(info);
        var window = DesignTestApp.Show(sheet);
        try
        {
            var button = sheet.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Проверить снова");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(retried, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TrackSheetActionsAndVerificationLabelsMatchTheirOutcomes()
    {
        var file = new TrackFileDetails(1, "/Library/music.flac", 100, 1, "share", "flac", "flac", 800, 44100, 16, 2, null, null);
        foreach (var (state, label, verification, verificationLabel) in new[]
        {
            ("failed", "Файл не декодируется", "deferred", "Отложено: сервис недоступен"),
            ("unsupported", "Формат не поддерживается", "key_required", "Нужен ключ AcoustID"),
            ("done", "не определена", "other_recording", "Возможно, другая запись"),
            ("done", "не определена", "confirmed", "Проверено AcoustID"),
            ("done", "не определена", "unrecognized", "Не распознано"),
            ("done", "не определена", "disabled", "Выключено"),
            ("done", "не определена", "application_key_unavailable", "Распознавание AcoustID недоступно в этой версии приложения"),
            ("done", "не определена", "invalid_request", "Сервис не принял отпечаток"),
        })
        {
            int calls = 0;
            Task Invoke() { calls++; return Task.CompletedTask; }
            var info = TrackInfo.Build(file with { AnalysisState = state, Verification = verification }, null, LoudnessMode.Auto) with
            {
                CheckAgain = state == "done" ? null : Invoke,
                Recognize = state == "done" ? Invoke : null,
            };
            var sheet = PlayerSheets.About(info);
            var window = DesignTestApp.Show(sheet);
            try
            {
                var lines = sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
                Assert.That(lines, Does.Contain(label).And.Contain(verificationLabel));
                if (state != "done") Assert.That(lines, Does.Contain("измерение недоступно").And.Not.Contain("ещё не рассчитана"));
                var name = state == "done" ? "Распознать" : "Проверить снова";
                var button = sheet.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(AutomationProperties.GetName(button), Is.EqualTo("В очереди"));
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaTest]
    public async Task OwnerCanCorrectAnInvalidKeyAndSaveItFromTheKeyScreen()
    {
        await using var library = await TempLibrary.CreateAsync();
        var secret = new SecretStore(Path.Combine(library.Root, "secrets.bin"), new FakeDeviceKeyWrapper(), NullLogger<SecretStore>.Instance);
        var account = new AcoustIdAccount(library.Writer, secret, new("fixture"));
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id));
        var model = new ExternalServicesViewModel(new ExternalServices(new MemorySettings()), runtime, account);
        var view = new ExternalServicesView(model);
        var window = DesignTestApp.Show(view);
        try
        {
            ShellHarness.PumpUntil(() => model.CanEditKey);
            SettingsViewTests.ButtonNamed(view, "Добавить ключ").Command!.Execute(null);
            var input = view.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.That(input.IsVisible, Is.True);
            Assert.That(input.IsFocused, Is.True);
            var save = SettingsViewTests.ButtonNamed(view, "Сохранить");
            async Task EnterAndSave(string key)
            {
                input.Text = key;
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)save.Command!).ExecutionTask!;
            }

            await EnterAndSave("has spaces");
            Assert.That(model.KeyHint, Is.EqualTo("Не удалось сохранить ключ AcoustID"));
            Assert.That((await account.StatusAsync()).HasKey, Is.False);
            await EnterAndSave("owner-test-key");
            Assert.That(account.GetSecret(await account.StatusAsync()), Is.EqualTo("owner-test-key"));
            Assert.That(input.Text, Is.Null.Or.Empty);
            Assert.That(input.IsVisible, Is.False);
            Assert.That(model.KeyHint, Is.EqualTo("Ключ AcoustID сохранён"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task KeyScreenShowsEmptyRequiredAndRejectedStatesWithoutDisplayingTheKey()
    {
        await using var library = await TempLibrary.CreateAsync();
        var secret = new SecretStore(Path.Combine(library.Root, "secrets.bin"), new FakeDeviceKeyWrapper(), NullLogger<SecretStore>.Instance);
        var account = new AcoustIdAccount(library.Writer, secret, new("fixture"));
        var bundled = new ExtractorVersion("bundled", "1", true);
        var runtime = new ExtractorSettingsViewTests.FakeRuntime(new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id));
        foreach (var (block, hint, action) in new[]
        {
            ("", "Необязательный ключ AcoustID", "Добавить ключ"),
            ("application", "Распознавание AcoustID недоступно в этой версии приложения", ""),
            ("required", "Нужен бесплатный ключ AcoustID", "Добавить ключ"),
            ("rejected", "Ключ AcoustID не принят. Проверьте ключ на сайте AcoustID", "Изменить ключ"),
        })
        {
            if (block == "rejected") await account.SaveAsync("private-test-key");
            if (block is not ("" or "application")) await library.Writer.ExecuteAsync(c => c.Execute(
                "INSERT OR REPLACE INTO app_state(key,value) VALUES('acoustid.key-status',@block)", ("@block", block)));
            var view = new ExternalServicesView(new ExternalServicesViewModel(new ExternalServices(new MemorySettings()), runtime,
                block == "application" ? new AcoustIdAccount(library.Writer, secret, new(null)) : account));
            var window = DesignTestApp.Show(view);
            try
            {
                ShellHarness.PumpUntil(() => view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == hint));
                Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == hint).Classes, Does.Contain("TextSubhead"));
                Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text),
                    Does.Contain("Отпечаток и длительность файла после импорта, скачивания или по кнопке «Распознать»"));
                var actions = view.GetVisualDescendants().OfType<Button>().Where(b => b.IsVisible).Select(b => b.Content).ToList();
                if (block == "application") Assert.That(actions, Does.Not.Contain("Добавить ключ").And.Not.Contain("Изменить ключ"));
                else Assert.That(actions, Does.Contain(action));
                Assert.That(view.GetVisualDescendants().OfType<TextBox>().Single().Text, Is.Null.Or.Empty);
            }
            finally { window.Close(); }
        }
    }
}
