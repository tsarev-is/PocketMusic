using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Shell;

namespace PocketMusic.Library;

public sealed partial class LibraryScreen
{
    private sealed record SavedPlace(ContinueObjectRef Target, string Track);

    private async Task<SavedPlace?> SavedPlaceAsync(ResumeObjectType type, long id, bool generated = false)
    {
        var target = new ContinueObjectRef(type, id);
        if (await actions.Resume.GetPlaceAsync(target) is not { } saved) return null;
        // A list with nothing left to begin with has nothing to continue, whatever the library still knows about the saved track.
        var tracks = await actions.Catalogue.List(LibraryScreenModel.Contents(type == ResumeObjectType.Album ? new AlbumRef(id) : new PlaylistRef(id))).IdsAsync(true);
        tracks.RemoveAll(NetworkTrackIds.IsNetwork);
        if (generated && actions.Recommendations is { } recommendations) tracks = await recommendations.Reactions.WithoutDislikedAsync(tracks);
        if (tracks.Count == 0) return null;
        var source = actions.Catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: saved));
        return (await source.GetPageAsync(0)).FirstOrDefault() is { Status: "visible" } track
            ? new SavedPlace(target, track.Title) : null;
    }

    private bool CompactPlayback => GetValue(FontScaleProperty) >= 1.3 || Bounds.Width is > 0 and < 340;

    private sealed class LibraryHeader : PictureHeading
    {
        internal TextBlock Facts { get; }
        internal Grid Playback { get; }
        internal Button? Heart { get; }

        internal LibraryHeader(LibraryScreen screen, ListRow info, Control picture, string metadata, SavedPlace? saved = null,
            Button? heart = null, Action? openArtist = null) : base(picture)
        {
            var (heading, facts) = AlbumHeading.Add(Details, null, info.Title, info.AlbumArtist, metadata, openArtist);
            heading.Name = info.Kind switch
            {
                Section.Artists => "ArtistHeading",
                Section.Playlists => "PlaylistHeading",
                _ => "AlbumHeading",
            };
            heading.Margin = new(0, 16, 0, 0);
            this.heading = heading;
            screen.TrackHeading(heading);
            Facts = facts;
            facts.Margin = new(0, 4, 0, 0);
            facts.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            row = new Grid { ColumnDefinitions = new("*,Auto,Auto"), Margin = new(0, 12, 0, 0) };
            Playback = PlaybackButtons.Create(false, shuffle => screen.actions.Run(() =>
                screen.actions.PlayAsync(screen.PlaySpec(), info.Title, shuffle: shuffle)), screen.CompactPlayback);
            row.Place(Playback, 0);
            Heart = heart;
            if (heart != null)
            {
                heart.Margin = new(8, 0, 0, 0);
                row.Place(heart, 1);
            }

            // On a computer everything that can be done with the page stands in one row; a phone has «Ещё» at the top.
            more = Ui.IconButton(Icons.MoreVert, Strings.LibMore, screen.ShowMore);
            more.Name = "HeadingMore";
            more.IsVisible = false;
            row.Place(more, 2);
            Details.Children.Add(row);
            if (saved != null)
            {
                var label = string.Format(Strings.LibContinueTrack, saved.Track);
                var resume = Ui.Button(label, () => screen.actions.Run(() => screen.actions.ResumeAsync(saved.Target)), "link");
                resume.HorizontalAlignment = HorizontalAlignment.Stretch;
                var text = Ui.Text(label, "Subhead");
                text.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                resume.Content = text;
                AutomationProperties.SetName(resume, label);
                Details.Children.Add(resume);
            }
        }

        private readonly TextBlock heading;
        private readonly Grid row;
        private readonly Button more;

        /// <inheritdoc />
        protected override void Arrange(bool wide)
        {
            row.ColumnDefinitions[0].Width = wide ? GridLength.Auto : GridLength.Star;
            row.HorizontalAlignment = wide ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            row.Margin = new(0, wide ? 20 : 12, 0, 0);
            PlaybackButtons.KeepToLabels(Playback, wide);
            more.IsVisible = wide;
            // The margins of the page are set on the head itself by its slot.
            Children[0].Margin = new(0, wide ? 8 : 0, 0, wide ? 20 : 0);
            heading.Margin = new(0, wide ? 0 : 16, 0, 0);
            heading.Classes.Set("TextTitle1", !wide);
            heading.Classes.Set("TextDisplay", wide);
        }
    }
}
