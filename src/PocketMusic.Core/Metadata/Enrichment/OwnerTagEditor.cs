using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Text;
using SkiaSharp;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The fields of «Изменить теги» as the library has them. A field that is <see langword="null"/> or empty has no value.
/// </summary>
/// <param name="Title">
/// «Название».
/// </param>
/// <param name="Artist">
/// «Исполнитель».
/// </param>
/// <param name="Album">
/// «Альбом».
/// </param>
/// <param name="AlbumArtist">
/// «Исполнитель альбома».
/// </param>
/// <param name="Year">
/// «Год».
/// </param>
/// <param name="TrackNumber">
/// «Номер трека».
/// </param>
/// <param name="DiscNumber">
/// «Номер диска».
/// </param>
/// <param name="Genre">
/// «Жанр».
/// </param>
public sealed record OwnerTags(string? Title, string? Artist, string? Album, string? AlbumArtist, int? Year, int? TrackNumber, int? DiscNumber, string? Genre);

/// <summary>
/// The tags of a track for the editor, and whether its file can take them.
/// </summary>
/// <param name="Tags">
/// The current values.
/// </param>
/// <param name="Writable">
/// <see langword="false"/> for a container whose tags are kept only in the library («Теги этого формата хранятся только в библиотеке»).
/// </param>
/// <param name="FileMissing">
/// Whether the file of the track is gone.
/// </param>
public sealed record OwnerTagForm(OwnerTags Tags, bool Writable, bool FileMissing);

/// <summary>
/// How saving the owner's tags ended.
/// </summary>
public enum OwnerTagResult
{
    /// <summary>
    /// The library has the tags and the file has them or gets them after the track changes.
    /// </summary>
    Saved,

    /// <summary>
    /// The container cannot be written: the tags are in the library and its backup only.
    /// </summary>
    LibraryOnly,

    /// <summary>
    /// «Теги сохранены. Файл обновится, когда появится доступ».
    /// </summary>
    WaitingAccess,

    /// <summary>
    /// «Не удалось изменить теги: файл не найден»; the library did not change.
    /// </summary>
    FileMissing,

    /// <summary>
    /// «Нужна картинка JPEG или PNG»; nothing changed.
    /// </summary>
    NotAnImage,

    /// <summary>
    /// The file refused the write; its tags and the library are as before the edit.
    /// </summary>
    Failed,
}

/// <summary>
/// What became of one file of an edit («Подробнее» of «Изменено 11 из 12 · 1 не удалось»).
/// </summary>
/// <param name="TrackId">
/// The track.
/// </param>
/// <param name="Title">
/// Its title.
/// </param>
/// <param name="Result">
/// The outcome of its file.
/// </param>
public sealed record OwnerTagFileResult(long TrackId, string Title, OwnerTagResult Result)
{
    /// <summary>
    /// Whether the file took the edit (now or once it can be written).
    /// </summary>
    public bool Changed => Result is OwnerTagResult.Saved or OwnerTagResult.LibraryOnly or OwnerTagResult.WaitingAccess;
}

/// <summary>
/// The outcome of a save, with «Отменить» of the snackbar.
/// </summary>
/// <param name="Result">
/// How it ended (for an album: the worst outcome of its files).
/// </param>
/// <param name="Changed">
/// Files that took the change.
/// </param>
/// <param name="Failed">
/// Files that did not («Изменено 11 из 12 · 1 не удалось»).
/// </param>
/// <param name="Undo">
/// Restores the previous tags and the previous place of every changed file.
/// </param>
public sealed record OwnerTagOutcome(OwnerTagResult Result, int Changed, int Failed, LibraryUndo Undo)
{
    /// <summary>
    /// The outcome of every file of the edit.
    /// </summary>
    public IReadOnlyList<OwnerTagFileResult> Files { get; init; } = [];
}

