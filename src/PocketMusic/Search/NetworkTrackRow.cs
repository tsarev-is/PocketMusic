using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;

namespace PocketMusic.Search;

/// <summary>
/// A found track: the cover, the title with up to three labels after it, the line of the source, the length in a column of its own and
/// the download button. A touch on the text opens the menu of the copy; the button acts on the copy that the card shows.
/// </summary>
public sealed class NetworkTrackRow : Grid
{
    /// <summary>
    /// The placeholder picture of a track from the network: the picture of its album, by the names of the artist and the album.
    /// </summary>
    /// <param name="raw">
    /// The result of the source.
    /// </param>
    /// <returns>
    /// The picture.
    /// </returns>
    internal static PlaceholderArt Placeholder(RawResult raw) => ArtworkPlaceholders.ForAlbum(raw.Artists.FirstOrDefault(), raw.Album ?? raw.Title);

    private readonly TrackCard _card;
    private readonly NetworkSearchActions? _actions;
    private readonly DownloadButton _button = new();
    private readonly CollectionMark _collectionMark = new();
    private readonly ItemSurface _surface;
    private readonly TextBlock _status = Ui.Paragraph("", "Caption");
    private readonly Action<TrackCard> _open;
    private readonly Action<TrackCard, NetworkDownloadState> _act;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <param name="actions">
    /// The actions, for the state of the button; <see langword="null"/> shows «Скачать».
    /// </param>
    /// <param name="open">
    /// Opens the menu of the card.
    /// </param>
    /// <param name="act">
    /// Does what the button of the state does.
    /// </param>
    public NetworkTrackRow(TrackCard card, NetworkSearchActions? actions, Action<TrackCard> open, Action<TrackCard, NetworkDownloadState> act)
    {
        _card = card;
        _actions = actions;
        _open = open;
        _act = act;
        Name = "NetworkTrack." + card.ClusterId;
        MinHeight = 64;

        // The cover comes from the search (the view loads it); until then the tile keeps the note.
        var raw = card.Primary.Raw;
        Cover = new Artwork(ArtworkSize.Row)
        {
            CornerRadius = new(8),
            VerticalAlignment = VerticalAlignment.Center,
            Fallback = Placeholder(raw),
        };

        // The title ends with an ellipsis inside its own column; the labels after it never clip.
        var title = Ui.Text(card.Primary.Title, "Headline");
        title.FontWeight = FontWeight.Medium;
        var labels = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        labels.ClipToBounds = true;
        foreach (var label in OnlineSearchTexts.Badges(card.Version))
            labels.Children.Add(Ui.Badge(label));
        var titleLine = new Grid { ColumnDefinitions = new("*,Auto") };
        titleLine.Place(title, 0);
        titleLine.Place(labels, 1);
        var artist = card.Primary.Artists.Count > 0 ? string.Join(", ", card.Primary.Artists) : "";
        var line = TextFormat.JoinParts(artist, card.Primary.Raw.Album);

        // The sign of the source and the officiality are compact labels at the head of the second line: on a narrow screen they would take
        // the place of the title.
        var sourceLine = new Grid { ColumnDefinitions = new("Auto,Auto,*"), ColumnSpacing = 6 };
        sourceLine.Place(new SourceIcon(raw.Source, 16) { Name = "NetworkTrackSource" }, 0);
        sourceLine.Place(Ui.Badge(OnlineSearchTexts.OfficialityLabel(card.Primary.Raw.Officiality)), 1);
        var subtitle = Ui.Text(line, "Subhead", 1);
        sourceLine.Place(subtitle, 2);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { titleLine, sourceLine } };
        var duration = card.Primary.Raw.DurationMs is { } ms ? TextFormat.TrackTime(TimeSpan.FromMilliseconds(ms)) : "";

        // The marks can wrap when the row is narrow.
        var marks = new WrapPanel { ItemSpacing = 8, ClipToBounds = true };
        if (OnlineSearchTexts.CopyOriginLabel(raw) is { } origin)
            marks.Children.Add(Ui.Text(origin, "Caption"));
        // A file of a peer also tells its format, size and peer, and whether its size or its tags are doubtful.
        if (card.Primary.Raw.Soulseek is { } soulseek)
        {
            var parsed = Core.Sources.Soulseek.SoulseekPaths.Parse(soulseek.Hit.File);
            texts.Children.Add(Ui.Paragraph(SoulseekResultDetails.Info(soulseek), "Caption"));
            if (parsed.Suspicious)
                texts.Children.Add(Ui.Paragraph(Strings.Soulseek_SuspiciousSize, "Caption"));
            if (!parsed.Recognized)
                texts.Children.Add(Ui.Paragraph(Strings.Soulseek_TagsNotRecognized, "Caption"));
        }
        if (OnlineSearchTexts.RestrictionText(card.Primary.Raw.Restriction) is { } restriction)
            marks.Children.Add(Ui.Text(restriction, "Caption"));
        if (card.Primary.Raw.Soulseek is null && OnlineSearchTexts.QualityCaption(card.Primary.Raw.Format) is { Length: > 0 } quality)
            marks.Children.Add(Ui.Text(quality, "Caption"));
        if (card.Alternatives.Count > 0)
            marks.Children.Add(Ui.Text(OnlineSearchTexts.CopiesCaption(card.Alternatives.Count), "Caption"));
        if (card.HasBetterCopy)
        {
            // The label names why by what the sources declared and promises no replacement.
            var better = Ui.Text(OnlineSearchTexts.BetterCopyLabel(card.BetterReason), "Caption");
            better.Name = "BetterCopy";
            marks.Children.Add(better);
        }
        marks.IsVisible = marks.Children.Count > 0;
        texts.Children.Add(marks);
        if (card.Primary.MatchesMusicLink)
            texts.Children.Add(Ui.Paragraph(MusicLinkTexts.Match, "Caption"));
        if (!card.DurationChecked)
            texts.Children.Add(Ui.Paragraph(OnlineSearchTexts.DurationUnchecked, "Caption"));
        if (card.Primary.DurationDiffers)
            texts.Children.Add(Ui.Paragraph(OnlineSearchTexts.DurationDiffers, "Caption"));
        texts.Children.Add(_status);
        _status.IsVisible = false;

