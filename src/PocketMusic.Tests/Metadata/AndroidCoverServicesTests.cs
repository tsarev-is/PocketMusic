using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Composition;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Tests.Extractor;

namespace PocketMusic.Tests.Metadata;

public sealed class AndroidCoverServicesTests
{
    [Test]
    public async Task AndroidArtworkGraphResolvesAndSharesTheYouTubeImageCache()
    {
        await using var rig = await MetadataRig.CreateAsync();
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(rig.Library.Writer);
        services.AddSingleton<TimeProvider>(rig.Library.Time);
        services.AddSingleton(rig.Services);
        services.AddSingleton(rig.Covers);
        services.AddSingleton(rig.Library.Events);
        services.AddSingleton<IThumbnailQueue>(rig.Library.Thumbnails);
        services.AddSingleton<IPublishFileSystem>(rig.Files);
        services.AddSingleton<IAppDirectories>(new AppDirectories(rig.Library.Root, rig.Library.Root));
        services.AddSingleton(new OutboundHttpClientFactory(new OutboundBoundary(
            rig.Journal, rig.Services, () => true, rig.Library.Log.For<OutboundBoundary>())));
        var bundled = new ExtractorVersion("bundled", "1", true);
        services.AddSingleton<IExtractorRuntime>(new ExtractorSettingsViewTests.FakeRuntime(
            new ExtractorStatus(bundled, null, ExtractorChannel.Stable, true, false, null, null, bundled.Id)));
        services.AddSingleton<AlbumCoverPublisher>();
        services.AddSingleton<DownloadJobStore>();

        CoverServices.Register(services);
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        Assert.Multiple(() =>
        {
            Assert.That(provider.GetRequiredService<CoverRefreshWork>(), Is.Not.Null);
            Assert.That(provider.GetRequiredService<DownloadCoverService>(), Is.Not.Null);
            Assert.That(provider.GetRequiredService<DownloadCoverRepair>(), Is.Not.Null);
            Assert.That(provider.GetRequiredService<YouTubeCoverSource>(), Is.Not.Null);
            Assert.That(provider.GetRequiredService<IArtworkSource>(), Is.SameAs(provider.GetRequiredService<YouTubeArtwork>()));
        });
    }
}
