using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// The pass over the covers of the whole collection gives way to the screen and does not begin anew with every pause.
/// </summary>
public sealed class CoverRefreshScheduleTests
{
    [Test]
    public async Task PausesOnTheScreenStartNoPassAndLeavingItGoesOn()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var presence = new AppPresence { IsVisible = true };
        var work = new CoverRefreshWork(rig.CoverPolicy, rig.Playing, presence);
        using var coordinator = Coordinator(rig, work, presence);
        await coordinator.StartAsync();

        for (var i = 0; i < 5; i++)
        {
            rig.Playing.Play(1);
            rig.Playing.Pause();
        }

        Assert.That(Passes(rig, work), Is.Zero);
        Assert.That(await work.NextAsync(null, 50, default), Is.Empty, "also a job that was waiting already");

        presence.IsVisible = false;
        Assert.That(Passes(rig, work), Is.EqualTo(1));
    }

    [Test]
    public async Task APauseLetsThePassGoOnAndBeginsItAnewOnlyAfterHours()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var work = new CoverRefreshWork(rig.CoverPolicy, rig.Playing);
        using var coordinator = Coordinator(rig, work, null);
        await coordinator.StartAsync();
        var key = "maintenance.cursor." + work.Name;

        rig.Settings.Set(key, "7");
        rig.Playing.Play(1);
        rig.Playing.Pause();
        Assert.That(rig.Batches.CursorOf(work.Name), Is.EqualTo(7), "from where it was");

        rig.Library.Time.Advance(TimeSpan.FromHours(6));
        rig.Playing.Play(1);
        rig.Playing.Pause();
        Assert.That(rig.Batches.CursorOf(work.Name), Is.Null);
    }

    private static int Passes(MetadataRig rig, CoverRefreshWork work) => rig.Scheduler.Scheduled.Count(name => name == work.Name);

    private static EnrichmentCoordinator Coordinator(MetadataRig rig, CoverRefreshWork work, AppPresence? presence) => new(rig.Store, rig.Work, rig.Engine, rig.Rewriter, rig.Batches,
        rig.Services, rig.Library.Events, rig.Playing, rig.Connectivity, rig.Library.Storage, rig.Library.Time, rig.Library.Log.For<EnrichmentCoordinator>(), work, presence);
}
