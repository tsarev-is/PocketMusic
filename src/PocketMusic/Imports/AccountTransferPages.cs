using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Shell;

namespace PocketMusic.Imports;

public sealed record AccountTransferRef(string? Source = null, HistoryFileChoice? File = null, bool SharedChoice = false) : NavRef;
public sealed record TransferredArtistsRef() : NavRef;

public static class AccountTransferPages
{
    public static NavRef SharedExport(ExportArchiveKind kind, HistoryFileChoice file) => kind switch
    {
        ExportArchiveKind.VkArchive => new AccountTransferRef("vk", file),
        ExportArchiveKind.SpotifyAccount or ExportArchiveKind.Takeout => new AccountTransferRef(File: file, SharedChoice: true),
        _ => new HistoryImportRef(file.Path, file.DeleteAfterRead, file.DisplayName),
    };

    public static void Register(PageRegistry pages, IServiceProvider services)
    {
        pages.Register<AccountTransferRef>(target =>
        {
            var model = services.GetRequiredService<AccountTransferViewModel>();
            model.Initialize(target);
            return (model, target);
        }, data =>
        {
            var (model, target) = ((AccountTransferViewModel, AccountTransferRef))data;
            return new AccountTransferView(model, target, services.GetRequiredService<INavigator>(),
                services.GetRequiredService<DesignSystem.SnackbarQueue>());
        }, availableWithoutCollection: true);
        pages.Register<TransferredArtistsRef>(_ => services.GetRequiredService<TransferredArtistsViewModel>(), model =>
            new TransferredArtistsView((TransferredArtistsViewModel)model, services.GetRequiredService<INavigator>(),
                services.GetRequiredService<DesignSystem.SnackbarQueue>()), availableWithoutCollection: true);
    }
}
