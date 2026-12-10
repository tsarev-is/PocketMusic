namespace PocketMusic.Core.Search.Index;

/// <summary>
/// Kinds of searchable objects, their codes in <c>name_tri</c> and the definition of the FTS5 tables.
/// </summary>
public static class SearchSchema
{
    /// <summary>
    /// Version of the normalisation, transliteration and stemming rules and of what the index holds. A stored version that differs
    /// starts a rebuild. Version 4 added the lyrics of the tracks, one entry per line with words of their own
    /// (versions 2 and 3 never left development). Version 5 moved the
    /// lines into a table of their own, so the statistics BM25 ranks the names with count only the names.
    /// </summary>
    public const int IndexVersion = 5;

    /// <summary>
    /// Number of the <c>line</c> column of <see cref="LyricsTable"/>, as <c>highlight()</c> counts it.
    /// </summary>
    public const int LyricsColumn = 0;

    /// <summary>
    /// The FTS5 table of the lines of lyrics. Names stay alone in <c>track_fts</c>: BM25 takes its row count and average lengths over
    /// the whole table, so lines of lyrics in it would change the order of names.
    /// </summary>
    public const string LyricsTable = "lyrics_fts";

    /// <summary>
    /// First rowid of the lines in <see cref="LyricsTable"/>. Every line of the lyrics of a track is an entry of its own at
    /// <c>LyricsRowBase + track * LyricsLinesPerTrack + line</c>: a match never runs over two lines, and the found row is the line.
    /// </summary>
    public const long LyricsRowBase = 1L << 40;

    /// <summary>
    /// The most lines of one track that are indexed.
    /// </summary>
    public const int LyricsLinesPerTrack = 4096;

    /// <summary>
    /// Gets the rowid of the entry of a line of lyrics.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="line">
    /// Number of the line among the lines of the lyrics screen.
    /// </param>
    /// <returns>
    /// The rowid in <see cref="LyricsTable"/>.
    /// </returns>
    public static long LyricsRow(long trackId, int line) => LyricsRowBase + trackId * LyricsLinesPerTrack + line;

    /// <summary>
    /// The letter that starts every word of a line of lyrics in the index. With it the words of lyrics are other words than the words
    /// of names: a search by name does not walk through the thousands of lines that sing its word, and their number does not change
    /// the weight of the word among names.
    /// </summary>
    public const char LyricsWordMark = '\u0298';

    /// <summary>
    /// Makes the text of a line of lyrics for the index.
    /// </summary>
    /// <param name="normalized">
    /// The line after <c>TextNormalizer.Normalize</c>: words separated by single spaces.
    /// </param>
    /// <returns>
    /// The same words, each after <see cref="LyricsWordMark"/>; empty for an empty line.
    /// </returns>
    public static string LyricsText(string normalized) =>
        normalized.Length == 0 ? "" : LyricsWordMark + normalized.Replace(" ", " " + LyricsWordMark, StringComparison.Ordinal);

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
        (LyricsTable, "line", "tokenize = 'unicode61 remove_diacritics 2'"),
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
