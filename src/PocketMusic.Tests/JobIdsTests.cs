using System.Text.RegularExpressions;

namespace PocketMusic.Tests;

/// <summary>
/// The ids of the jobs the app hands to the Android job scheduler: a job scheduled under an id another job holds replaces it, and
/// cancelling it cancels the other.
/// </summary>
[Category("Smoke")]
public sealed partial class JobIdsTests
{
    [Test]
    public void EveryJobHasAnIdOfItsOwn()
    {
        var ids = new List<(string Name, int Id)>();
        foreach (var file in Directory.EnumerateFiles(RepositoryPaths.File("src", "PocketMusic.Android"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
        {
            ids.AddRange(JobId().Matches(File.ReadAllText(file))
                .Select(match => ($"{Path.GetFileNameWithoutExtension(file)}.{match.Groups[1].Value}", int.Parse(match.Groups[2].Value))));
        }

        var batch = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "Work", "MaintenanceBatchScheduler.cs"));
        var first = int.Parse(Constant("FirstJobId").Match(batch).Groups[1].Value);
        var count = int.Parse(Constant("JobIdCount").Match(batch).Groups[1].Value);
        ids.RemoveAll(id => id.Name.EndsWith(".FirstJobId", StringComparison.Ordinal));
        ids.AddRange(Enumerable.Range(first, count).Select(id => ("MaintenanceBatchScheduler", id)));
        var analysis = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Core", "Analysis", "AnalysisJobQueue.cs"));
        ids.AddRange(new[] { "Imports", "Collection", "Lookup", "Sound" }.Select(name => ("AnalysisJobQueue." + name, int.Parse(Constant(name).Match(analysis).Groups[1].Value))));

        Assert.That(ids.Select(id => id.Name), Does.Contain("DownloadJobService.JobId").And.Contain("EditionScheduler.ChargingJobId").And.Contain("EditionScheduler.NetworkNextJobId"));
        Assert.That(ids, Does.Contain(("WishlistRecheckJobs.JobId", 7017)).And.Contain(("RecapScheduler.JobId", 7018)));
        Assert.That(ids, Does.Contain(("PodcastJobs.JobId", 7025)));
        Assert.That(ids, Does.Contain(("AnalysisJobQueue.Sound", 7203)));
        Assert.That(ids.Select(id => id.Id), Is.SupersetOf(Enumerable.Range(7005, 21)));
        Assert.That(ids.Select(id => id.Id), Does.Not.Contain(7004), "Reserved for cancellation of the persisted 0.4.0 feed job.");
        var startup = File.ReadAllText(RepositoryPaths.File("src", "PocketMusic.Android", "MainApplication.cs"));
        Assert.That(startup, Does.Contain(".Cancel(7004)"));
        var shared = ids.GroupBy(id => id.Id).Where(group => group.Count() > 1).Select(group => string.Join(" = ", group.Select(id => id.Name)) + $" = {group.Key}");
        Assert.That(shared, Is.Empty);
    }

    [GeneratedRegex(@"const int (\w*JobId)\s*=\s*(\d+);")]
    private static partial Regex JobId();

    private static Regex Constant(string name) => new($@"\b{name}\s*=\s*(\d+)");
}
