using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The order the owner asks for by hand: the names, then the albums.
/// </summary>
public sealed class OwnerTidyTests
{
    private readonly FakeNetwork _network = new();
    private readonly BackgroundSwitches _switches = new(new MemorySettings());
    private BackgroundCalm _calm = null!;

    [SetUp]
    public void SetUp()
    {
        _network.IsUnmetered = true;
        _calm = new(new AppPresence { IsVisible = false }, new FakePlaying(), _network);
    }

    [Test]
    public async Task TheAlbumsFollowOnlyAFinishedPassOfTheNames()
    {
        var batches = new MaintenanceBatches(new MemorySettings(), new FakeThermal(), NullLogger<MaintenanceBatches>.Instance);
        using var stop = new CancellationTokenSource();
        var names = new Work("names") { OnItem = item => { if (item == 2) stop.Cancel(); } };
        var albums = new Work("albums");

        Assert.That(await OwnerTidy.RunAsync(batches, names, albums, _calm, _switches, stop.Token), Is.EqualTo(BackgroundResult.Later));
        Assert.That(names.Processed, Is.EqualTo(new long[] { 1, 2 }));
        Assert.That(albums.Asked, Is.False);

        names.Processed.Clear();
        Assert.That(await OwnerTidy.RunAsync(batches, names, albums, _calm, _switches, default), Is.EqualTo(BackgroundResult.Done));
        Assert.That(names.Processed, Is.EqualTo(new long[] { 1, 2, 3 }), "from the first file again");
        Assert.That(albums.Processed, Is.EqualTo(new long[] { 1, 2, 3 }));
    }

    [Test]
    public async Task AlbumsThatWereStopped_AreLeftForLater()
    {
        var batches = new MaintenanceBatches(new MemorySettings(), new FakeThermal(), NullLogger<MaintenanceBatches>.Instance);
        using var stop = new CancellationTokenSource();
        var albums = new Work("albums") { OnItem = _ => stop.Cancel() };

        Assert.That(await OwnerTidy.RunAsync(batches, new Work("names"), albums, _calm, _switches, stop.Token), Is.EqualTo(BackgroundResult.Later));
    }

    [Test]
    public async Task AlbumsThatLostTheWifi_AreLeftForLater()
    {
        var batches = new MaintenanceBatches(new MemorySettings(), new FakeThermal(), NullLogger<MaintenanceBatches>.Instance);
        var albums = new Work("albums") { OnItem = _ => _network.IsUnmetered = false };

        Assert.That(await OwnerTidy.RunAsync(batches, new Work("names"), albums, _calm, _switches, default), Is.EqualTo(BackgroundResult.Later));
        Assert.That(albums.Processed, Is.EqualTo(new long[] { 1 }));
        Assert.That(batches.CursorOf("albums"), Is.Null, "the album it stopped at has its turn again");
    }

    private sealed class Work(string name) : IMaintenanceWork
    {
        public string Name => name;

        public bool Asked { get; private set; }

        public List<long> Processed { get; } = [];

        public Action<long>? OnItem { get; init; }

        public Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken)
        {
            Asked = true;
            return Task.FromResult<IReadOnlyList<long>>([.. new long[] { 1, 2, 3 }.Where(item => item > (after ?? 0))]);
        }

        public Task ProcessAsync(long item, CancellationToken cancellationToken)
        {
            Processed.Add(item);
            OnItem?.Invoke(item);
            return Task.CompletedTask;
        }
    }
}
