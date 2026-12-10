using PocketMusic.Texts;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.DesignSystem;
using PocketMusic.Shell;

namespace PocketMusic.Downloads;

/// <summary>
/// Receives text shared by Android or selected on a search card.
/// </summary>
public interface ILinkIntake
{
    /// <summary>
    /// Queues distinct links and reports the result to the owner.
    /// </summary>
    Task ReceiveAsync(string text);
}

/// <summary>
/// Creates acquisition jobs and provides the appropriate snackbar action.
/// </summary>
public sealed class LinkIntake(DownloadCoordinator downloads, SnackbarQueue messages, IServiceProvider services) : ILinkIntake
{
    /// <summary>
    /// Queues shared links or offers to open an existing recording.
    /// </summary>
    public async Task ReceiveAsync(string text)
    {
        var links = DownloadLinks.Extract(text);
        if (links.Count == 0)
        {
            Dispatcher.UIThread.Post(() => messages.Show(new(DownloadTexts.NoLink)));
            return;
        }

        var supported = links.Where(link => link.Type != LinkType.Bandcamp).ToArray();
        if (supported.Length < links.Count)
        {
            Dispatcher.UIThread.Post(() => messages.Show(new(DownloadTexts.Reason(DownloadReason.Bandcamp),
                ActionLabel: Search.OnlineSearchTexts.ModeFindAndDownload,
                Action: () => services.GetRequiredService<ShellViewModel>().OpenFindAndDownload())));
        }
        if (supported.Length == 0)
            return;

        var collected = new List<long>();
        foreach (var link in supported)
        {
            if (await downloads.ReceiveLinkAsync(link).ConfigureAwait(false) is { } existing)
                collected.Add(existing);
        }
        var alreadyCollected = collected.Count == supported.Length;
        var tracks = collected.Distinct().ToArray();
        var release = alreadyCollected && tracks.Length == 1
            ? await downloads.Store.ReleaseOfAsync(tracks[0]).ConfigureAwait(false) : null;
        Dispatcher.UIThread.Post(() => messages.Show(new(alreadyCollected ? DownloadTexts.AlreadyCollected : DownloadTexts.LinkAdded,
            ActionLabel: DownloadTexts.Open, Action: () =>
            {
                if (alreadyCollected)
                    services.GetRequiredService<INavigator>().Open(release is { } album ? new AlbumRef(album, tracks[0]) : new RecentlyAddedRef(tracks));
                else
                    services.GetRequiredService<ShellViewModel>().SelectTab(TabId.Downloads);
            })));
    }
}
