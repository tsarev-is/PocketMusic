using Microsoft.Extensions.Logging;
using PocketMusic.Texts;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Sharing;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;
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

    /// <summary>
    /// Shows the card «Скачать по ссылке» in the search: a link another app opens here downloads nothing without a touch of the owner.
    /// </summary>
    Task OfferAsync(string text);
}

/// <summary>
/// Creates acquisition jobs and provides the appropriate snackbar action.
/// </summary>
public sealed class LinkIntake(DownloadCoordinator downloads, SnackbarQueue messages, IServiceProvider services,
    ILogger<LinkIntake>? logger = null) : ILinkIntake
{
    /// <inheritdoc />
    public async Task OfferAsync(string text)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (DownloadLinks.Extract(text) is not [var first, ..])
            {
                messages.Show(new(DownloadTexts.NoLink));
                return;
            }

            var shell = services.GetRequiredService<ShellViewModel>();
            shell.CloseNowPlaying();
            shell.OpenFindAndDownload();
            if (shell.SelectedTab.Stack.Root.ViewModel is Search.SearchViewModel search)
                // The address alone does not say which song it is.
                await search.ShowLinkAsync(first.Soulseek is { } file ? SharedTrackText.Names(file.Artist, file.Title) + " " + file.Address : text);
        }).ConfigureAwait(false);
    }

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

        var music = links.Where(link => link.Music is not null).ToArray();
        if (music.Length > 0)
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    var shell = services.GetRequiredService<ShellViewModel>();
                    shell.OpenFindAndDownload();
                    if (music.Length > 1)
                        messages.Show(new(Loc.Format(Strings.Downloads_SkippedLinks, music.Length - 1)));
                    if (shell.SelectedTab.Stack.Root.ViewModel is Search.SearchViewModel search)
                        await search.ShareMusicLinkAsync(music[0].Music!, text);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning("Opening the shared music link failed ({Error}).", ex.GetType().Name);
                }
            });
        }
        var supported = links.Where(link => link.Type is not (LinkType.Bandcamp or LinkType.MusicService)).ToArray();
        if (links.Any(link => link.Type == LinkType.Bandcamp))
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
        if (collected.Count == 0 && supported.All(link => link.Soulseek is not null) && !downloads.SourceEnabled(Core.Sources.SourceIds.Soulseek))
        {
            Dispatcher.UIThread.Post(() => messages.Show(new(Strings.Downloads_SoulseekLinkWaits, ActionLabel: Strings.Shell_Settings,
                Action: () => services.GetRequiredService<INavigator>().Open(new Settings.SettingsSoulseekRef()))));
            return;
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
                    services.GetRequiredService<INavigator>().Open(new DownloadsRef(DownloadSegment.Downloads));
            })));
    }
}
