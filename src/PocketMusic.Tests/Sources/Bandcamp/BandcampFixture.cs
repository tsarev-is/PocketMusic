using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.Bandcamp;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Sources.Bandcamp;

internal sealed class BandcampFixture(DownloadHarness work)
{
    internal DownloadHarness Work => work;
    internal FakeWeb Web { get; } = new(TimeProvider.System);
    internal ExternalServices Services { get; } = new(work.Settings);
    internal OutboundJournal Journal { get; } = new(work.Library.Writer, work.Library.Time);

    internal BandcampClient Client(HttpMessageHandler? transport = null, TimeProvider? clock = null)
    {
        var boundary = new OutboundBoundary(Journal, Services, () => work.Network.IsUnmetered, NullLogger<OutboundBoundary>.Instance);
        return new(transport ?? Web, new OutboundHttpClientFactory(boundary), Services, work.Network, clock ?? TimeProvider.System, NullLogger<BandcampClient>.Instance);
    }

    internal OnlineSearch Search(params ISearchSource[] sources) => new(sources,
        new CollectionMatcher(work.Library.Database, new AlbumTotals()), work.Network, TimeProvider.System, NullLogger<OnlineSearch>.Instance,
        tuning: new(TimeSpan.FromSeconds(5)));

    internal static Func<Uri, bool> Release(string id) =>
        u => u.AbsolutePath == BandcampAddresses.Release && u.Query.Split('&').Contains("tralbum_id=" + id);

    internal static Func<Uri, bool> Band(string id) =>
        u => u.AbsolutePath == BandcampAddresses.Band && u.Query == "?band_id=" + id;

    internal static string Read(string name) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "Bandcamp", name + ".json"));

    internal static OutboundIntent SearchIntent() => OutboundIntent.Search(true, SearchTrigger.Find, "Atlas Field")!;

    internal static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> stream)
    {
        var items = new List<T>();
        await foreach (var item in stream)
            items.Add(item);
        return items;
    }
}

internal sealed class BandcampTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        send(request, cancellationToken);
}
