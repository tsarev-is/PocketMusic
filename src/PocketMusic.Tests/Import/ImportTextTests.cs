using PocketMusic.Core.Library.Import;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Import;

/// <summary>
/// Texts of the import: the table of reasons and the forms of the numbers.
/// </summary>
public sealed class ImportTextTests
{
    [TestCase(0, "")]
    [TestCase(1, "1 файл ждёт импорта")]
    [TestCase(2, "2 файла ждут импорта")]
    [TestCase(3, "3 файла ждут импорта")]
    [TestCase(5, "5 файлов ждут импорта")]
    [TestCase(11, "11 файлов ждут импорта")]
    [TestCase(21, "21 файл ждёт импорта")]
    public void PendingFiles_AgreeWithTheCount(int files, string expected)
    {
        Assert.That(ImportTexts.PendingFiles(files), Is.EqualTo(expected));
    }

    [Test]
    public void Strip_SaysTheCountOrTheErrors()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ImportTexts.Progress(3, 12), Is.EqualTo("Импорт: 3 из 12"));
            Assert.That(ImportTexts.Errors(2), Is.EqualTo("Ошибки импорта: 2 · Подробнее"));
        });
    }

    [TestCase(12, 0, "Добавлено 12 треков")]
    [TestCase(1, 0, "Добавлен 1 трек")]
    [TestCase(3, 0, "Добавлено 3 трека")]
    [TestCase(5, 1, "Добавлено 5 треков, 1 с ошибкой")]
    [TestCase(5, 2, "Добавлено 5 треков, 2 с ошибками")]
    [TestCase(0, 3, "Добавлено 0 треков, 3 с ошибками")]
    public void Summary_FormsOfTheTracksAndTheFailures(int added, int failed, string expected)
    {
        Assert.That(ImportTexts.Summary(added, failed), Is.EqualTo(expected));
    }

    [TestCase(ImportReasons.UnsupportedFormat, "Формат не поддерживается")]
    [TestCase(ImportReasons.Unreadable, "Файл повреждён или не читается")]
    [TestCase(ImportReasons.NoSpace, "Не хватает места")]
    [TestCase(ImportReasons.ReceiveFailed, "Не удалось получить файл. Поделитесь им ещё раз")]
    [TestCase(ImportReasons.SourceMissing, "Файл не найден")]
    [TestCase(ImportReasons.Lost, "Файл потерян при импорте")]
    [TestCase(ImportReasons.ZipCorrupt, "Архив повреждён")]
    [TestCase(ImportReasons.ZipEncrypted, "Архив защищён паролем")]
    [TestCase(ImportReasons.ZipLimits, "Архив превышает ограничения")]
    [TestCase(ImportReasons.AlreadyInLibrary, "Уже в коллекции")]
    public void Reason_TextsOfTheTable(string reason, string expected)
    {
        Assert.That(ImportTexts.Reason(reason, null), Is.EqualTo(expected));
    }

    [Test]
    public void Reason_UndeletedSourceNamesThePath()
    {
        Assert.That(
            ImportTexts.Reason(ImportReasons.SourceNotRemoved, "/storage/emulated/0/Download/Music/a.mp3"),
            Is.EqualTo("Исходный файл не удалён: /storage/emulated/0/Download/Music/a.mp3"));
    }

    [TestCase(ImportItemState.Staged, "В очереди")]
    [TestCase(ImportItemState.WaitingAccess, "Ждёт доступа")]
    [TestCase(ImportItemState.Publishing, "Копируется")]
    [TestCase(ImportItemState.Done, "Готово")]
    [TestCase(ImportItemState.AlreadyInLibrary, "Уже в коллекции")]
    public void RowText_StatesOfALine(ImportItemState state, string expected)
    {
        Assert.That(ImportTexts.RowText(new ImportRow(1, "a.mp3", state, null, null, null)), Is.EqualTo(expected));
    }

    [Test]
    public void CanRetry_OnlyForNoSpace()
    {
        Assert.Multiple(() =>
        {
            Assert.That(new ImportRow(1, "a.mp3", ImportItemState.Failed, ImportReasons.NoSpace, null, null).CanRetry, Is.True);
            Assert.That(new ImportRow(1, "a.mp3", ImportItemState.Failed, ImportReasons.Unreadable, null, null).CanRetry, Is.False);
        });
    }

    [Test]
    public void Texts_HaveNoEmDash()
    {
        var texts = typeof(ImportTexts).GetFields()
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Concat(
            [
                ImportTexts.Errors(1),
                ImportTexts.Reason(ImportReasons.ReceiveFailed, null),
                ImportTexts.SpaceWarning(new FolderSpaceEstimate(2_000_000_000, 1_000_000_000, true)),
            ]);

        Assert.That(texts, Has.None.Contain('—'));
    }

    [Test]
    public void SpaceWarning_SaysHowMuchIsNeededAndOffersTheMove()
    {
        var warning = ImportTexts.SpaceWarning(new FolderSpaceEstimate(2_000_000_000, 1_000_000_000, SuggestMove: true));

        Assert.Multiple(() =>
        {
            Assert.That(warning, Does.StartWith("Не хватает места: нужно 2 ГБ, свободно 1 ГБ."));
            Assert.That(warning, Does.Contain("Перенести"));
            Assert.That(ImportTexts.SpaceWarning(new FolderSpaceEstimate(1, 2, false)), Is.Empty);
        });
    }

    [Test]
    public void FolderLine_NamesTheFolderItsCountAndSize()
    {
        var folder = new FoundFolder("/x/Download/Music", "Download/Music", [new FoundFile("/x/a.mp3", 1_200_000), new FoundFile("/x/b.mp3", 300_000)]);

        Assert.That(ImportTexts.FolderLine(folder), Is.EqualTo("Download/Music: 2 файла, 1,5 МБ"));
    }
}
