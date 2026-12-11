using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Shell;

namespace PocketMusic.Imports;

public sealed record AccountTransferRef(string? Source = null, HistoryFileChoice? File = null, bool SharedChoice = false) : NavRef;
public sealed record TransferredArtistsRef(string? Source = null) : NavRef;

public static class AccountTransferPages
{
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
            return new AccountTransferView(model, target, services.GetRequiredService<INavigator>());
        }, availableWithoutCollection: true);
        pages.Register<TransferredArtistsRef>(target => target, data =>
            new TransferredArtistsView(services.GetRequiredService<TransferredArtistsViewModel>(),
                (TransferredArtistsRef)data, services.GetRequiredService<INavigator>(),
                services.GetService<DesignSystem.SnackbarQueue>()), availableWithoutCollection: true);
    }
}
