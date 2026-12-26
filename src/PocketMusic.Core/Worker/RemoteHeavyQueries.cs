using System.Globalization;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Recommendations.Editions;

namespace PocketMusic.Core.Worker;

/// <summary>
/// Has the worker calculate from the file of the library. Whatever it does not answer is calculated here.
/// </summary>
/// <param name="worker">
/// The worker.
/// </param>
/// <param name="writer">
/// The writer of the library: the worker reads it only after the migrations.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class RemoteHeavyQueries(WorkerClient worker, LibraryDbWriter writer, ILogger<RemoteHeavyQueries> logger) : IHeavyQueries
{
    private readonly LocalHeavyQueries _here = new(writer.Database, logger);

    /// <inheritdoc />
    public IEnumerable<IReadOnlyList<EditionDraft>?> MakeEditions(EditionRequest request, CancellationToken cancellationToken)
    {
        for (var done = 0; done < request.Lists.Count;)
        {
            // An edition leans on the one before it of the same list, which is written in between: it goes into the next request.
            var lists = new HashSet<string>(StringComparer.Ordinal);
            var part = request with { Lists = [.. request.Lists.Skip(done).TakeWhile(list => lists.Add(list.Generator))] };
            done += part.Lists.Count;
            var answer = Ask(WorkerMessage.Editions, new(writer.Database.Path, Editions: part, Culture: CultureInfo.CurrentUICulture.Name),
                frame => frame.Read(HeavyJson.Default.IReadOnlyListEditionDraftArray) is { } made && made.Length == part.Lists.Count && !made.Contains(null) ? made : null,
                cancellationToken);
            foreach (var drafts in answer ?? _here.MakeEditions(part, cancellationToken))
            {
                yield return drafts;
            }
        }
    }

    /// <inheritdoc />
    public DuplicateReport FindDuplicates(CancellationToken cancellationToken) =>
        Ask(WorkerMessage.Duplicates, new(writer.Database.Path, Culture: CultureInfo.CurrentUICulture.Name), frame => frame.Read(HeavyJson.Default.DuplicateReport), cancellationToken)
        ?? _here.FindDuplicates(cancellationToken);

    private T? Ask<T>(WorkerMessage kind, WorkerRequest request, Func<WorkerFrame, T?> read, CancellationToken cancellationToken)
        where T : class
    {
        var answer = writer.Ready.IsCompletedSuccessfully ? worker.Ask(kind, request, read, cancellationToken) : null;
        if (answer is null)
        {
            logger.LogInformation($"{kind}: calculated without the worker.");
        }

        return answer;
    }
}
