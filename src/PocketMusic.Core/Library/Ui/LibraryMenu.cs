namespace PocketMusic.Core.Library.Ui;

/// <summary>
/// Commands supported by library context menus and batch selection.
/// </summary>
public enum LibraryAction
{
    Play, Shuffle, Next, Append, Replace, ToPlaylist, Like, Unlike, Artist, Album, Lyrics, Details, Remove,
    Hide, Trash, Find, RemoveMissing, Unhide, Restore, Pin, Unpin, Edit, Delete, Earlier, Later, Up, Down,
}

public static class TrackMenuBuilder
{
    public static List<LibraryAction[]> Build(string status, bool liked, bool lyrics, bool playlist, bool atAlbum, bool atSoleArtist)
    {
        if (status == "missing") return [[LibraryAction.Find, playlist ? LibraryAction.Remove : LibraryAction.RemoveMissing]];
        if (status == "hidden") return [[LibraryAction.Unhide]];
        if (status == "trashed") return [[LibraryAction.Restore]];
        List<LibraryAction> links = [LibraryAction.ToPlaylist, liked ? LibraryAction.Unlike : LibraryAction.Like];
        if (!atSoleArtist) links.Add(LibraryAction.Artist);
        if (!atAlbum) links.Add(LibraryAction.Album);
        return [
            [LibraryAction.Next, LibraryAction.Append], links.ToArray(),
            // «Текст» is there for every track: one without lyrics opens the screen with «Текста нет» and «Найти текст».
            [LibraryAction.Lyrics, LibraryAction.Details],
            playlist ? [LibraryAction.Remove, LibraryAction.Hide, LibraryAction.Trash] : [LibraryAction.Hide, LibraryAction.Trash],
        ];
    }
}

public static class ObjectMenuBuilder
{
    public static LibraryAction[][] Build(Section section, bool pinned, bool liked = false, bool favorites = false)
    {
        var pin = pinned ? LibraryAction.Unpin : LibraryAction.Pin;
        LibraryAction[] queue = [LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Next, LibraryAction.Append, LibraryAction.Replace];
        return section switch
        {
            Section.Albums => [queue, [LibraryAction.ToPlaylist, liked ? LibraryAction.Unlike : LibraryAction.Like, pin],
                [LibraryAction.Artist], [LibraryAction.Hide, LibraryAction.Trash]],
            Section.Artists => [[LibraryAction.Play, LibraryAction.Shuffle, LibraryAction.Replace], [pin]],
            Section.Playlists when favorites => [queue, [pin]],
            Section.Playlists => [queue, [LibraryAction.Edit, pin], [LibraryAction.Delete]],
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
