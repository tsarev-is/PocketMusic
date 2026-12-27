namespace PocketMusic.Core.Library.Health;

/// <summary>
/// A category of the report «Здоровье библиотеки», in the order of the screen.
/// </summary>
public enum HealthCategory
{
    /// <summary>
    /// «Без тегов»: tracks without a title or an artist in the tags.
    /// </summary>
    NoTags,

    /// <summary>
    /// «Теги в старой кодировке»: tracks whose file keeps cp1251 text in single-byte tag fields (the index decodes it).
    /// </summary>
    LegacyTags,

    /// <summary>
    /// «Неаккуратные названия»: tracks whose names carry a number, the artist, the name of the file, the junk of a download or a site, and
    /// that were not tidied by themselves.
    /// </summary>
    UntidyNames,

    /// <summary>
    /// «Несобранные альбомы»: scattered tracks that fit several editions of an album equally well.
    /// </summary>
    ScatteredAlbums,

    /// <summary>
    /// «Без обложки»: albums and singles without an embedded or found cover.
    /// </summary>
    NoCover,

    /// <summary>
    /// «Возможные дубликаты»: tracks whose files have close fingerprints and durations.
    /// </summary>
    Duplicates,

    /// <summary>
    /// «Битые файлы»: files the analyzer could not decode.
    /// </summary>
    Broken,

    /// <summary>
    /// «Подозрение на апскейл»: lossless or high-bitrate files with a cutoff below the one expected.
    /// </summary>
    Upscale,

    /// <summary>
    /// «Ниже цели качества»: tracks whose primary file does not reach the target of quality.
    /// </summary>
    BelowTarget,

    /// <summary>
    /// «Неподдерживаемые форматы»: files in <c>Library/</c> and <c>Inbox/</c> the library does not take.
    /// </summary>
    Unsupported,

    /// <summary>
    /// «Нет текста»: tracks with no lyrics in the tags or in LRCLIB.
    /// </summary>
    NoLyrics,

    /// <summary>
    /// «Исправлено автоматически»: the names, covers and albums the app tidied by itself, each with «Вернуть как было».
    /// </summary>
    AutoFixed,
}

/// <summary>
/// The count of one category.
/// </summary>
/// <param name="Category">
/// The category.
/// </param>
/// <param name="Count">
/// The tracks, albums or files with the problem.
/// </param>
/// <param name="NeedsAnalysis">
/// Whether the category depends on the analysis of the files.
/// </param>
/// <param name="Unchecked">
/// «Не проверено: N» of «Нет текста»: tracks whose lyrics were never looked for.
/// </param>
public sealed record HealthCount(HealthCategory Category, int Count, bool NeedsAnalysis, int Unchecked = 0);

/// <summary>
/// How far the analysis of the library is.
/// </summary>
/// <param name="Done">
/// Files analysed (or given up).
/// </param>
/// <param name="Total">
/// Published files.
/// </param>
public sealed record HealthAnalysis(long Done, long Total)
{
    /// <summary>
    /// Whether every file is analysed.
    /// </summary>
    public bool Complete => Done >= Total;
}

/// <summary>
/// The report: a count per category, the size of the library and the state of the analysis.
/// </summary>
/// <param name="Counts">
/// The categories in the order of <see cref="HealthCategory"/>.
/// </param>
/// <param name="Tracks">
/// Active tracks in the library.
/// </param>
/// <param name="Analysis">
/// The state of the analysis.
/// </param>
public sealed record HealthReport(IReadOnlyList<HealthCount> Counts, long Tracks, HealthAnalysis Analysis)
{
    /// <summary>
    /// Whether «Исправлять названия и обложки» has names, covers or albums to look at.
    /// </summary>
    public bool TidyDue { get; init; }

    /// <summary>
    /// How many decisions of the owner a category waits for, the same ones Home asks about; a category without any is not here.
    /// </summary>
    public IReadOnlyDictionary<HealthCategory, int> Questions { get; init; } = new Dictionary<HealthCategory, int>();

