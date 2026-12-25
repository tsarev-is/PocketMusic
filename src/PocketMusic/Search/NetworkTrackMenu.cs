using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Search;

/// <summary>
/// The button and menu of a track in search, on an artist page or in a SoundCloud account.
/// </summary>
internal static class NetworkTrackMenu
{
    /// <summary>
    /// Does what the button of a row shows: downloads, plays the downloaded track, asks for the choice, or opens the download in the list.
    /// </summary>
    internal static void Act(Control anchor, TrackCard card, NetworkDownloadState state, NetworkSearchActions? network, SnackbarQueue? messages,
        Func<long, Task> play)
    {
        switch (state.Phase)
        {
            case NetworkPhase.Idle when network is not null && NetworkSearchActions.CanDownload(card.Primary):
                Run(() => network.DownloadAsync(card.Primary, card.Alternatives), messages);
                break;
            case NetworkPhase.Choice when network?.JobOf(card) is { } job && anchor.FindAncestorOfType<SheetHost>() is { } host:
                host.Show(CandidateSheet.Create(host, card.Primary.Title, DownloadCandidates.Read(job.CandidatesJson), Ui.Service<ICandidatePreview>(),
                    candidate => network.ChooseAsync(job.Id, candidate), () => network.RejectAsync(job.Id)));
                break;
            case NetworkPhase.Held when state.JobId is { } held:
                network?.AskMobile(held);
                break;
            case NetworkPhase.Waiting or NetworkPhase.Downloading or NetworkPhase.Blocked:
                network?.OpenDownloads(state.JobId);
                break;
            case NetworkPhase.Done when state.TrackId is { } track:
                Run(() => play(track), messages);
                break;
        }
    }

    /// <summary>
    /// Opens the menu of a copy of a track.
    /// </summary>
    internal static void Show(Control anchor, TrackCard card, NetworkSearchActions? network, ShellViewModel? shell, SnackbarQueue messages,
        Action<Artwork, NormalizedCopy>? loadCover = null, Action<SheetHost, NormalizedCopy, List<MenuAction>>? addActions = null,
        string? accountName = null)
    {
        // The card of a shared link opens on the sheets of the shell themselves.
        if (anchor.FindAncestorOfType<SheetHost>(includeSelf: true) is not { } host)
            return;
        ShowCopy(card.Primary);

        void ShowCopy(NormalizedCopy copy)
        {
            // The chosen copy stays fixed, but a download may have finished while the list of copies was open.
            var owned = network?.StateOf(card).Phase == NetworkPhase.Done;
            var artist = copy.Artists.FirstOrDefault() ?? accountName;
            var actions = new List<MenuAction>
            {
                Item(OnlineSearchTexts.Download, Icons.Download, () => Run(() => network!.DownloadAsync(copy, card.Alternatives), messages),
                    network is not null && !owned && NetworkSearchActions.CanDownload(copy)),
                Item(OnlineSearchTexts.Preview, Icons.PlayArrow, () => Run(() => network!.PreviewCardAsync(card, copy), messages),
                    network?.PreviewCopyOf(card, copy) is not null),
                Item(OnlineSearchTexts.AddToWishlist, Icons.Favorite, () => Run(() => network!.AddToWishlistAsync(copy), messages),
                    accountName is null && network is not null && !owned),
                Item(OnlineSearchTexts.CopiesCaption(card.Alternatives.Count), Icons.LibraryMusic, () => ShowCopies(host, card, ShowCopy),
                    accountName is null && card.Alternatives.Count > 0 && ReferenceEquals(copy, card.Primary)),
                Item(OnlineSearchTexts.OpenBandcamp, Icons.ChevronRight, () => network?.OpenSource(copy.Raw.ReleaseUrl ?? copy.Raw.Url),
                    copy.Raw.Source == SourceIds.Bandcamp && copy.Raw.StreamAvailable == false && copy.Raw.Url is not null),
                Item(OnlineSearchTexts.OpenInSoundCloud, Icons.Share, () => network?.OpenPage(copy.Raw.PageUrl),
                    network is not null && copy.Raw.Source == SoundCloudParser.SourceName && copy.Raw is { OriginalOnSite: true, PageUrl: not null }),
                FindElsewhere.Action(FindElsewhere.ForResult(copy.Raw, artist, copy.Title), shell),
            };
            addActions?.Invoke(host, copy, actions);
            var subtitle = CopySubtitle(copy, accountName ?? artist);
            if (OnlineSearchTexts.CopyOriginLabel(copy.Raw) is { } origin)
                subtitle = TextFormat.JoinParts(subtitle, origin);
            host.Show(ActionMenu.Create(copy.Title, subtitle, null, [actions], host, messages,
                fallback: NetworkTrackRow.Placeholder(copy.Raw), loadCover: loadCover is null ? null : art => loadCover(art, copy),
                // The row tells everything about its own copy but that the original is on the site.
                tellsMore: !ReferenceEquals(copy, card.Primary) || copy.Raw is { Source: SoundCloudParser.SourceName, OriginalOnSite: true }));
        }
    }

