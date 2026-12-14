using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;

namespace PocketMusic.Library;

public sealed partial class LibraryScreen
{
    private sealed record SavedPlace(ContinueObjectRef Target, string Track);

    private async Task<SavedPlace?> SavedPlaceAsync(ResumeObjectType type, long id)
    {
        var recent = (await actions.Resume.GetRecentAsync()).FirstOrDefault(item =>
            item.ObjectType == type && item.ObjectId == id && !item.Finished);
        if (recent is null) return null;
        var source = actions.Catalogue.List(new(Section.Tracks, new(ListSort.Name), Track: recent.TrackId));
        return (await source.GetPageAsync(0)).FirstOrDefault() is { Status: "visible" } track
            ? new SavedPlace(recent.Target, track.Title) : null;
    }

    private bool CompactPlayback => GetValue(FontScaleProperty) >= 1.3 || Bounds.Width is > 0 and < 340;

    private sealed class LibraryHeader : StackPanel
    {
        internal TextBlock Facts { get; }
        internal Grid Playback { get; }
        internal Button? Heart { get; }

        internal LibraryHeader(LibraryScreen screen, ListRow info, Control picture, string metadata, SavedPlace? saved = null,
            Button? heart = null, Action? openArtist = null)
        {
            var (heading, facts) = AlbumHeading.Add(this, picture, info.Title, info.AlbumArtist, metadata, openArtist);
            heading.Name = info.Kind switch
            {
                Section.Artists => "ArtistHeading",
                Section.Playlists => "PlaylistHeading",
                _ => "AlbumHeading",
            };
            heading.Margin = new(0, 16, 0, 0);
            screen.TrackHeading(heading);
            Facts = facts;
            facts.Margin = new(0, 4, 0, 0);
            facts.Role(TextBlock.ForegroundProperty, "Text.Secondary");
            var row = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = heart is null ? 0 : 8, Margin = new(0, 12, 0, 0) };
            Playback = PlaybackButtons.Create(false, shuffle => screen.actions.Run(() =>
                screen.actions.PlayAsync(screen.PlaySpec(), info.Title, shuffle: shuffle)), screen.CompactPlayback);
            row.Place(Playback, 0);
            Heart = heart;
            if (heart != null) row.Place(heart, 1);
            Children.Add(row);
            if (saved != null)
            {
                var label = string.Format(Strings.LibContinueTrack, saved.Track);
                var resume = Ui.Button(label, () => screen.actions.Run(() => screen.actions.Resume.ResumeAsync(saved.Target)), "link");
                resume.Padding = default;
                resume.HorizontalAlignment = HorizontalAlignment.Stretch;
                var text = Ui.Text(label, "Subhead");
                text.Role(TextBlock.ForegroundProperty, "Text.Secondary");
                resume.Content = text;
                AutomationProperties.SetName(resume, label);
                Children.Add(resume);
            }
        }
    }
}
