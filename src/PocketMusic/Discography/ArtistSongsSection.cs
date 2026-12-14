using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Shell;

namespace PocketMusic.Discography;

/// <summary>
/// «Ещё треки» under the discography of an artist: the songs the catalogs do not list, as rows of the network search. Only the rows near the
/// screen are made.
/// </summary>
internal sealed class ArtistSongsSection : StackPanel
{
    /// <summary>
    /// The rows shown before «Показать все».
    /// </summary>
    internal const int FirstRows = 20;


    private readonly ArtistSongsViewModel _model;
    private readonly DiscographyPages _pages;
    private readonly IArtworkSource? _artwork;
    private readonly OutboundIntent _pictures = OutboundIntent.ArtistDiscography;
    private (ArtistSongsState State, IReadOnlyList<TrackCard> Songs)? _rendered;
    private bool _all;

    /// <summary>
    /// Creates the section.
    /// </summary>
    /// <param name="model">
    /// The songs.
    /// </param>
    /// <param name="pages">
    /// The services of the page.
    /// </param>
    /// <param name="anchor">
    /// The page: the search lives as long as it is shown, also while the section is scrolled away.
    /// </param>
    internal ArtistSongsSection(ArtistSongsViewModel model, DiscographyPages pages, Control anchor)
    {
        _model = model;
        _pages = pages;
        _artwork = pages.Artwork;
        Name = "ArtistSongs";
        Spacing = 8;
        ViewLifetime.Observe(this, model, _ => Render());
        anchor.AttachedToVisualTree += (_, _) => _ = model.AttachAsync();
        anchor.DetachedFromVisualTree += (_, _) => model.Detach();
        if (anchor.IsAttachedToVisualTree())
            _ = model.AttachAsync();
        Render();
    }

    private void Render()
    {
        IsVisible = _model.HasArtist;
        // A list that came back to the screen keeps its rows.
        if (_rendered is { } last && last.State == _model.State && ReferenceEquals(last.Songs, _model.Songs))
            return;
        _rendered = (_model.State, _model.Songs);
        Children.Clear();
        var heading = Ui.Text(Strings.ArtistSongs_Title, "Title2");
        AutomationProperties.SetHeadingLevel(heading, 2);
        Children.Add(heading);
        switch (_model.State)
        {
            case ArtistSongsState.Offered:
                AddFind(Strings.ArtistSongs_Find, "secondary");
                break;
            case ArtistSongsState.Searching:
                Say(Strings.ArtistSongs_Searching);
                Children.Add(new Skeleton { Name = "ArtistSongsLoading" });
                Children.Add(new Skeleton());
                break;
            case ArtistSongsState.Ready:
                AddSongs();
                break;
            case ArtistSongsState.Nothing:
                Say(_model.Partial ? Strings.ArtistSongs_Partial : Strings.ArtistSongs_Nothing);
                AddFind(Strings.ArtistSongs_SearchAgain, "text");
                break;
            case ArtistSongsState.Offline:
                Say(Strings.Discography_NoNetwork);
                AddFind(Strings.Discography_Retry, "text");
                break;
            case ArtistSongsState.Disabled:
                Say(Strings.ArtistSongs_Disabled);
                AddFind(Strings.Discography_Retry, "text");
                break;
            case ArtistSongsState.Failed:
                Say(Strings.ArtistSongs_Failed);
                AddFind(Strings.Discography_Retry, "text");
                break;
        }
    }

    private void Say(string text)
    {
        var line = Ui.Paragraph(text, "Subhead");
        line.Name = "ArtistSongsStatus";
        Children.Add(line);
    }

    private void AddFind(string label, string style)
    {
        var find = Ui.Button(label, () => _ = _model.FindAsync(), style);
        find.Name = "ArtistSongsFind";
        Children.Add(find);
    }

