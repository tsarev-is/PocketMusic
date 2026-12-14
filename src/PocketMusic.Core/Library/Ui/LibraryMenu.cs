namespace PocketMusic.Core.Library.Ui;

/// <summary>
/// Commands supported by library context menus and batch selection.
/// </summary>
public enum LibraryAction
{
    Play, Shuffle, Next, Append, Replace, ToPlaylist, Like, Unlike, Artist, Album, Lyrics, Details, Remove,
    Hide, HideOthers, Trash, Find, RemoveMissing, Unhide, Restore, Pin, Unpin, Edit, Delete, Earlier, Later, Up, Down,
    LessLike, Never, ExcludeFromRecommendations, Radio, SmartShuffle, EditRules, CopyPlaylist, ToFolder,
}

public static class TrackMenuBuilder
{
    public static List<LibraryAction[]> Build(string status, bool liked, bool lyrics, bool playlist, bool atAlbum, bool atSoleArtist,
        bool reactions = false, bool hideOthers = false)
    {
        if (status == "missing") return [[LibraryAction.Find, playlist ? LibraryAction.Remove : LibraryAction.RemoveMissing]];
        if (status == "hidden") return [[LibraryAction.Unhide]];
        if (status == "trashed") return [[LibraryAction.Restore]];
        List<LibraryAction> links = [LibraryAction.ToPlaylist, liked ? LibraryAction.Unlike : LibraryAction.Like];
        if (!atSoleArtist) links.Add(LibraryAction.Artist);
        if (!atAlbum) links.Add(LibraryAction.Album);
        List<LibraryAction[]> menu = [
            [LibraryAction.Next, LibraryAction.Append], links.ToArray(),
            // «Текст» is there for every track: one without lyrics opens the screen with «Текста нет» and «Найти текст».
            reactions ? [LibraryAction.Radio, LibraryAction.Lyrics, LibraryAction.Details] : [LibraryAction.Lyrics, LibraryAction.Details],
            playlist ? [LibraryAction.Remove, LibraryAction.Hide, LibraryAction.Trash]
                : hideOthers ? [LibraryAction.Hide, LibraryAction.HideOthers, LibraryAction.Trash] : [LibraryAction.Hide, LibraryAction.Trash],
        ];
        if (reactions) menu.Insert(menu.Count - 1, [LibraryAction.LessLike]);
        return menu;
    }
}

public static class ObjectMenuBuilder
{
    public static LibraryAction[][] Build(Section section, bool pinned, bool liked = false, bool favorites = false, bool reactions = false,
        bool generated = false, bool smart = false, bool hidden = false)
    {
        // An album whose tracks are all hidden has nothing to play or to put into a list.
        if (hidden) return [[LibraryAction.Unhide]];
        var pin = pinned ? LibraryAction.Unpin : LibraryAction.Pin;
        LibraryAction[] queue = [LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Next, LibraryAction.Append, LibraryAction.Replace];
        if (reactions && !favorites && !generated && !smart && section is (Section.Albums or Section.Playlists))
            queue = [LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.SmartShuffle, LibraryAction.Radio, LibraryAction.Next, LibraryAction.Append, LibraryAction.Replace];
        return section switch
        {
            Section.Albums => [queue, [LibraryAction.ToPlaylist, liked ? LibraryAction.Unlike : LibraryAction.Like, pin],
                [LibraryAction.Artist], [LibraryAction.Hide, LibraryAction.Trash]],
            Section.Artists when reactions => [[LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Radio, LibraryAction.Replace], [pin], [LibraryAction.Never]],
            Section.Artists => [[LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Replace], [pin]],
            Section.Playlists when favorites => [queue, [pin]],
            // A list the app made is replaced by its next edition: there is nothing to edit or to delete in it.
            Section.Playlists when generated => [queue],
            Section.Playlists when smart => [queue, [LibraryAction.EditRules, LibraryAction.CopyPlaylist, LibraryAction.ToFolder, pin], [LibraryAction.Delete]],
            Section.Playlists when reactions => [queue, [LibraryAction.Edit, pin, LibraryAction.ToFolder, LibraryAction.ExcludeFromRecommendations], [LibraryAction.Delete]],
            Section.Playlists => [queue, [LibraryAction.Edit, pin, LibraryAction.ToFolder], [LibraryAction.Delete]],
            Section.Folders => [[LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Append, LibraryAction.Replace]],
            _ => [],
        };
    }
}

public sealed class LibrarySelection
{
    private readonly HashSet<long> changed = [];
    public bool All { get; private set; }
    public int Count(int total) => All ? Math.Max(0, total - changed.Count) : changed.Count;
    public bool Contains(long id) => All != changed.Contains(id);
    public void Toggle(long id)
    {
        if (!changed.Add(id)) changed.Remove(id);
    }
    public void Include(long id)
    {
        if (All) changed.Remove(id);
        else changed.Add(id);
    }
    public void SelectAll() { All = true; changed.Clear(); }
    public void Clear() { All = false; changed.Clear(); }
}
