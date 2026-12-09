namespace PocketMusic.Core.Search.Index;

/// <summary>
/// Kinds of searchable objects, their codes in <c>name_tri</c> and the definition of the FTS5 tables.
/// </summary>
public static class SearchSchema
{
    /// <summary>
    /// Version of the normalisation, transliteration and stemming rules. A stored version that differs starts a rebuild.
    /// </summary>
    public const int IndexVersion = 1;

    /// <summary>
    /// Tokenizer of the word indexes.
    /// </summary>
    public const string Tokenizer = "unicode61 remove_diacritics 2";

    /// <summary>
    /// FTS5 tables of the index with their columns, in the order of the migration.
    /// </summary>
    public static IReadOnlyList<(string Table, string Columns, string Options)> Tables { get; } =
    [
        ("track_fts", "title, artist, album, aliases, translit, stems, tags, lyrics", "tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2'"),
        ("artist_fts", "name, aliases, translit, stems", "tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2'"),
        ("album_fts", "title, artist, translit, stems", "tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2'"),
        ("playlist_fts", "name, translit, stems", "tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2'"),
        ("folder_fts", "name, translit, stems", "tokenize = 'unicode61 remove_diacritics 2', prefix = '1 2'"),
        ("name_tri", "kind UNINDEXED, ref_id UNINDEXED, name", "tokenize = 'trigram'"),
    ];

    /// <summary>
    /// Statements that create the FTS5 tables (used to recreate a corrupted index).
    /// </summary>
    public static IEnumerable<string> CreateStatements =>
        Tables.Select(t => $"CREATE VIRTUAL TABLE {t.Table} USING fts5({t.Columns}, {t.Options})");

    /// <summary>
    /// Column weights of <c>bm25</c> per table.
    /// </summary>
    /// <param name="kind">
    /// Kind of object.
    /// </param>
    /// <returns>
    /// Comma-separated weights in the order of the table's columns.
    /// </returns>
    public static string Bm25Weights(SearchKind kind) => kind switch
    {
        SearchKind.Track => "3, 2.5, 1.5, 2, 1.5, 1, 0.8, 0.4",
        SearchKind.Artist => "3, 2, 1.5, 1",
        SearchKind.Album => "3, 2.5, 1.5, 1",
        _ => "3, 1.5, 1",
    };

    /// <summary>
    /// Name of the FTS5 table of a kind.
    /// </summary>
    /// <param name="kind">
    /// Kind of object.
    /// </param>
    /// <returns>
    /// The table name.
    /// </returns>
    public static string Table(SearchKind kind) => kind switch
    {
        SearchKind.Track => "track_fts",
        SearchKind.Artist => "artist_fts",
        SearchKind.Album => "album_fts",
        SearchKind.Playlist => "playlist_fts",
        _ => "folder_fts",
    };
}

/// <summary>
/// A kind of searchable object. The value is the code in <c>name_tri</c> (<c>rowid = id * 8 + code</c>).
/// </summary>
public enum SearchKind
{
    /// <summary>
    /// A track.
    /// </summary>
    Track = 0,

    /// <summary>
    /// An artist.
    /// </summary>
    Artist = 1,

    /// <summary>
    /// An album (release).
    /// </summary>
    Album = 2,

    /// <summary>
    /// A playlist of the owner.
    /// </summary>
    Playlist = 3,

    /// <summary>
    /// A folder of the collection.
    /// </summary>
    Folder = 4,
}
