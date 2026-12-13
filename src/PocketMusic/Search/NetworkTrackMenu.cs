using Avalonia.Controls;
using Avalonia.VisualTree;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.SoundCloud;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Shell;

namespace PocketMusic.Search;

/// <summary>
/// The button and the menu of a track from the network on a page of an artist: the actions of the search without the way to the artist.
/// </summary>
internal static class NetworkTrackMenu
{
    /// <summary>
    /// Does what the button of a row shows: downloads, plays the downloaded track, or opens what waits for the owner.
    /// </summary>
    internal static void Act(Control anchor, TrackCard card, NetworkDownloadState state, NetworkSearchActions? network, Action<long> play)
    {
        switch (state.Phase)
        {
            case NetworkPhase.Idle when network is not null && NetworkSearchActions.CanDownload(card.Primary):
                _ = network.DownloadAsync(card.Primary, card.Alternatives);
                break;
            case NetworkPhase.Choice when network?.JobOf(card) is { } job && anchor.FindAncestorOfType<SheetHost>() is { } host:
                host.Show(CandidateSheet.Create(host, card.Primary.Title, DownloadCandidates.Read(job.CandidatesJson), Ui.Service<ICandidatePreview>(),
                    candidate => network.ChooseAsync(job.Id, candidate), () => network.RejectAsync(job.Id)));
                break;
            case NetworkPhase.Held when state.JobId is { } held:
                network?.AskMobile(held);
                break;
            case NetworkPhase.Blocked:
                network?.OpenDownloads();
                break;
            case NetworkPhase.Done when state.TrackId is { } track:
                play(track);
                break;
        }
    }

    /// <summary>
    /// Opens the menu of a copy of a track.
    /// </summary>
    internal static void Show(Control anchor, TrackCard card, NormalizedCopy copy, NetworkSearchActions? network, ShellViewModel? shell, SnackbarQueue messages,
        Action<Artwork>? loadCover = null)
    {
        if (anchor.FindAncestorOfType<SheetHost>() is not { } host)
            return;
        var artist = copy.Artists.FirstOrDefault();
        var owned = network?.StateOf(card) is { Phase: NetworkPhase.Done, TrackId: not null };
        var soundCloud = copy.Raw.Source == SoundCloudParser.SourceName;
        var actions = new List<MenuAction>
        {
            Item(OnlineSearchTexts.Download, Icons.Download, () => _ = network!.DownloadAsync(copy, card.Alternatives),
                network is not null && !owned && NetworkSearchActions.CanDownload(copy)),
            Item(OnlineSearchTexts.Preview, Icons.PlayArrow, () => _ = network!.PreviewCardAsync(card, copy), network?.PreviewCopyOf(card, copy) is not null),
            Item(OnlineSearchTexts.AddToWishlist, Icons.Favorite, () => _ = network!.AddToWishlistAsync(copy), network is not null && !owned),
            Item(OnlineSearchTexts.CopiesCaption(card.Alternatives.Count), Icons.LibraryMusic, () => ShowCopies(anchor, host, card, network, shell, messages),
                card.Alternatives.Count > 0 && ReferenceEquals(copy, card.Primary)),
            Item(OnlineSearchTexts.OpenInSoundCloud, Icons.Share, () => network!.OpenPage(copy.Raw.PageUrl),
                network is not null && soundCloud && copy.Raw is { OriginalOnSite: true, PageUrl: not null }),
            FindElsewhere.Action(FindElsewhere.ForResult(copy.Raw, artist, copy.Title), shell),
        };
        host.Show(ActionMenu.Create(copy.Title, string.Join(" · ", new[] { OnlineSearchTexts.SourceLabel(copy.Raw.Source), artist }.Where(p => !string.IsNullOrEmpty(p))), null,
            [actions], host, messages, fallback: NetworkTrackRow.Placeholder(copy.Raw), loadCover: loadCover));
    }

    private static void ShowCopies(Control anchor, SheetHost host, TrackCard card, NetworkSearchActions? network, ShellViewModel? shell, SnackbarQueue messages)
    {
        var body = new StackPanel { Name = "CopyList", Spacing = 4 };
        foreach (var copy in card.Alternatives)
        {
            var facts = OnlineSearchTexts.CopyFacts(copy);
            var option = new ItemSurface
            {
                Name = "CopyOption",
                Content = new StackPanel { Children = { Ui.Text(OnlineSearchTexts.CopyLine(copy), "Body", 2), Ui.Text(facts, "Caption", 2) } },
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                MinHeight = 56,
            };
            Avalonia.Automation.AutomationProperties.SetName(option, OnlineSearchTexts.CopyLine(copy) + ". " + facts);
            option.Click += (_, _) =>
            {
                host.TryCloseTop();
                Show(anchor, card, copy, network, shell, messages);
            };
            body.Children.Add(option);
        }

        host.Show(new BottomSheet(Ui.Text(OnlineSearchTexts.OtherCopiesTitle, "Title2"), body));
    }

    private static MenuAction Item(string label, string glyph, Action act, bool shown) => new(label, glyph, () =>
    {
        act();
        return null;
    }, shown);
}
