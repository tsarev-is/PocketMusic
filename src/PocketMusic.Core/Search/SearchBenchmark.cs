using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Search;

/// <summary>
/// A synthetic collection and a fixed set of 200 queries for measuring search time (on a PC and on the phone).
/// </summary>
public static class SearchBenchmark
{
    private static readonly string[] RussianWords =
    [
        "звезда", "ночь", "город", "любовь", "дорога", "ветер", "солнце", "море", "небо", "огонь", "зима", "весна", "дождь", "лето",
        "сердце", "мечта", "песня", "ангел", "время", "тень", "река", "поезд", "музыка", "танец", "свет", "дом", "улица", "птица",
        "кино", "крылья", "война", "мир", "осень", "утро", "вечер", "метро", "гроза", "цветы", "камень", "прощание",
    ];

    private static readonly string[] EnglishWords =
    [
        "dream", "night", "city", "love", "road", "wind", "sun", "sea", "sky", "fire", "winter", "spring", "rain", "summer", "heart",
        "angel", "time", "shadow", "river", "train", "music", "dance", "light", "home", "street", "bird", "wings", "war", "peace",
        "autumn", "morning", "evening", "storm", "flowers", "stone", "radio", "head", "queen", "muse", "ghost",
    ];

    private static readonly string[] Genres = ["Rock", "Pop", "Электроника", "Jazz", "Рок", "Metal", "Hip-Hop", "Классика", "Folk", "Ambient"];