    /// <summary>
    /// Whether no category has a problem.
    /// </summary>
    public bool Clean => Counts.All(count => count.Count == 0);

    /// <summary>
    /// Gets the count of one category.
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <returns>
    /// The count.
    /// </returns>
    public HealthCount this[HealthCategory category] => Counts.Single(count => count.Category == category);
}

/// <summary>
/// What the owner reads about one item of a category.
/// </summary>
public enum HealthNote
{
    /// <summary>
    /// Nothing more.
    /// </summary>
    None,

    /// <summary>
    /// «Распознаём трек»: the owner asked, AcoustID or the enrichment has not answered yet.
    /// </summary>
    Recognizing,

    /// <summary>
    /// «Нужна проверка»: the enrichment found close candidates.
    /// </summary>
    NeedsReview,

    /// <summary>
    /// «Не удалось распознать трек»: the enrichment found nothing.
    /// </summary>
    NotRecognized,

    /// <summary>
    /// «Ждёт сети»: a batch waits for the network.
    /// </summary>
    WaitingNetwork,

    /// <summary>
    /// «Сервис недоступен»: the service did not answer.
    /// </summary>
    ServiceUnavailable,

    /// <summary>
    /// «Текста нет в LRCLIB».
    /// </summary>
    NotInLrclib,

    /// <summary>
    /// «Проверяется»: «Проверить снова» of a broken file has no outcome yet.
    /// </summary>
    Rechecking,
}

/// <summary>
/// One row of a category list.
/// </summary>
/// <param name="Category">
/// The category.
/// </param>
/// <param name="Title">
/// The track or album title, or the file name.
/// </param>
/// <param name="Subtitle">
/// The artist, or the path of a file.
/// </param>
public sealed record HealthItem(HealthCategory Category, string Title, string Subtitle)
{
    /// <summary>
    /// The track, when the row is a track.
    /// </summary>
    public long? TrackId { get; init; }

    /// <summary>
    /// The album, when the row is an album (or the album of the track).
    /// </summary>
    public long? ReleaseId { get; init; }

    /// <summary>
    /// The file the problem is about.
    /// </summary>
    public long? FileId { get; init; }

    /// <summary>
    /// The SHA-256 of that file, which keeps «Не показывать» across a move.
    /// </summary>
    public string? Sha256 { get; init; }

    /// <summary>
    /// The path of an unsupported file.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>
    /// The container of an unsupported file («WMA»), or the quality caption of a track («AAC 128»).
    /// </summary>
    public string? Format { get; init; }

    /// <summary>
    /// The size of an unsupported file in bytes.
    /// </summary>
    public long? Size { get; init; }

    /// <summary>
    /// The cutoff in hertz of a suspected upscale.
    /// </summary>
    public int? CutoffHz { get; init; }

    /// <summary>
    /// Why a track is below the target: <see cref="BelowTargetReason"/>.
    /// </summary>
    public BelowTargetReason? Reason { get; init; }

    /// <summary>
    /// The state of a fix.
    /// </summary>
    public HealthNote Note { get; init; }

    /// <summary>
    /// The names a fix gives (an untidy track) or gave (a track fixed automatically): «Пачка сигарет».
    /// </summary>
    public string? FixedTitle { get; init; }

    /// <summary>
    /// The artist a fix gives or gave, when it changes the artist.
    /// </summary>
    public string? FixedArtist { get; init; }

    /// <summary>
    /// The title the track had before an automatic fix.
    /// </summary>
    public string? BeforeTitle { get; init; }

    /// <summary>
    /// Why the names of a track are untidy.
    /// </summary>
    public Tags.TidyReason TidyReasons { get; init; }

    /// <summary>
    /// Why the cover of an album was replaced, when the row is a cover fixed automatically.
    /// </summary>
    public TidyCoverReason? CoverReason { get; init; }

