using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Car;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources.Imports;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// The texts the core composes (Android Auto, list totals, reasons, import names) follow the interface language.
/// </summary>
public sealed class CoreTextsLanguageTests
{
    [Test, SetUICulture("en-US")]
    public void InEnglish()
    {
        Assert.Multiple(() =>
        {
            Assert.That(CarTexts.Home, Is.EqualTo("Home"));
            Assert.That(CarTexts.MyRadio, Is.EqualTo("My Radio"));
            Assert.That(CarTexts.NotFound(" Кино "), Is.EqualTo("Not found in your collection: Кино"));
            Assert.That(CarBrowseTree.Root.Title, Is.EqualTo("Home"));
            Assert.That(new ListTotals(21, 0).Format(Section.Folders), Is.EqualTo("21 folders"));
            Assert.That(new ListTotals(1, 0).Format(Section.Folders), Is.EqualTo("1 folder"));
            Assert.That(ContinueService.QueueTitle, Is.EqualTo("Queue"));
            Assert.That(Replacement.MoreSpace, Is.EqualTo("more space"));
            Assert.That(HistoryImportService.OriginLabel(ExportKind.Csv), Is.EqualTo("From CSV"));
        });
    }

    [Test]
    public void InRussianAsBefore()
    {
        Assert.Multiple(() =>
        {
            Assert.That(CarTexts.Home, Is.EqualTo("Главная"));
            Assert.That(CarTexts.SearchSource(" Кино "), Is.EqualTo("поиска „Кино“"));
            Assert.That(CarBrowseTree.Root.Title, Is.EqualTo("Главная"));
            Assert.That(new ListTotals(21, 0).Format(Section.Folders), Is.EqualTo("21 папка"));
            Assert.That(new ListTotals(5, 0).Format(Section.Folders), Is.EqualTo("5 папок"));
            Assert.That(ContinueService.QueueTitle, Is.EqualTo("Очередь"));
            Assert.That(Replacement.MoreSpace, Is.EqualTo("больше места"));
            Assert.That(HistoryImportService.OriginLabel(ExportKind.Csv), Is.EqualTo("Из CSV"));
        });
    }
}
