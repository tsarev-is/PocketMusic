using System.Text.Json;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Search;

/// <summary>
/// The «золотая» collection of the search tests: about 320 tracks of Russian and English artists, loaded through the real indexer.
/// </summary>
internal static class GoldenCollection
{
    public static async Task LoadAsync(TempLibrary lib)
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "Search", "golden.json");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        var requests = new List<IndexRequest>();
        foreach (var track in document.RootElement.GetProperty("tracks").EnumerateArray())
        {
            var artist = track.GetProperty("artist").GetString()!;
            var album = track.GetProperty("album").GetString()!;
            var title = track.GetProperty("title").GetString()!;
            var number = track.GetProperty("no").GetInt32();
            var file = lib.Lib(Safe(artist), Safe(album), $"{number:00} {Safe(title)}.mp3");
            var tags = new TagSnapshot
            {
                Title = title, Artists = [artist], AlbumArtist = artist, Album = album, TrackNumber = number,
                Genres = [track.GetProperty("genre").GetString()!],
            };
            requests.Add(new IndexRequest(
                new FileFacts(file, 1000, 1, SniffResult.Ok(ContainerKind.Mp3, "mp3")), tags, null, Provenance.LocalScan));
        }

        await lib.Indexer.IndexBatchAsync(requests);
        var playlists = new PlaylistService(lib.Writer, lib.Time);
        foreach (var name in document.RootElement.GetProperty("playlists").EnumerateArray())
        {
            await playlists.CreateAsync(name.GetString()!);
        }
    }

    public static long TrackId(TempLibrary lib, string title, string? artist = null)
    {
        return lib.Read(c => c.Scalar<long>(
            """
            SELECT t.id FROM track t JOIN recording r ON r.id = t.recording_id
            WHERE coalesce(t.title_override, r.title) = @title
              AND (@artist IS NULL OR EXISTS (SELECT 1 FROM recording_artist ra JOIN artist a ON a.id = ra.artist_id
                  WHERE ra.recording_id = t.recording_id AND a.name = @artist))
            ORDER BY t.id LIMIT 1
            """,
            ("@title", title), ("@artist", artist)));
    }

    private static string Safe(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == '?' ? '_' : c));
}
