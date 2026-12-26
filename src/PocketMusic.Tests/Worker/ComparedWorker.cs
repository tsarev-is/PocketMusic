using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Worker;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Worker;

/// <summary>
/// One worker process for the tests of a fixture. Every calculation is done by it and here, and the two answers have to be the same to the last digit.
/// </summary>
internal sealed class ComparedWorker : IDisposable
{
    private readonly TestLog _log = new();
    private readonly WorkerProcess _process = new();
    private readonly WorkerClient _client;

    public ComparedWorker() => _client = new WorkerClient(_process, _log, TimeProvider.System);

    public int Answers { get; private set; }

    public IHeavyQueries For(TempLibrary library) => new Compared(this, library);

    public void Dispose()
    {
        _client.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(_process.WaitForEnd(TimeSpan.FromSeconds(20)), Is.True, "the worker ends when the app is gone");
            Assert.That(_log.Entries.Select(entry => entry.Message), Is.Empty, "the worker answered everything");
            Assert.That((Answers > 0, _process.Starts), Is.EqualTo((true, 1)).Or.EqualTo((false, 0)));
        });
    }

    private sealed class Compared(ComparedWorker worker, TempLibrary library) : IHeavyQueries
    {
        private readonly LocalHeavyQueries _here = new(library.Database, NullLogger.Instance);
        private readonly RemoteHeavyQueries _there = new(worker._client, library.Writer, worker._log.For<RemoteHeavyQueries>());

        public IEnumerable<IReadOnlyList<EditionDraft>?> MakeEditions(EditionRequest request, CancellationToken cancellationToken)
        {
            using var here = _here.MakeEditions(request, cancellationToken).GetEnumerator();
            using var there = _there.MakeEditions(request, cancellationToken).GetEnumerator();
            while (here.MoveNext())
            {
                Assert.That(there.MoveNext(), Is.True);
                worker.Answers++;
                Assert.That(Json(there.Current), Is.EqualTo(Json(here.Current)));
                yield return there.Current;
            }

            Assert.That(there.MoveNext(), Is.False);

            static string Json(IReadOnlyList<EditionDraft>? drafts) => JsonSerializer.Serialize([drafts!], HeavyJson.Default.IReadOnlyListEditionDraftArray);
        }

        public DuplicateReport FindDuplicates(CancellationToken cancellationToken)
        {
            worker.Answers++;
            var (here, there) = (_here.FindDuplicates(cancellationToken), _there.FindDuplicates(cancellationToken));
            Assert.That(Json(there), Is.EqualTo(Json(here)));
            return there;

            static string Json(DuplicateReport report) => JsonSerializer.Serialize(report, HeavyJson.Default.DuplicateReport);
        }
    }
}
