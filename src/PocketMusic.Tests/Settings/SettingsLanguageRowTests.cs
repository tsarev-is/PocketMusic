using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using PocketMusic.Settings;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Settings;

/// <summary>
/// The row «Язык» of «Оформление»: the current language and the way to the system choice of the app language.
/// </summary>
public sealed class SettingsLanguageRowTests
{
    [TestCase(null, "en", "Как в системе: English")]
    [TestCase(null, "ru", "Как в системе: Русский")]
    [TestCase("en", "en", "English")]
    [TestCase("ru", "ru", "Русский")]
    public void TheValueNamesTheLanguageInItself(string? chosen, string current, string expected) =>
        Assert.That(SettingsText.Language(chosen, current), Is.EqualTo(expected));

    [Test, SetUICulture("en-US")]
    public void InEnglishTheSystemChoiceIsEnglish() =>
        Assert.That(SettingsText.Language(null, "en"), Is.EqualTo("System default: English"));

    [Test]
    public void TheModelOpensTheSystemChoice()
    {
        var language = new FakeLanguage(null, "en");
        using var settings = new SettingsViewFixture(language: language);
        Assert.That(settings.Model.HasLanguage, Is.True);
        Assert.That(settings.Model.LanguageValue, Is.EqualTo("Как в системе: English"));
        settings.Model.OpenLanguage();
        Assert.That(language.Opened, Is.EqualTo(1));
    }

    [Test]
    public void WithoutAPlatformChoiceThereIsNoRow()
    {
        using var settings = new SettingsViewFixture();
        Assert.That(settings.Model.HasLanguage, Is.False);
    }

    [AvaloniaTest]
    public async Task TheRowShowsTheLanguageAndOpensTheSystemChoice()
    {
        var language = new FakeLanguage(null, "en");
        await using var shell = ShellHarness.Create();
        using var settings = new SettingsViewFixture(shell.Navigator, language: language);
        using var services = SettingsViewTests.Register(shell, settings, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var page = (SettingsView)shell.Shell.SelectedTab.Stack.Top.View!;
        shell.Click((Button)SettingsViewTests.Row(page, "Оформление").FocusTarget);
        var row = SettingsViewTests.Row(shell.View.Sheets, "Язык");

        Assert.That(row.Value, Is.EqualTo("Как в системе: English"));
        var button = (Button)row.FocusTarget;
        button.BringIntoView();
        shell.Pump();
        shell.Click(button);
        ShellHarness.PumpUntil(() => language.Opened == 1);
    }

    private sealed class FakeLanguage(string? chosen, string current) : IAppLanguage
    {
        public int Opened { get; private set; }

        public string? Chosen => chosen;

        public string Current => current;

        public void OpenSystemSettings() => Opened++;
    }
}