    /// <summary>
    /// The merge of two copies, when the row is a song whose copy went to the trash by itself.
    /// </summary>
    public long? MergeId { get; init; }

    /// <summary>
    /// The change of an album, when the row is an album gathered from scattered tracks, or an offer to gather it.
    /// </summary>
    public long? ChangeId { get; init; }

    /// <summary>
    /// The tracks of the edition the library has.
    /// </summary>
    public int Matched { get; init; }

    /// <summary>
    /// The tracks of the edition.
    /// </summary>
    public int Total { get; init; }

    /// <summary>
    /// The editions the owner can choose, as they are stored: a text, so that rows are compared by what they show.
    /// </summary>
    public string? Candidates { get; init; }

    /// <summary>
    /// Reads the editions the owner can choose.
    /// </summary>
    /// <returns>
    /// The editions, the likeliest first.
    /// </returns>
    public IReadOnlyList<AlbumEdition> Editions() =>
        Candidates is null ? [] : System.Text.Json.JsonSerializer.Deserialize(Candidates, AlbumEditionJson.Default.ListAlbumEdition) ?? [];
}

/// <summary>
/// Why a track is in «Ниже цели качества».
/// </summary>
public enum BelowTargetReason
{
    /// <summary>
    /// «AAC 128, ниже цели».
    /// </summary>
    Bitrate,

    /// <summary>
    /// «перекодировано из lossy»: a better copy confirmed the transcode.
    /// </summary>
    Transcode,

    /// <summary>
    /// «звук из клипа»: the linked album track is known.
    /// </summary>
    Clip,
}

/// <summary>
/// One copy of a group of possible duplicates.
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="FileId">
/// Its primary file.
/// </param>
/// <param name="Title">
/// The title.
/// </param>
/// <param name="Artist">
/// The artist.
/// </param>
/// <param name="Album">
/// The album.
/// </param>
/// <param name="Codec">
/// The codec name stored in the library.
/// </param>
/// <param name="BitrateKbps">
/// The bitrate.
/// </param>
/// <param name="Source">
/// Where the file came from (<c>provenance.source</c>).
/// </param>
/// <param name="Path">
/// The path.
/// </param>
public sealed record DuplicateCopy(long TrackId, long FileId, string Title, string Artist, string Album, string Codec, int? BitrateKbps,
    string Source, string Path)
{
    /// <summary>
    /// The SHA-256 of the file.
    /// </summary>
    public string? Sha256 { get; init; }

    // As much as the key of a pair needs.
    internal static DuplicateCopy OfFile(long track, long file, string title, string? sha256) => new(track, file, title, "", "", "", null, "", "") { Sha256 = sha256 };
}

/// <summary>
/// Two copies that are one song beyond doubt, and which of them stays.
/// </summary>
/// <param name="Kept">
/// The copy that stays.
/// </param>
/// <param name="Dropped">
/// The copy that goes to the trash.
/// </param>
internal sealed record SureCopy(DuplicateCopy Kept, DuplicateCopy Dropped);

/// <summary>
/// What a comparison of the library with itself finds.
/// </summary>
/// <param name="Groups">
/// The groups of possible copies, each with its best copy first.
/// </param>
/// <param name="Sure">
/// The pairs in them that may be merged without the owner; every track is in one pair at most.
/// </param>
internal sealed record DuplicateReport(IReadOnlyList<DuplicateGroup> Groups, IReadOnlyList<SureCopy> Sure);

/// <summary>
/// A group «Возможно, это одно и то же».
/// </summary>
/// <param name="Copies">
/// The copies, the best quality first.
/// </param>
public sealed record DuplicateGroup(IReadOnlyList<DuplicateCopy> Copies)
{
    /// <summary>
    /// Whether the owner is asked about it: a song on its album and on a collection of the best is listed, and is no copy that is too much.
    /// </summary>
    public bool IsQuestion { get; init; } = true;
}