/// <summary>
/// «Изменить теги» of a track and of an album: the values are saved in the library at once and
/// written into the files by the safe rewrite of the enrichment (a copy, a check, an atomic replacement, a new hash, the folder template),
/// which waits while the track plays. The operation for «Отменить» keeps the previous tags and the previous path and goes back the same way.
/// </summary>
public sealed partial class OwnerTagEditor(LibraryDbWriter writer, FileRewriter rewriter, TagReader reader, IPublishFileSystem files, IStorageAccess storage,
    string coverDirectory, TimeProvider time, ILogger<OwnerTagEditor> logger)
{
    /// <summary>
    /// The longest side of an embedded cover.
    /// </summary>
    public const int CoverSide = 1200;

    /// <summary>
    /// The JPEG quality of an embedded cover.
    /// </summary>
    public const int CoverQuality = 90;

    /// <summary>
    /// Reads the editor of a track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <returns>
    /// The form, or <see langword="null"/> for an unknown track.
    /// </returns>
    public Task<OwnerTagForm?> ReadAsync(long trackId) => writer.Database.ReadAsync(c =>
    {
        var row = c.Query(
            """
            SELECT coalesce(t.title_override, rec.title), ar.name, ar.kind, r.title, aa.name, substr(r.date, 1, 4), t.track_no, t.disc_no,
                (SELECT genre FROM track_genre WHERE track_id = t.id ORDER BY genre LIMIT 1), f.container, f.path, f.publish_state
            FROM track t JOIN recording rec ON rec.id = t.recording_id
            LEFT JOIN release r ON r.id = t.release_id
            LEFT JOIN artist aa ON aa.id = r.album_artist_id
            LEFT JOIN artist ar ON ar.id = (SELECT ra.artist_id FROM recording_credit ra WHERE ra.recording_id = rec.id AND ra.role = 'primary'
                ORDER BY ra.position LIMIT 1)
            LEFT JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
            LEFT JOIN file f ON f.id = tf.file_id
            WHERE t.id = @t
            """,
            r => new OwnerTagForm(
                new OwnerTags(r.GetString(0), r.GetStringOrNull(2) == "unknown" ? null : r.GetStringOrNull(1), r.GetStringOrNull(3),
                    r.GetStringOrNull(4), int.TryParse(r.GetStringOrNull(5), out var year) ? year : null, r.GetInt32OrNull(6), r.GetInt32OrNull(7),
                    r.GetStringOrNull(8)),
                r.GetStringOrNull(9) != "webm",
                r.IsDBNull(10) || r.GetString(11) == "missing"),
            ("@t", trackId));
        return row.Count == 0 ? null : row[0];
    });

    /// <summary>
    /// Finds the first active track of an album, whose values the album editor shows.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <returns>
    /// The track, or <see langword="null"/> for an empty album.
    /// </returns>
    public Task<long?> FirstTrackAsync(long releaseId) => writer.Database.ReadAsync(c => c.Scalar<long?>(
        "SELECT id FROM track WHERE release_id = @r AND state = 'active' ORDER BY disc_no, track_no, id LIMIT 1", ("@r", releaseId)));

    /// <summary>
    /// Saves the owner's tags of one track.
    /// </summary>
    /// <param name="trackId">
    /// The track.
    /// </param>
    /// <param name="edited">
    /// The values after the edit.
    /// </param>
    /// <param name="original">
    /// The values the editor opened with; only the fields that differ are written, and an emptied field is removed.
    /// </param>
    /// <returns>
    /// The outcome.
    /// </returns>
    public Task<OwnerTagOutcome> SaveTrackAsync(long trackId, OwnerTags edited, OwnerTags original) => SaveTrackAsync(trackId, edited, original, null);

    internal async Task<OwnerTagOutcome> SaveTrackAsync(long trackId, OwnerTags edited, OwnerTags original, FileRewriter.EditWatch? watch)
    {
        await CleanCoversAsync().ConfigureAwait(false);
        var edit = Difference(edited, original);
        var file = (await TracksAsync("t.id = @id", trackId).ConfigureAwait(false)).SingleOrDefault() ?? new TrackFile(trackId, string.Empty, null, null, true);
        var (result, undo) = await ApplyAsync(file, edit, watch).ConfigureAwait(false);
        return Outcome([(file, result, undo)]);
    }

    /// <summary>
    /// Saves the common fields of an album («Альбом», «Исполнитель альбома», «Год», «Жанр», «Обложка») into every track of it as one
    /// operation with one undo. Every track counts: a track without its file is a failed file of the edit.
    /// </summary>
    /// <param name="releaseId">
    /// The album.
    /// </param>
    /// <param name="edited">
    /// The values after the edit; <see cref="OwnerTags.Title"/>, the artist and the numbers are not album fields and are ignored.
    /// </param>
    /// <param name="original">
    /// The values the editor opened with.
    /// </param>
    /// <param name="cover">
    /// The cover prepared by <see cref="PrepareCover"/>, or <see langword="null"/> to keep the cover.
    /// </param>
    /// <returns>
    /// The outcome; <see cref="OwnerTagOutcome.Failed"/> counts the files that could not be changed and <see cref="OwnerTagOutcome.Files"/>
    /// tells which.
    /// </returns>
    public async Task<OwnerTagOutcome> SaveAlbumAsync(long releaseId, OwnerTags edited, OwnerTags original, byte[]? cover = null)
    {
        await CleanCoversAsync().ConfigureAwait(false);
        var album = new OwnerTags(null, null, edited.Album, edited.AlbumArtist, edited.Year, null, null, edited.Genre);
        var before = new OwnerTags(null, null, original.Album, original.AlbumArtist, original.Year, null, null, original.Genre);
        var edit = Difference(album, before);
        if (cover is not null)
        {
            if (ImageProbe.TryRead(cover) is not { Mime: "image/jpeg" } probe || Math.Max(probe.Width, probe.Height) > CoverSide)
            {
                return new OwnerTagOutcome(OwnerTagResult.NotAnImage, 0, 0, Nothing());
            }

            var path = SaveFile(cover, "jpg");
            edit = edit with { CoverPath = path, CoverSha256 = Convert.ToHexStringLower(SHA256.HashData(cover)) };
        }

        var tracks = await TracksAsync("t.release_id = @id AND t.state = 'active'", releaseId).ConfigureAwait(false);
        var results = new List<(TrackFile File, OwnerTagResult Result, Func<Task>? Undo)>();
        foreach (var track in tracks)
        {
            var (result, undo) = await ApplyAsync(track, edit).ConfigureAwait(false);
            results.Add((track, result, undo));
        }

        return Outcome(results);
    }

    /// <summary>
    /// Turns a picture into the embedded cover: JPEG or PNG only, decoded no larger than needed, at most <see cref="CoverSide"/> px on its
    /// longer side, JPEG quality <see cref="CoverQuality"/>. Run it off the UI thread.
    /// </summary>
    /// <param name="image">
    /// The bytes of the file the owner chose, as the file has them.
    /// </param>
    /// <returns>
    /// The JPEG, or <see langword="null"/> when the bytes are not a JPEG or PNG picture.
    /// </returns>
    public static byte[]? PrepareCover(byte[] image)
    {
        if (image.Length > MaxPictureBytes || ImageProbe.TryRead(image) is not { Mime: "image/jpeg" or "image/png" })
        {
            return null;
        }

        using var data = SKData.CreateCopy(image);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png)
            || (long)codec.Info.Width * codec.Info.Height > MaxPicturePixels)
        {
            return null;
        }

        var scale = Math.Min(1f, CoverSide / (float)Math.Max(codec.Info.Width, codec.Info.Height));
        var scaled = codec.GetScaledDimensions(scale);
        using var decoded = new SKBitmap(new SKImageInfo(scaled.Width, scaled.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (codec.GetPixels(decoded.Info, decoded.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            return null;
        }

        var side = Math.Max(decoded.Width, decoded.Height);
        using var sized = side > CoverSide
            ? decoded.Resize(new SKImageInfo(Math.Max(1, decoded.Width * CoverSide / side), Math.Max(1, decoded.Height * CoverSide / side)),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            : decoded.Copy();
        using var upright = Upright(sized, codec.EncodedOrigin);
        using var encoded = upright.Encode(SKEncodedImageFormat.Jpeg, CoverQuality);
        return encoded.ToArray();
    }

    // A phone stores a photo the way its sensor took it, with a note of how to turn it, and the note does not get into the new picture.
    private static SKBitmap Upright(SKBitmap picture, SKEncodedOrigin origin)
    {
        var (w, h) = (picture.Width, picture.Height);
        SKMatrix? turn = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => null,
        };
        if (turn is not { } matrix)
        {
            return picture.Copy();
        }

        var swapped = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var turned = new SKBitmap(new SKImageInfo(swapped ? h : w, swapped ? w : h, picture.ColorType, picture.AlphaType));
        using var canvas = new SKCanvas(turned);
        canvas.SetMatrix(matrix);
        canvas.DrawBitmap(picture, 0, 0);
        return turned;
    }

    /// <summary>
    /// The largest picture file the editor takes.
    /// </summary>
    public const int MaxPictureBytes = 30 * 1024 * 1024;

    private const long MaxPicturePixels = 100_000_000;

    private sealed record TrackFile(long TrackId, string Title, long? FileId, string? Path, bool Missing);

    private Task<List<TrackFile>> TracksAsync(string condition, long id) => writer.Database.ReadAsync(c => c.Query(
        $"""
        SELECT t.id, coalesce(t.title_override, rec.title), f.id, f.path, f.publish_state = 'missing'
        FROM track t JOIN recording rec ON rec.id = t.recording_id
        LEFT JOIN track_file tf ON tf.track_id = t.id AND tf.is_primary = 1
        LEFT JOIN file f ON f.id = tf.file_id
        WHERE {condition}
        ORDER BY t.disc_no, t.track_no, t.id
        """,
        r => new TrackFile(r.GetInt64(0), r.GetString(1), r.GetInt64OrNull(2), r.GetStringOrNull(3), !r.IsDBNull(4) && r.GetBoolean(4)),
        ("@id", id)));

    private OwnerTagOutcome Outcome(IReadOnlyList<(TrackFile File, OwnerTagResult Result, Func<Task>? Undo)> results)
    {
        var files = results.Select(r => new OwnerTagFileResult(r.File.TrackId, r.File.Title, r.Result)).ToList();
        var changed = files.Count(f => f.Changed);
        var failed = files.Count - changed;
        var worst = files.Where(f => f.Changed).Select(f => f.Result).DefaultIfEmpty(OwnerTagResult.Saved).Max();
        var result = changed == 0 ? files.Select(f => f.Result).FirstOrDefault(OwnerTagResult.FileMissing) : worst;
        var undos = results.Where(r => r.Undo is not null).Select(r => r.Undo!).ToList();
        return new OwnerTagOutcome(result, changed, failed, new LibraryUndo(async () =>
        {
            var left = 0;
            foreach (var undo in undos)
            {
                // A file that cannot be put back now does not keep the others from it.
                left += await TryAsync(undo).ConfigureAwait(false) ? 0 : 1;
            }

            if (left > 0)
            {
                throw new IOException($"{left} of {undos.Count} files keep the tags of the edit.");
            }
        }))
        {
            Files = files,
        };
    }

    private async Task<(OwnerTagResult Result, Func<Task>? Undo)> ApplyAsync(TrackFile track, TagEdit edit, FileRewriter.EditWatch? watch = null)
    {
        if (track.FileId is not { } fileId || track.Path is null || track.Missing)
        {
            return (OwnerTagResult.FileMissing, null);
        }

        FileRewriter.OwnerPlan plan;
        try
        {
            edit = await WithoutFormerIdentityAsync(fileId, edit).ConfigureAwait(false);
            plan = await rewriter.PlanOwnerEditAsync(fileId, edit, default, storage.HasCollectionAccess && storage.IsMounted ? SaveCover : null, watch).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            logger.LogWarning("{Code} The owner's tags of a file could not be saved ({ErrorType}).", "MD-001", exception.GetType().Name);
            return (OwnerTagResult.Failed, null);
        }

        if (plan.Result == FileRewriter.ApplyResult.Superseded || plan is not { Before: { } before, Path: { } path })
        {
            return (OwnerTagResult.FileMissing, null);
        }

        var previous = Previous(edit, before, path, plan.Cover);

        // It fails only while the library still has the edit. Once the library has the former tags, their write waits like any other.
        async Task Restore()
        {
            if (!await rewriter.WithdrawOwnerEditAsync(fileId, plan).ConfigureAwait(false)
                && (await rewriter.PlanOwnerEditAsync(fileId, previous, default).ConfigureAwait(false)).Result == FileRewriter.ApplyResult.Superseded)
            {
                throw new FileNotFoundException("The file of an edit is gone.");
            }

            await WriteAsync(fileId).ConfigureAwait(false);
        }

        switch (plan.Result)
        {
            case FileRewriter.ApplyResult.CatalogueOnly:
                return (OwnerTagResult.LibraryOnly, Restore);
            case FileRewriter.ApplyResult.Waiting:
                return (OwnerTagResult.WaitingAccess, Restore);
        }

        var written = await WriteAsync(fileId).ConfigureAwait(false);
        if (written == RewriteResult.Unwritable)
        {
            return (OwnerTagResult.LibraryOnly, Restore);
        }

        if (written == RewriteResult.Deferred && await WriteFailedAsync(fileId).ConfigureAwait(false))
        {
            // The file refused the write: the library goes back to what the file has, and the file does not count as changed.
            return await TryAsync(Restore).ConfigureAwait(false) ? (OwnerTagResult.Failed, null) : (OwnerTagResult.Saved, Restore);
        }

        return (OwnerTagResult.Saved, Restore);
    }

    // The library has the tags and the write is queued: what cannot be written now is tried again with the other waiting files.
    private async Task<RewriteResult?> WriteAsync(long fileId)
    {
        try
        {
            return await rewriter.RunAsync(fileId, default).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            logger.LogWarning($"MD-001 The owner's tags could not be written now ({exception.GetType().Name}).");
            return null;
        }
    }

    private async Task<bool> TryAsync(Func<Task> restore)
    {
        try
        {
            await restore().ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            logger.LogWarning($"MD-001 The former tags of a file could not be put back ({exception.GetType().Name}).");
            return false;
        }
    }

    // Another name is another artist, and the MBID of the one before would join the two. It stays when the new name is a spelling of the same artist.
    private Task<TagEdit> WithoutFormerIdentityAsync(long fileId, TagEdit edit) => writer.Database.ReadAsync(c =>
    {
        var clear = new List<string>(edit.Clear ?? []);
        void Check(string? name, bool replaced, string written, string field)
        {
            if (!replaced)
            {
                return;
            }

            var norm = NameNormalizer.Normalize(name);
            var artist = c.Query(written, r => (Id: r.GetInt64(0), Norm: r.GetString(1)), ("@f", fileId)).FirstOrDefault();
            var same = norm.Length > 0 && artist.Norm is not null && (TranslitKey.Compute(norm) == TranslitKey.Compute(artist.Norm) || c.Scalar<long>(
                """
                SELECT EXISTS (SELECT 1 FROM artist_spelling WHERE artist_id = @id AND name_norm = @n)
                    OR EXISTS (SELECT 1 FROM artist_alias al JOIN artist a ON a.mbid = al.mbid WHERE a.id = @id AND al.name_norm = @n)
                """, ("@id", artist.Id), ("@n", norm)) != 0);
            if (!same)
            {
                clear.Add(field);
            }
        }

        Check(edit.Artist, edit.ReplacesArtist,
            """
            SELECT a.id, a.name_norm FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN recording_credit ra ON ra.recording_id = t.recording_id
            JOIN artist a ON a.id = ra.artist_id WHERE tf.file_id = @f AND ra.position = 0 LIMIT 1
            """, TagEdit.ArtistIdentity);
        Check(edit.AlbumArtist, edit.ReplacesAlbumArtist,
            """
            SELECT a.id, a.name_norm FROM track_file tf JOIN track t ON t.id = tf.track_id JOIN release r ON r.id = t.release_id
            JOIN artist a ON a.id = r.album_artist_id WHERE tf.file_id = @f LIMIT 1
            """, TagEdit.AlbumArtistIdentity);
        return clear.Count == (edit.Clear?.Count ?? 0) ? edit : edit with { Clear = clear };
    });

    private Task<bool> WriteFailedAsync(long fileId) => writer.Database.ReadAsync(c =>
        c.Scalar<long>("SELECT coalesce(max(write_failures), 0) FROM enrichment_item WHERE file_id = @f", ("@f", fileId)) > 0);

    /// <summary>
    /// The front cover of a file, saved for the undo of a new one. Not known when the file cannot be read.
    /// </summary>
    private TagEdit? SaveCover(string path, TagSnapshot tags)
    {
        try
        {
            var sniff = reader.Sniff(path);
            if (!TagWriter.CanWrite(sniff.Container))
            {
                return null;
            }

            using var stream = files.OpenRead(path);
            var cover = FrontCover.Keep(stream, sniff, (picture, type) => SaveFile(picture, type + ".pic"));
            return new TagEdit { FormerCover = cover, RemoveCover = cover is null, CoverSha256 = tags.Artwork?.Sha256 };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogInformation("The previous cover of a file could not be kept for undo ({ErrorType}).", exception.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// The edit that puts back what the library had before <paramref name="edit"/>: every changed field with all its values, the cover
    /// and the place of the file.
    /// </summary>
    internal static TagEdit Previous(TagEdit edit, TagSnapshot before, string path, TagEdit? cover = null)
    {
        var clear = new List<string>();
        void ClearIf(bool changed, bool empty, string field)
        {
            if (changed && empty)
            {
                clear.Add(field);
            }
        }

        bool Changes(string field) => edit.Clear?.Contains(field) == true;
        var artist = edit.Artist is not null || edit.Artists is not null || Changes("artist");
        var genre = edit.Genre is not null || edit.Genres is not null || Changes("genre");
        ClearIf(edit.Title is not null || Changes("title"), before.Title is null, "title");
        ClearIf(artist, before.Artists.Count == 0, "artist");
        ClearIf(edit.Album is not null || Changes("album"), before.Album is null, "album");
        ClearIf(edit.AlbumArtist is not null || Changes("albumArtist"), before.AlbumArtist is null, "albumArtist");
        ClearIf(edit.Date is not null || Changes("date"), before.Date is null && before.Year is null, "date");
        ClearIf(edit.TrackNumber is not null || Changes("track"), before.TrackNumber is null, "track");
        ClearIf(edit.DiscNumber is not null || Changes("disc"), before.DiscNumber is null, "disc");
        ClearIf(genre, before.Genres.Count == 0, "genre");
        ClearIf(edit.Comment is not null || Changes("comment"), before.Comment is null, "comment");
        var forgotten = Changes(TagEdit.ArtistIdentity);
        var albumForgotten = Changes(TagEdit.AlbumArtistIdentity);
        return new TagEdit
        {
            ArtistMbid = forgotten ? before.ArtistMbid : null,
            AlbumArtistMbid = albumForgotten ? before.AlbumArtistMbid : null,
            CreditedArtists = artist && before.CreditedArtists.Count > 0 ? before.CreditedArtists : null,
            CreditedAlbumArtists = edit.ReplacesAlbumArtist && before.CreditedAlbumArtists.Count > 0 ? before.CreditedAlbumArtists : null,
            Clear = clear.Count == 0 ? null : clear,
            Title = edit.Title is not null || Changes("title") ? before.Title : null,
            Artists = artist && before.Artists.Count > 0 ? before.Artists : null,
            Album = edit.Album is not null || Changes("album") ? before.Album : null,
            AlbumArtist = edit.AlbumArtist is not null || Changes("albumArtist") ? before.AlbumArtist : null,
            Date = edit.Date is not null || Changes("date") ? before.Date ?? before.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            TrackNumber = edit.TrackNumber is not null || Changes("track") ? before.TrackNumber : null,
            DiscNumber = edit.DiscNumber is not null || Changes("disc") ? before.DiscNumber : null,
            Genres = genre && before.Genres.Count > 0 ? before.Genres : null,
            Comment = edit.Comment is not null || Changes("comment") ? before.Comment : null,
            CoverPath = cover?.CoverPath,
            Pictures = cover?.Pictures,
            FormerCover = cover?.FormerCover,
            RemoveCover = cover?.RemoveCover == true,
            CoverSha256 = cover?.CoverSha256,
            TargetPath = path,
        };
    }

    [GeneratedRegex(@"[0-9a-f]{64}\.[A-Za-z0-9.]+")]
    private static partial Regex PictureName();

    private string SaveFile(byte[] bytes, string suffix)
    {
        Directory.CreateDirectory(coverDirectory);
        var path = Path.Combine(coverDirectory, Convert.ToHexStringLower(SHA256.HashData(bytes)) + "." + suffix);
        SavedPictures.Store(path, bytes, time.GetUtcNow().UtcDateTime);
        return path;
    }

    /// <summary>
    /// Removes the saved pictures no write needs any more: older than <see cref="CoverKeep"/> (beyond the undo window) and named by no
    /// waiting write.
    /// </summary>
    private async Task CleanCoversAsync()
    {
        try
        {
            var limit = (time.GetUtcNow() - CoverKeep).UtcDateTime;
            var old = Directory.Exists(coverDirectory)
                ? Directory.EnumerateFiles(coverDirectory).Where(path => File.GetLastWriteTimeUtc(path) < limit).ToList() : [];
            if (old.Count == 0)
            {
                return;
            }

            // The names are looked for in the text, so that a damaged edit keeps its pictures too.
            var needed = (await writer.Database.ReadAsync(c => c.Query(
                    "SELECT write_tags FROM enrichment_item WHERE write_tags IS NOT NULL UNION ALL SELECT edit_tags FROM owner_edit WHERE edit_tags IS NOT NULL",
                    r => r.GetString(0))).ConfigureAwait(false))
                .SelectMany(tags => PictureName().Matches(tags)).Select(name => name.Value).ToHashSet(StringComparer.Ordinal);
            foreach (var path in old.Where(path => !needed.Contains(Path.GetFileName(path))))
            {
                SavedPictures.DeleteOld(path, limit);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "Saved pictures could not be cleaned.");
        }
    }

    /// <summary>
    /// How long a saved picture stays for an undo.
    /// </summary>
    public static readonly TimeSpan CoverKeep = TimeSpan.FromHours(1);

    private static TagEdit Difference(OwnerTags edited, OwnerTags original)
    {
        var clear = new List<string>();
        string? Text(string? now, string? before, string field)
        {
            var value = now?.Trim() ?? string.Empty;
            if (string.Equals(value, before?.Trim() ?? string.Empty, StringComparison.Ordinal))
            {
                return null;
            }

            if (value.Length == 0)
            {
                clear.Add(field);
                return null;
            }

            return value;
        }

        int? Number(int? now, int? before, string field)
        {
            if (now == before)
            {
                return null;
            }

            if (now is null)
            {
                clear.Add(field);
            }

            return now;
        }

        var edit = new TagEdit
        {
            Title = Text(edited.Title, original.Title, "title"),
            Artist = Text(edited.Artist, original.Artist, "artist"),
            Album = Text(edited.Album, original.Album, "album"),
            AlbumArtist = Text(edited.AlbumArtist, original.AlbumArtist, "albumArtist"),
            Date = Number(edited.Year, original.Year, "date") is { } year ? year.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) : null,
            TrackNumber = Number(edited.TrackNumber, original.TrackNumber, "track"),
            DiscNumber = Number(edited.DiscNumber, original.DiscNumber, "disc"),
            Genre = Text(edited.Genre, original.Genre, "genre"),
        };
        return clear.Count == 0 ? edit : edit with { Clear = clear };
    }

    private static LibraryUndo Nothing() => new(() => Task.CompletedTask);
}
