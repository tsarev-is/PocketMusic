using PocketMusic.Core.Sources.Imports;

namespace PocketMusic.Tests.Import;

/// <summary>
/// Which files of a share are taken when Android gives its intent once more.
/// </summary>
public sealed class SharedFileLedgerTests
{
    private static readonly string[] Shared = ["content://a", "content://b", "content://c"];
    private static readonly string[] Many = Enumerable.Range(0, SharedFileLedger.MostSaved + 3).Select(i => "content://" + i).ToArray();

    private string _folder = null!;

    [SetUp]
    public void Create() => _folder = Path.Combine(Path.GetTempPath(), "shared-files-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
        else
        {
            File.Delete(_folder);
        }
    }

    // What the next process takes from the state, as the activity asks for it.
    private static IReadOnlyList<string> Next(SharedFileLedger ledger, SavedShare? state, string[] shared)
    {
        var listed = ledger.Open(state?.FileName);
        return ledger.Again(state?.Addresses ?? listed, shared);
    }

    private string[] Files() => Directory.Exists(_folder) ? Directory.GetFiles(_folder) : [];

    [Test]
    public void OnlyTheFilesThatWereNotReceived_AreTakenByTheNextProcess()
    {
        var first = new SharedFileLedger(_folder);
        first.Take(Shared);
        first.Receive(["content://b"]);
        var saved = first.Save();
        Assert.That(saved.Addresses, Is.EquivalentTo(new[] { "content://a", "content://c" }));
        Assert.That(saved.FileName, Is.Null);
        Assert.That(Next(new(_folder), saved, Shared), Is.EquivalentTo(saved.Addresses!));

        first.Receive(Shared);
        Assert.That(first.Save().Addresses, Is.Empty);
        Assert.That(Next(new(_folder), first.Save(), Shared), Is.Empty, "a share that was received is not imported twice");
    }

    [Test]
    public void WithoutASavedState_TheWholeShareIsTakenAgain() =>
        Assert.That(Next(new(_folder), null, Shared), Is.EqualTo(Shared));

    [Test]
    public void AnActivityMadeAnewInTheSameProcess_TakesNothingTwice()
    {
        var ledger = new SharedFileLedger(_folder);
        ledger.Take(Shared);
        Assert.That(Next(ledger, ledger.Save(), Shared), Is.Empty, "the files are still being received");

        ledger.Take(Many);
        var saved = ledger.Save();
        Assert.That(Next(ledger, saved, Many), Is.Empty);
        ledger.Open(null);
        Assert.That(Files(), Has.Length.EqualTo(1), "a new activity does not delete the list of its own process");
    }

    [Test]
    public void AShareTooLongForTheState_IsKeptInAFileUntilItIsReceived()
    {
        var first = new SharedFileLedger(_folder);
        first.Take(Many);
        first.Receive([Many[0]]);
        var saved = first.Save();
        Assert.That(saved.Addresses, Is.Null, "the state holds only the name");
        Assert.That(Files().Select(Path.GetFileName), Is.EqualTo(new[] { saved.FileName }));

        var second = new SharedFileLedger(_folder);
        var left = Next(second, saved, Many);
        Assert.That(left, Is.EquivalentTo(Many.Skip(1)), "the file received before is not taken again");

        second.Take(left);
        second.Receive([Many[1]]);
        Assert.That(second.Save().FileName, Is.EqualTo(saved.FileName), "a state saved before names the same list");
        Assert.That(Files(), Has.Length.EqualTo(1));
        second.Receive(left.Take(left.Count - 1));
        Assert.That(Files(), Has.Length.EqualTo(1));
        second.Receive(left);
        Assert.That(Files(), Is.Empty);
        Assert.That(Next(new(_folder), saved, Many), Is.Empty, "a list that is gone was received whole");
    }

    [Test]
    public void AListThatNoStateNames_IsDeletedAtTheNextStart()
    {
        var first = new SharedFileLedger(_folder);
        first.Take(Many);
        first.Save();
        File.WriteAllText(Path.Combine(_folder, "cut.part"), "content://0");

        Assert.That(new SharedFileLedger(_folder).Open(null), Is.Null);
        Assert.That(Files(), Is.Empty);
    }

    [Test]
    public void AListThatCannotBeWrittenOrRead_LeavesTheShareToItsIntent()
    {
        File.WriteAllText(_folder, "a file in the place of the folder");
        var first = new SharedFileLedger(_folder);
        first.Take(Many);
        var saved = first.Save();
        Assert.That(saved, Is.EqualTo(new SavedShare(null, null)));
        Assert.That(Next(new(_folder), saved, Many), Is.EqualTo(Many));

        File.Delete(_folder);
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "empty"), string.Empty);
        Assert.That(Next(new(_folder), new(null, "empty"), Many), Is.EqualTo(Many));
    }
}