        // Keep the ownership and length together, clear of the title.
        var face = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12, Margin = new Thickness(16, 7, 0, 7), IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(face, AccessibilityView.Raw);
        face.Place(Cover, 0);
        face.Place(texts, 1);
        var length = Ui.Text(duration, "Subhead");
        length.Name = "TrackDuration";
        face.Place(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4,
            Children = { _collectionMark, length },
        }, 2);
        _button.Click += (_, _) => _act(_card, Current());
        _button.VerticalAlignment = VerticalAlignment.Center;
        var actionSlot = new Border { Child = _button, Margin = new Thickness(0, 0, 16, 0) };
        actionSlot.Role(MinWidthProperty, "Size.Touch");
        var row = new ItemRow(OnlineSearchTexts.SpeakTrack(card), () => _open(_card), face, actionSlot) { MinHeight = 64 };
        _collectionMark.IsMarked = card.Owned.State != OwnedState.No;
        _surface = row.Surface;
        _surface.Name = "NetworkTrackOpen";
        _surface.MenuRequested += () => _open(_card);
        Children.Add(row);
        // A copy that cannot be had without an account is muted and has no «Скачать».
        if (Restricted)
        {
            face.Opacity = 0.5;
            _button.IsVisible = false;
        }
        Refresh();
        AttachedToVisualTree += (_, _) =>
        {
            if (_actions is not null)
            {
                _actions.StatesChanged += Refresh;
                _actions.Watch(_card);
            }
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_actions is not null)
            {
                _actions.StatesChanged -= Refresh;
                _actions.Leave(_card);
            }
        };
    }

    /// <summary>
    /// Gets the card.
    /// </summary>
    public TrackCard Card => _card;

    /// <summary>
    /// Whether the copy of the row cannot be downloaded or previewed without an account.
    /// </summary>
    public bool Restricted => _card.Primary.Raw.Restriction != Core.Sources.SourceRestriction.None;

    /// <summary>
    /// Gets the tile of the cover.
    /// </summary>
    public Artwork Cover { get; }

    /// <summary>
    /// Gets the button.
    /// </summary>
    public DownloadButton Button => _button;

    private NetworkDownloadState Current() => _actions?.StateOf(_card) ?? (_card.Owned.State == OwnedState.Yes
        ? new NetworkDownloadState(NetworkPhase.Done, null, null, _card.Owned.TrackId)
        : NetworkDownloadState.Idle);

    private void Refresh()
    {
        var state = Current();
        var owned = _card.Owned.State != OwnedState.No || state is { Phase: NetworkPhase.Done, TrackId: not null };
        if (_collectionMark.IsMarked != owned)
        {
            _collectionMark.IsMarked = owned;
            AutomationProperties.SetName(_surface, OnlineSearchTexts.SpeakTrack(_card, owned));
        }
        var title = _card.Primary.Title;
        _button.Show(state.Phase switch
        {
            NetworkPhase.Waiting or NetworkPhase.Held or NetworkPhase.Blocked => DownloadButtonState.Waiting,
            NetworkPhase.Downloading => DownloadButtonState.Progress,
            NetworkPhase.Choice => DownloadButtonState.Choice,
            NetworkPhase.Done when state.TrackId is not null => DownloadButtonState.Play,
            NetworkPhase.Done => DownloadButtonState.Done,
            _ => DownloadButtonState.Download,
        }, state.Progress, title);
        var preparing = _actions?.PendingPreview == _card.Primary.Ref || _card.Alternatives.Any(a => a.Ref == _actions?.PendingPreview);
        var closed = _card.Primary.Raw.StreamAvailable == false;
        // A copy that cannot be had without an account (SoundCloud) has no button; a Bandcamp copy without a stream keeps it only to play the
        // track the collection has.
        _button.IsVisible = !Restricted && (!closed || state.Phase == NetworkPhase.Done);
        _status.IsVisible = preparing || closed;
        _status.Text = closed ? OnlineSearchTexts.BandcampPurchase : preparing ? OnlineSearchTexts.PreparingPreview : "";
    }
}
