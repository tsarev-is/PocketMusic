using Avalonia.Controls;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Health;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Texts;
using ArtistRef = PocketMusic.Shell.ArtistRef;

namespace PocketMusic.Library;

/// <summary>
/// «Исправить исполнителя»: of one track, through its tags, or of every track of the artist, which becomes one with the artist of the right name.
/// </summary>
/// <param name="actions">
/// The actions of the library.
/// </param>
/// <param name="joins">
/// The corrections.
/// </param>
/// <param name="editors">
/// Makes the editor of the tags of one track.
/// </param>
/// <param name="follows">
/// The subscriptions, which go with their artists.
/// </param>
public sealed class ArtistCorrectionFlow(LibraryActions actions, ArtistJoins joins, Func<TagEditorViewModel> editors, ArtistFollows? follows = null)
{
    /// <summary>
    /// How many names are offered under the field.
    /// </summary>
    internal const int MostNames = 5;

    /// <summary>
    /// Opens the sheet for the artist of a track.
    /// </summary>
    /// <param name="sheets">
    /// The sheet host.
    /// </param>
    /// <param name="trackId">
    /// A track of the collection.
    /// </param>
    /// <param name="source">
    /// The control that gets the focus back.
    /// </param>
    internal void OfTrack(SheetHost sheets, long trackId, Control? source = null) => actions.Run(async () =>
    {
        var editor = editors();
        await editor.OpenTrackAsync(trackId);
        if (!editor.Loaded)
        {
            actions.Notice(HealthTexts.Failed);
            return;
        }

        var form = await joins.ReadTrackAsync(trackId);
        if (form.Several.Count > 0)
        {
            PlayerSheets.Choices(sheets, ShellTexts.CorrectArtist,
                form.Several.Select(artist => (artist.Name, (Action)(() => CorrectArtistSheet.Show(sheets, this, artist.Name, artist.Hints, artist, null, null)))), source);
            return;
        }

        CorrectArtistSheet.Show(sheets, this, form.Artist?.Name ?? editor.Value(TagField.Artist), form.Hints, form.Artist, name =>
        {
            editor.SetValue(TagField.Title, ArtistJoins.WithoutArtist(editor.Value(TagField.Title), name));
            editor.SetValue(TagField.Artist, name);
            if (form.OwnAlbum)
            {
                editor.SetValue(TagField.AlbumArtist, name);
            }

            return editor.SaveAsync();
        }, source);
    });

    /// <summary>
    /// Opens the sheet for every track of an artist.
    /// </summary>
    /// <param name="sheets">
    /// The sheet host.
    /// </param>
    /// <param name="artistId">
    /// <c>artist.id</c>.
    /// </param>
    internal void OfArtist(SheetHost sheets, long artistId) => actions.Run(async () =>
    {
        if (await joins.ReadAsync(artistId) is { } artist)
        {
            CorrectArtistSheet.Show(sheets, this, artist.Name, artist.Hints, artist, null, null);
        }
    });

    /// <summary>
    /// The actions of the menu of an artist.
    /// </summary>
    /// <param name="sheets">
    /// The sheet host.
    /// </param>
    /// <param name="artistId">
    /// <c>artist.id</c>.
    /// </param>
    /// <returns>
    /// «Исправить исполнителя», and «Разъединить исполнителей» when the owner has joined some.
    /// </returns>
    internal async Task<IReadOnlyList<MenuAction>> MenuAsync(SheetHost sheets, long artistId)
    {
        if (await joins.ReadAsync(artistId) is null)
        {
            return [];
        }

        var correct = new MenuAction(ShellTexts.CorrectArtist, Icons.Edit, () =>
        {
            OfArtist(sheets, artistId);
            return null;
        });
        return await joins.JoinedAsync(artistId) is not { Count: > 0 } joined ? [correct] :
        [
            correct,
            new MenuAction(ShellTexts.SeparateArtists, Icons.SwapHoriz, () =>
            {
                PlayerSheets.Choices(sheets, ShellTexts.SeparateArtists,
                    joined.Select(spelling => ($"{spelling.Name} · {Nouns.Track.Count(spelling.Tracks)}", (Action)(() => actions.Run(() => SeparateAsync(artistId, spelling))))));
                return null;
            }),
        ];
    }

    /// <summary>
    /// Does something of the sheet, and says so when it fails.
    /// </summary>
    /// <param name="work">
    /// The work.
    /// </param>
    /// <returns>
    /// Its end.
    /// </returns>
    internal Task RunAsync(Func<Task> work) => actions.RunAsync(work);

    /// <summary>
    /// The artists of the library whose names have a text in them.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// The names.
    /// </returns>
    internal async Task<IReadOnlyList<string>> NamesAsync(string text) => string.IsNullOrWhiteSpace(text) ? [] :
        (await actions.Catalogue.List(new(Section.Artists, new(ListSort.Name), text.Trim())).GetPageAsync(0)).Where(row => row.Id > 0).Select(row => row.Title).ToList();

    /// <summary>
    /// Corrects an artist with all its tracks.
    /// </summary>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="name">
    /// The right name.
    /// </param>
    /// <returns>
    /// Whether it could be done.
    /// </returns>
    internal async Task<bool> CorrectAsync(ArtistForm artist, string name)
    {
        if (await joins.CorrectAsync(artist.Id, name, artist.Name) is not { } done)
        {
            return false;
        }

        // An open page of the artist that is gone becomes the page of the one its tracks belong to.
        foreach (var page in actions.Shell?.Tabs.SelectMany(tab => tab.Stack.Pages) ?? [])
        {
            if (page.ViewModel is LibraryScreenModel { Target: ArtistRef { ArtistId: var shown } } model && shown == artist.Id)
            {
                model.Target = new ArtistRef(done.ArtistId);
            }
        }

        actions.Notice(string.Format(ShellTexts.ArtistCorrected, done.Former, done.Name), new LibraryUndo(async () =>
        {
            try
            {
                await done.Undo.UndoAsync();
            }
            catch (InvalidOperationException)
            {
                // A new track of the artist, for example: the menu takes the two apart without losing it.
                actions.Notice(ShellTexts.CorrectUndoLate);
                return;
            }

            await FollowAsync();
        }));
        await FollowAsync();
        actions.Refresh();
        return true;
    }

    private async Task SeparateAsync(long artistId, JoinedSpelling spelling)
    {
        if (await joins.SeparateAsync(artistId, spelling.Key) is not null)
        {
            actions.Notice(string.Format(ShellTexts.ArtistSeparated, spelling.Name));
            await FollowAsync();
        }

        actions.Refresh();
    }

    private async Task FollowAsync()
    {
        if (follows is { Loaded: true })
        {
            await follows.LoadAsync();
        }
    }
}
