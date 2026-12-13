using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;
using PocketMusic.ViewModels;

namespace PocketMusic.Android.Extractor;

internal static class ExtractorRegistration
{
    public static void AddExtractor(this IServiceCollection services)
    {
        services.AddSingleton<OutboundHttpClientFactory>();
        services.AddSingleton<AndroidExtractorHost>();
        services.AddSingleton<ExtractorRuntime>(provider =>
        {
            var host = provider.GetRequiredService<AndroidExtractorHost>();
            var assets = provider.GetRequiredService<Context>().Assets!;
            using var reader = new StreamReader(assets.Open("extractor/yt-dlp.version"));
            var bundled = reader.ReadToEnd().Trim();
            using var testUrlReader = new StreamReader(assets.Open("extractor/self-test-url.txt"));
            using var key = assets.Open("extractor/yt-dlp-public.key");
            using var bytes = new MemoryStream();
            key.CopyTo(bytes);
            var logger = provider.GetRequiredService<ILogger<ExtractorRuntime>>();
            var store = new ExtractorVersionStore(host.Versions, bundled, () => assets.Open("extractor/yt-dlp"), logger);
            var http = provider.GetRequiredService<OutboundHttpClientFactory>().CreateClient();
            return new ExtractorRuntime(store, host, provider.GetService<IExtractorVersionReferences>(), http,
                provider.GetRequiredService<OutboundBoundary>(), bytes.ToArray(),
                ReleaseVerifier.PinnedFingerprint, testUrlReader.ReadToEnd().Trim(), host.Staging, host.ApkKey,
                host.HasNetwork, provider.GetRequiredService<IAppSettings>(), provider.GetRequiredService<TimeProvider>(), logger);
        });
        services.AddSingleton<IExtractorRuntime>(provider => provider.GetRequiredService<ExtractorRuntime>());
        services.AddSingleton<ExtractorSettingsViewModel>();
    }
}
