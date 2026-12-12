using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Shell;

namespace PocketMusic.Upgrades;

/// <summary>
/// «Настройки», «Хранилище и место», «Улучшения».
/// </summary>
public sealed record UpgradesRef : NavRef;

/// <summary>
/// «Проба улучшений».
/// </summary>
public sealed record UpgradePilotRef : NavRef;

/// <summary>
/// «Отметки Soulseek» with the list «Отмеченные для улучшения».
/// </summary>
public sealed record SoulseekMarksRef : NavRef;

/// <summary>
/// Registers the pages of the upgrades.
/// </summary>
public static class UpgradePages
{
    /// <summary>
    /// Adds the pages.
    /// </summary>
    /// <param name="pages">
    /// The registry.
    /// </param>
    /// <param name="services">
    /// Application services.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        pages.Register<UpgradesRef>(_ => services.GetRequiredService<UpgradesViewModel>(), model => new UpgradesView((UpgradesViewModel)model));
        pages.Register<UpgradePilotRef>(_ => services.GetRequiredService<UpgradePilotViewModel>(), model => new UpgradePilotView((UpgradePilotViewModel)model));
        pages.Register<SoulseekMarksRef>(_ => services.GetRequiredService<SoulseekMarksViewModel>(), model => new SoulseekMarksView((SoulseekMarksViewModel)model));
    }
}