    /// <summary>
    /// Creates the collection in an empty library inside the caller's write transaction.
    /// </summary>
    /// <param name="connection">
    /// The writing connection.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks; there is about one artist per twelve tracks and one album per ten.
    /// </param>
    public static void Seed(SqliteConnection connection, int tracks)
    {
        var random = new Random(20260209);
        var artists = Math.Max(1, tracks / 12);
        var albums = Math.Max(1, tracks / 10);
        for (var i = 1; i <= artists; i++)
        {
            var name = Name(random, i, 2);
            connection.Execute(
                "INSERT INTO artist(id, name, name_norm, sort_name) VALUES (@id, @name, @norm, @sort)",
                ("@id", i), ("@name", name), ("@norm", TextNormalizer.Normalize(name)), ("@sort", PocketMusic.Core.Text.SortName.Compute(name)));
        }

        for (var i = 1; i <= albums; i++)
        {
            var title = Name(random, i + 7, 2);
            connection.Execute(
                "INSERT INTO release(id, title, title_norm, album_artist_id, date, created_at) VALUES (@id, @title, @norm, @artist, @date, @id)",
                ("@id", i), ("@title", title), ("@norm", TextNormalizer.Normalize(title)), ("@artist", 1 + random.Next(artists)), ("@date", (1980 + random.Next(45)).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        for (var i = 1; i <= tracks; i++)
        {
            var title = Name(random, i + 13, 1 + random.Next(3));
            var album = 1 + random.Next(albums);
            connection.Execute("INSERT INTO recording(id, title, duration_ms) VALUES (@id, @title, @duration)", ("@id", i), ("@title", title), ("@duration", 120000 + random.Next(240000)));
            connection.Execute(
                "INSERT INTO track(id, recording_id, release_id, title_norm, track_no, added_at) VALUES (@id, @id, @album, @norm, @no, @id)",
                ("@id", i), ("@album", album), ("@norm", TextNormalizer.Normalize(title)), ("@no", 1 + i % 14));
            connection.Execute(
                "INSERT INTO recording_artist(recording_id, artist_id, position) VALUES (@id, (SELECT album_artist_id FROM release WHERE id = @album), 0)",
                ("@id", i), ("@album", album));
            if (i % 3 == 0)
            {
                connection.Execute("INSERT INTO track_genre(track_id, genre) VALUES (@id, @genre)", ("@id", i), ("@genre", Genres[random.Next(Genres.Length)]));
            }
        }
    }

    /// <summary>
    /// Gives lyrics to the generated tracks: thirty lines of the same words the names are made of, synchronized for every second
    /// track. The search budget is measured with them.
    /// </summary>
    /// <param name="connection">
    /// The writing connection; the tracks of <see cref="Seed"/> are there.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks that were generated.
    /// </param>
    /// <param name="share">
    /// One track of this many gets lyrics.
    /// </param>
    public static void SeedLyrics(SqliteConnection connection, int tracks, int share = 2)
    {
        var random = new Random(20261210);
        for (var i = 1; i <= tracks; i += share)
        {
            var synced = i % (share * 2) == 1;
            var lines = new List<string>();
            for (var line = 0; line < 30; line++)
            {
                var words = Name(random, i + line, 4 + random.Next(4));
                lines.Add(synced ? FormattableString.Invariant($"[{line * 6 / 60:00}:{line * 6 % 60:00}.00]{words}") : words);
            }

            var text = string.Join('\n', lines);
            connection.Execute(
                "INSERT INTO lyrics(recording_id, plain, synced_lrc, source, fetched_at, outcome) VALUES (@id, @plain, @synced, 'lrclib', @id, @outcome)",
                ("@id", i), ("@plain", synced ? null : text), ("@synced", synced ? text : null), ("@outcome", synced ? "synced" : "plain"));
        }
    }

    /// <summary>
    /// Queries that look for a line of lyrics: two and three words of the word lists in a row.
    /// </summary>
    /// <returns>
    /// Forty queries.
    /// </returns>
    public static IReadOnlyList<string> LyricsQueries()
    {
        var random = new Random(11);
        var queries = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var list = i % 3 == 0 ? EnglishWords : RussianWords;
            queries.Add(string.Join(' ', Enumerable.Range(0, 2 + i % 2).Select(_ => list[random.Next(list.Length)])));
        }

        return queries;
    }

    /// <summary>
    /// The 200 queries: prefixes of one and two characters, words and names, transliteration, the wrong keyboard layout,
    /// substrings and typos.
    /// </summary>
    /// <param name="tracks">
    /// The collection size that <see cref="Seed"/> was called with.
    /// </param>
    /// <returns>
    /// The queries.
    /// </returns>
    public static IReadOnlyList<string> Queries(int tracks)
    {
        _ = tracks;
        var random = new Random(7);
        var queries = new List<string>();
        var all = RussianWords.Concat(EnglishWords).ToList();
        string Pick() => all[random.Next(all.Count)];
        for (var i = 0; i < 25; i++)
        {
            queries.Add(Pick()[..1]);
        }

        for (var i = 0; i < 25; i++)
        {
            queries.Add(Pick()[..2]);
        }

        for (var i = 0; i < 40; i++)
        {
            var word = Pick();
            queries.Add(word[..Math.Min(word.Length, 3 + random.Next(3))]);
        }

        for (var i = 0; i < 40; i++)
        {
            queries.Add(Pick() + " " + Pick());
        }

        for (var i = 0; i < 25; i++)
        {
            var word = Pick();
            queries.Add(KeyboardLayout.TryConvert(word, out var converted) ? converted : word);
        }

        for (var i = 0; i < 15; i++)
        {
            var word = EnglishWords[random.Next(EnglishWords.Length)];
            queries.Add(word[1..^1]);
        }

        for (var i = 0; i < 30; i++)
        {
            var word = Pick();
            var at = 1 + random.Next(word.Length - 2);
            queries.Add(word.Remove(at, 1));
        }

        return queries;
    }

    private static string Name(Random random, int salt, int words)
    {
        var parts = new List<string>();
        var russian = (salt + random.Next(2)) % 3 != 0;
        for (var i = 0; i < words; i++)
        {
            var list = russian ? RussianWords : EnglishWords;
            var word = list[random.Next(list.Length)];
            parts.Add(i == 0 ? char.ToUpperInvariant(word[0]) + word[1..] : word);
        }

        return string.Join(' ', parts);
    }
}
