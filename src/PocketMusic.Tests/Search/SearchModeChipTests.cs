using Avalonia.Headless.NUnit;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Online;
using PocketMusic.Search;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

public sealed class SearchModeChipTests
{
    [AvaloniaTest]
    public async Task EachModeKeepsItsOwnChipAndOnlyTheOnlineChipSurvivesRestart()
    {
        var source = new FakeSource { Results = _ => [Raws.Album("MPREb_okcomputer", "OK Computer", "Radiohead")] };
        var settings = new MemorySettings();
        var rig = SearchRig.Start(online: lib => OnlineRig.Create(lib, [source], new FakeNetwork { IsConnected = true }),
            settings: settings, session: lib => new SearchSessionStore(lib.Writer, lib.Time));
        await using var harness = rig.Harness;
        var model = rig.Model;
        await model.SelectModeAsync(SearchMode.FindAndDownload);
        await model.SubmitAsyncWith("radiohead");
        await model.SelectChipAsync(SearchChip.Albums);
        var results = model.Online;
        Assert.That(results!.Albums, Is.Not.Empty);

        await model.SelectModeAsync(SearchMode.Collection);
        Assert.That(model.Chip, Is.EqualTo(SearchChip.All));
        Assert.That(model.Results!.Artists, Is.Not.Empty);
        Assert.That(model.Results.Albums, Is.Not.Empty);
        Assert.That(model.Results.Tracks, Is.Not.Empty);
        await model.SelectChipAsync(SearchChip.Tracks);
        await model.SelectModeAsync(SearchMode.FindAndDownload);
        Assert.That(model.Chip, Is.EqualTo(SearchChip.Albums));
        Assert.That(model.Online, Is.SameAs(results));
        await model.SelectModeAsync(SearchMode.Collection);
        Assert.That(model.Chip, Is.EqualTo(SearchChip.Tracks));
        await model.SelectModeAsync(SearchMode.FindAndDownload);

        var store = new SearchSessionStore(harness.Library.Writer, harness.Library.Time);
        ShellHarness.PumpUntil(() => harness.Library.Count("SELECT count(*) FROM search_session WHERE chip='Albums'") == 1);
        var second = SearchRig.Start(golden: false, settings: settings, session: _ => store,
            online: lib => OnlineRig.Create(lib, [source], new FakeNetwork { IsConnected = true }));
        await using var restarted = second.Harness;
        ShellHarness.PumpUntil(() => second.Model.Online is not null);
        Assert.That(second.Model.Chip, Is.EqualTo(SearchChip.Albums));
        Assert.That(second.Model.Online!.Albums, Is.Not.Empty);
        await second.Model.SelectModeAsync(SearchMode.Collection);
        Assert.That(second.Model.Chip, Is.EqualTo(SearchChip.All));
        var third = SearchRig.Start(golden: false, settings: settings, session: _ => store,
            online: lib => OnlineRig.Create(lib, [source], new FakeNetwork { IsConnected = true }));
        await using var localRestart = third.Harness;
        Assert.That(third.Model.Mode, Is.EqualTo(SearchMode.Collection));
        Assert.That(third.Model.Chip, Is.EqualTo(SearchChip.All));
        await third.Model.SelectModeAsync(SearchMode.FindAndDownload);
        Assert.That(third.Model.Chip, Is.EqualTo(SearchChip.Albums));
        Assert.That(third.Model.Online!.Albums, Is.Not.Empty);
        Assert.That(source.Calls, Has.Count.EqualTo(1));
    }
}