    private static void Run(Func<Task> work, SnackbarQueue? messages) => _ = GuardAsync(work, messages);

    private static async Task GuardAsync(Func<Task> work, SnackbarQueue? messages)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            messages?.Show(new SnackbarMessage(Strings.LibActionFailed));
            Ui.Service<ILoggerFactory>()?.CreateLogger(typeof(NetworkTrackMenu)).LogWarning(ex, "An action of a track from the network failed.");
        }
    }

    // The source and the artist (for Bandcamp, that a purchase is needed); for SoundCloud also why the copy cannot be had, or that the original of the uploader is on the site.
    private static string CopySubtitle(NormalizedCopy copy, string? artist)
    {
        if (copy.Raw.Soulseek is { } soulseek)
            return TextFormat.JoinParts(SourceIds.Soulseek, artist, SoulseekResultDetails.Info(soulseek));
        var line = TextFormat.JoinParts(OnlineSearchTexts.SourceLabel(copy.Raw.Source), artist,
            copy.Raw.StreamAvailable == false ? OnlineSearchTexts.BandcampPurchase : null);
        var note = OnlineSearchTexts.RestrictionText(copy.Raw.Restriction)
            ?? (copy.Raw.Source == "SoundCloud" && copy.Raw.OriginalOnSite ? OnlineSearchTexts.OriginalOnSite : null);
        return note is null ? line : line + "\n" + note;
    }

    private static void ShowCopies(SheetHost host, TrackCard card, Action<NormalizedCopy> select)
    {
        var body = new StackPanel { Name = "CopyList", Spacing = 4 };
        foreach (var copy in card.Alternatives)
        {
            var item = copy;
            var text = OnlineSearchTexts.CopyLine(item);
            // The title line and the facts of the copy: the source, the format, the size, the duration, the slot or queue of a peer.
            var facts = OnlineSearchTexts.CopyFacts(item);
            var lines = new StackPanel { Children = { Ui.Text(text, "Body", 2), Ui.Text(facts, "Caption", 2) } };
            text = text + ". " + facts;
            if (OnlineSearchTexts.CopyOriginLabel(item.Raw) is { } origin)
            {
                lines.Children.Add(Ui.Text(origin, "Caption"));
                text += ". " + origin;
            }
            var option = new ItemSurface
            {
                Name = "CopyOption",
                Content = lines,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 56,
            };
            AutomationProperties.SetName(option, text);
            option.Click += (_, _) =>
            {
                host.TryCloseTop();
                select(item);
            };
            body.Children.Add(option);
        }

        var heading = Ui.Text(OnlineSearchTexts.OtherCopiesTitle, "Title2");
        heading.Name = "CopiesSheetTitle";
        host.Show(new BottomSheet(heading, body));
    }

    private static MenuAction Item(string label, string glyph, Action act, bool shown) => new(label, glyph, () =>
    {
        act();
        return null;
    }, shown);
}
