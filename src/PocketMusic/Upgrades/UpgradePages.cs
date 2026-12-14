using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Shell;

namespace PocketMusic.Upgrades;

/// <summary>
/// «Отметки Soulseek» with the list «Отмеченные для улучшения».
/// </summary>
public sealed record SoulseekMarksRef : NavRef;

/// <summary>
/// Registers the page of the marks.
/// </summary>
public static class UpgradePages
{
    /// <summary>
    /// Adds the page.
    /// </summary>
    /// <param name="pages">
    /// The registry.
    /// </param>
    /// <param name="services">
    /// Application services.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        pages.Register<SoulseekMarksRef>(_ => services.GetRequiredService<SoulseekMarksViewModel>(), model => new SoulseekMarksView((SoulseekMarksViewModel)model));
    }
}
