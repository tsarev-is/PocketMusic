using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Shell;

namespace PocketMusic.Imports;

/// <summary>
/// The import screen, opened from settings, from the home empty state, or from «Поделиться».
/// </summary>
/// <param name="Path">
/// A file already chosen, such as a shared export. Empty when the owner still has to pick one.
/// </param>
/// <param name="DeleteAfterRead">
/// The path is a cache copy and is deleted when the read ends.
/// </param>
public sealed record HistoryImportRef(string? Path = null, bool DeleteAfterRead = false, string? DisplayName = null) : NavRef;

/// <summary>
/// Registers the import screen.
/// </summary>
public static class HistoryImportPages
{
    /// <summary>
    /// Adds the route.
    /// </summary>
    /// <param name="pages">
    /// The shell registry.
    /// </param>
    /// <param name="services">
    /// The app container.
    /// </param>
    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        pages.Register<HistoryImportRef>(target =>
        {
            var model = services.GetRequiredService<HistoryImportViewModel>();
            if (target.Path is { Length: > 0 } path)
            {
                _ = model.OpenFileAsync(path, target.DeleteAfterRead, target.DisplayName);
            }

            return model;
        }, model => new HistoryImportView((HistoryImportViewModel)model,
            () => services.GetRequiredService<INavigator>().Open(new AccountTransferRef(((HistoryImportViewModel)model).IsVkArchive ? "vk" : null))), availableWithoutCollection: true);
    }
}
