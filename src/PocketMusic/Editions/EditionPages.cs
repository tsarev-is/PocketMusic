using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Library;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Health;
using PocketMusic.Library;
using PocketMusic.Shell;

namespace PocketMusic.Editions;

/// <summary>
/// Registers the pages of the generated lists.
/// </summary>
public static class EditionPages
{
    /// <summary>
    /// Adds «Подборки» and the page of an edition.
    /// </summary>
    /// <param name="pages">
    /// The registry.
    /// </param>
    /// <param name="services">
    /// The container.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        if (services.GetService<LibraryActions>()?.Recommendations is { } recommendations && services.GetService<RadioActions>() is { } radio)
            pages.Register<Home.MyRadioRef>(target => target, target => new Home.MyRadioView((Home.MyRadioRef)target, radio, recommendations, services.GetService<Home.MoodChipsViewModel>()));
        pages.Register<EditionsRef>(target => target, _ => new EditionsView(services.GetRequiredService<EditionStore>(), services.GetRequiredService<INavigator>(),
            services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<EditionsView>>(), services.GetService<RadioActions>(), services.GetService<SoundModelInstaller>()));
        pages.Register<EditionRef>(target => new EditionViewModel(target, services.GetRequiredService<EditionStore>(), services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<ILogger<EditionViewModel>>(), services.GetService<DiscoveryShelf>(), services.GetService<OfferActions>(), services.GetService<LibraryEvents>(),
                services.GetService<NetworkTracks.NetworkTrackActions>(), services.GetService<SoundModelInstaller>(), services.GetService<TasteReactions>()),
            model => new EditionView((EditionViewModel)model, services.GetRequiredService<LibraryActions>(), services.GetService<IHealthNavigation>()));
    }
}