    private void AddSongs()
    {
        List<WindowedRow> rows = [.. _model.Songs.Select((card, i) => new WindowedRow("song" + i, "", () => Row(card)))];
        if (_model.Namesakes.Count > 0)
            rows.AddRange([new("namesakes", "", Namesakes), .. _model.Namesakes.Select((card, i) => new WindowedRow("namesake" + i, "", () => Row(card)))]);
        // A row of a track has the margin of the screen in itself.
        var list = new WindowedRows { Name = "ArtistSongsRows", Margin = new Thickness(-16, 0) };
        list.SetRows(_all ? rows : rows.Take(FirstRows).ToList());
        list.ShiftedAbove += shift =>
        {
            if (list.FindAncestorOfType<ScrollViewer>() is { Offset.Y: >= 1 } scroll)
                scroll.Offset = scroll.Offset.WithY(Math.Max(0, scroll.Offset.Y + shift));
        };
        Children.Add(list);
        if (!_all && rows.Count > FirstRows)
        {
            Button? more = null;
            more = Ui.Button(Strings.Search_ShowAll, () =>
            {
                _all = true;
                list.SetRows(rows);
                Children.Remove(more!);
            }, "secondary");
            more.Name = "ArtistSongsShowAll";
            Children.Add(more);
        }

        if (_model.Partial)
        {
            Say(Strings.ArtistSongs_Partial);
            AddFind(Strings.Discography_Retry, "text");
        }
    }

    private static Control Namesakes()
    {
        var heading = Ui.Paragraph(Strings.ArtistSongs_Namesakes, "Headline");
        heading.Name = "ArtistSongsNamesakes";
        heading.Margin = new Thickness(16, 16, 16, 8);
        AutomationProperties.SetHeadingLevel(heading, 3);
        return heading;
    }

    private Control Row(TrackCard card)
    {
        var network = _pages.Network;
        var row = new NetworkTrackRow(card, network,
            shown => NetworkTrackMenu.Show(this, shown, shown.Primary, network, _pages.Shell, _pages.Messages,
                art => LoadCover(art, shown.Primary.Raw.ThumbnailUrl, art.Width)),
            (shown, state) => NetworkTrackMenu.Act(this, shown, state, network, _pages.Messages, track => _ = PlayAsync(track, shown.Primary.Title)));
        LoadCover(row.Cover, card.Primary.Raw.ThumbnailUrl, 48);
        return row;
    }

    private async Task PlayAsync(long track, string title)
    {
        try
        {
            await _pages.Playback.PlayContext(new QueueContext(new QueueSource(PlaybackSurfaces.Search, "track:" + track, title), [track], 0,
                OriginSurface: PlaybackSurfaces.Search));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            // The playback says itself why the track does not play.
        }
    }

    // The picture is read while its row is on the screen and let go with it.
    private void LoadCover(Artwork target, string? url, double sizeDp)
    {
        if (url is null || _artwork is not { } artwork)
            return;
        CancellationTokenSource? loading = null;
        target.AttachedToVisualTree += async (_, _) =>
        {
            loading?.Cancel();
            var current = loading = new CancellationTokenSource();
            var size = (int)Math.Ceiling(sizeDp * (TopLevel.GetTopLevel(target)?.RenderScaling ?? 1));
            try
            {
                if (await artwork.LoadAsync(_pictures, url, size, current.Token) is not { } bytes)
                    return;
                var picture = await Task.Run(() =>
                {
                    using var stream = new MemoryStream(bytes);
                    return Bitmap.DecodeToWidth(stream, size);
                }, current.Token);
                if (current.IsCancellationRequested)
                    picture.Dispose();
                else
                    target.Source = picture;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ArgumentException or InvalidOperationException or NotSupportedException or IOException)
            {
                // The placeholder stays.
            }
        };
        target.DetachedFromVisualTree += (_, _) =>
        {
            loading?.Cancel();
            var picture = target.Source as IDisposable;
            target.Source = null;
            picture?.Dispose();
        };
    }
}
