using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The changes of a whole album: every file gets its checked copy first, then the library switches to all of them in one transaction, and only then
/// the old files go. Before the switch a restart takes the copies away; after it a restart finishes the change. Nothing begins while one of the tracks
/// plays or a peer receives one of the files, so a peer never sees an album half in its old folder and half in the new one.
/// </summary>
public sealed partial class FileRewriter
{
    /// <summary>
    /// The crash point after the journal names the copy of a file of an album, before the copy exists in the collection.
    /// </summary>
    public const string CrashAlbumPlanned = "album.planned";

    /// <summary>
    /// The crash point after every copy of an album is finished and checked.
    /// </summary>
    public const string CrashAlbumStaged = "album.staged";

    /// <summary>
    /// The crash point after the first copy took its new place.
    /// </summary>
    public const string CrashAlbumInstalled = "album.installed";

    /// <summary>
    /// The crash point before the library switches to the new files.
    /// </summary>
    public const string CrashAlbumReady = "album.ready";

    /// <summary>
    /// The crash point after the library switched to the new files.
    /// </summary>
    public const string CrashAlbumSwitched = "album.switched";

    /// <summary>
    /// The crash point after the first old file was removed.
    /// </summary>
    public const string CrashAlbumRemoved = "album.removed";

    /// <summary>
    /// Crash point: every new file was read in its place, no original has gone to the previous copies yet.
    /// </summary>
    public const string CrashAlbumVerified = "album.verified";

    private const string AlbumPartSuffix = ".pocketmusic.album";
    private const long SpaceReserve = 64L * 1024 * 1024;

    private sealed record AlbumJob(long Id, string Kind, string State, bool Automatic, long? UndoOf, int Attempts);

    private sealed record AlbumFile(long FileId, long? TrackId, long? ReleaseId, string Edit, string Old, string New, string? Source, string? OldSha, string? NewSha,
        string? Part, string Path, bool Published, string? Sha, string? Problem, string? Aside)
    {
        public TagEdit Tags => JsonSerializer.Deserialize(Edit, TagEditJson.Default.TagEdit) ?? new TagEdit();
    }

    private sealed record StagedFile(AlbumFile File, IndexRequest Request, FileStamp Before, string OldSha, string NewSha, string Part);

    private sealed record CopiedFile(string Part, SniffResult Sniff, TagSnapshot Before, TagSnapshot After, FileStamp Seen, string OldSha, string NewSha);

    // The contents of files by their hashes, computed again only when a file changed.
    private sealed class KnownFiles(IPublishFileSystem files)
    {
        private readonly Dictionary<string, (FileStamp Stamp, string Sha)> _known = new(StringComparer.Ordinal);

        public bool Is(string? path, string? sha)
        {
            if (path is null || sha is null || files.GetStamp(path) is not { } stamp)
            {
                return false;
            }

            if (!_known.TryGetValue(path, out var known) || known.Stamp != stamp)
            {
                _known[path] = known = (stamp, files.ComputeSha256(path));
            }

            return known.Sha == sha;
        }

        public void Forget() => _known.Clear();
    }

    private sealed class AlbumCancelledException(string problem) : Exception(problem);

    private sealed class AlbumBusyException(string problem) : Exception(problem);

    /// <summary>
    /// The places of the files of an album by the folder template, each its own also where names differ only by case, by the form of a letter or were cut.
    /// </summary>
    /// <param name="files">
    /// The files with their tags after the change, the best copy of a track first.
    /// </param>
    /// <param name="suffix">
    /// What tells the folder from the one of another edition of the same name, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The new path of each file; a file outside the folder of the library keeps its path.
    /// </returns>
    internal IReadOnlyDictionary<long, string> AlbumTargets(IReadOnlyList<(long FileId, string Path, TagSnapshot After)> files, string? suffix = null)
    {
        var root = _storage.LibraryRoot;
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var targets = new Dictionary<long, string>();
        foreach (var (fileId, path, after) in files)
        {
            var target = path;
            if (CollectionPaths.IsInLibrary(path, root, checkLinks: false))
            {
                var relative = LibraryLayout.GetRelativePath(LayoutFor(path, after));
                if (suffix is not null)
                {
                    var folder = Path.GetDirectoryName(relative)!;
                    relative = Path.Combine(Path.GetDirectoryName(folder)!, LibraryLayout.SanitizeComponent(Path.GetFileName(folder), suffix), Path.GetFileName(relative));
                }

                target = LibraryLayout.NextFreePath(WithStorageCase(Path.Combine(root, relative), root), candidate => taken.Contains(PathKey(candidate)));
            }

            taken.Add(PathKey(target));
            targets[fileId] = target;
        }

        return targets;
    }

    /// <summary>
    /// Keeps a picture for a change of an album.
    /// </summary>
    /// <param name="picture">
    /// Its bytes.
    /// </param>
    /// <returns>
    /// The path and the SHA-256 for <see cref="TagEdit.CoverPath"/> and <see cref="TagEdit.CoverSha256"/>, or <see langword="null"/> where no pictures are kept.
    /// </returns>
    internal (string Path, string Sha256)? KeepPicture(byte[] picture) => _pictures?.Save(picture);

    /// <summary>
    /// Deletes the kept pictures no change needs any more.
    /// </summary>
    /// <returns>
    /// A task that completes when they are gone.
    /// </returns>
    internal async Task CleanPicturesAsync()
    {
        if (_pictures is null)
        {
            return;
        }

        try
        {
            await _writer.Database.ReadAsync(c =>
            {
                _pictures.Clean(c);
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Kept pictures could not be cleaned.");
        }
    }

    // One file on storage that ignores letter case and may write a letter with its mark as one sign or as two.
    internal static string PathKey(string path) => path.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    /// <summary>
    /// Carries out a planned change of an album: all its files or none.
    /// </summary>
    /// <param name="changeId">
    /// The change.
    /// </param>
    /// <param name="mayGoOn">
    /// Asked between the copies: whether the work may still go on (the app is off the screen, no music plays).
    /// </param>
    /// <param name="token">
    /// Gives up before the files are touched.
    /// </param>
    /// <returns>
    /// How the try ended.
    /// </returns>
    internal async Task<AlbumRun> RunAlbumAsync(long changeId, Func<bool>? mayGoOn, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!StorageReady)
            {
                return AlbumRun.Busy;
            }

            var (job, files) = await LoadAlbumAsync(changeId, token).ConfigureAwait(false);
            if (job?.State == "switched")
            {
                return await _scanGate.RunAsync(() => FinishHeldAsync(job, files), token).ConfigureAwait(false) ? AlbumRun.Done : AlbumRun.Busy;
            }

            if (job is { State: "installing" } || job is { State: "planned" } && files.Any(f => f.Part is not null))
            {
                // An earlier try could not take all its copies away.
                await _scanGate.RunAsync(async () =>
                {
                    await RollBackAlbumAsync(job.Id).ConfigureAwait(false);
                    return true;
                }, token).ConfigureAwait(false);
                (job, files) = await LoadAlbumAsync(changeId, token).ConfigureAwait(false);
            }

            if (job is not { State: "planned" } || files.Count == 0)
            {
                return AlbumRun.Cancelled;
            }

            if (files.Any(IsHeld))
            {
                return AlbumRun.Busy;
            }

            var staged = new List<StagedFile>();
            try
            {
                await CheckAlbumAsync(job, files, copied: false, token).ConfigureAwait(false);
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    if (mayGoOn?.Invoke() == false)
                    {
                        await RollBackAlbumAsync(job.Id).ConfigureAwait(false);
                        return AlbumRun.Busy;
                    }

                    staged.Add(await StageAsync(job, file, token).ConfigureAwait(false));
                }

                _crash.Reach(CrashAlbumStaged);
            }
            catch (Exception exception) when (exception is OperationCanceledException or AlbumBusyException or AlbumCancelledException or TagsNotWritableException
                or IOException or UnauthorizedAccessException)
            {
                return await GiveUpAsync(job, exception).ConfigureAwait(false);
            }

            return await _scanGate.RunAsync(() => CommitAlbumAsync(job, files, staged, mayGoOn), token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Before the switch nothing of the album was changed: its copies go, and the change waits, is tried again or ends.
    private async Task<AlbumRun> GiveUpAsync(AlbumJob job, Exception exception)
    {
        try
        {
            await RollBackAlbumAsync(job.Id).ConfigureAwait(false);
        }
        catch (Exception left) when (left is IOException or UnauthorizedAccessException)
        {
            // The journal still names what is left; the next try and the next start take it away.
            _logger.LogInformation($"The copies of an album could not be removed yet ({left.GetType().Name}).");
            return await AlbumWaitsAsync(job.Id, "copies").ConfigureAwait(false);
        }

        switch (exception)
        {
            case OperationCanceledException:
                ExceptionDispatchInfo.Capture(exception).Throw();
                return AlbumRun.Busy;
            case AlbumBusyException:
                return await AlbumWaitsAsync(job.Id, exception.Message).ConfigureAwait(false);
            case AlbumCancelledException:
                await CancelAlbumAsync(job.Id, exception.Message).ConfigureAwait(false);
                return AlbumRun.Cancelled;
            case DocumentNameRejectedException or TagsNotWritableException:
                await CancelAlbumAsync(job.Id, "unwritable").ConfigureAwait(false);
                return AlbumRun.Cancelled;
            default:
                return await AlbumFailedAsync(job, exception).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Settles the changes a killed process left half done: before the switch the copies go and the change waits for its next turn, after it the change is finished.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when none is left half done.
    /// </returns>
    internal async Task<bool> RecoverAlbumsAsync(CancellationToken token)
    {
        var settled = true;
        foreach (var id in await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT id FROM album_change WHERE state IN ('installing', 'switched')
                OR state = 'planned' AND EXISTS (SELECT 1 FROM album_change_member m WHERE m.change_id = album_change.id AND m.part_path IS NOT NULL)
            ORDER BY id
            """, r => r.GetInt64(0)), token).ConfigureAwait(false))
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var (job, files) = await LoadAlbumAsync(id, token).ConfigureAwait(false);
                if (job is null)
                {
                    continue;
                }

                settled &= await _scanGate.RunAsync(async () =>
                {
                    try
                    {
                        if (job.State == "switched")
                        {
                            return await FinishHeldAsync(job, files).ConfigureAwait(false);
                        }

                        await RollBackAlbumAsync(job.Id).ConfigureAwait(false);
                        return true;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning($"MD-001 A change of album files could not be settled ({exception.GetType().Name}).");
                        return false;
                    }
                }, token).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        return settled;
    }

    private bool IsHeld(AlbumFile file) => IsHeldByPlayer(file) || _uploads?.IsUploading(file.Old) == true;

    private bool IsHeldByPlayer(AlbumFile file) => file.TrackId is { } track && _playing.IsInUse(track) || _leases?.IsHeld(file.Old) == true;

    // A change of one import or one fix. What the owner decided about a file since ends it, also one the owner chose: that choice did not know of it.
    private static void CheckOwner(SqliteConnection c, AlbumJob job, IEnumerable<long> files)
    {
        if (job.UndoOf is null && files.Any(file => AlbumChangeRules.IsDecided(c, file)))
        {
            throw new AlbumCancelledException("owner");
        }
    }

    // The change was made for these files: what moved, went away or was decided by the owner since ends it.
    private async Task CheckAlbumAsync(AlbumJob job, IReadOnlyList<AlbumFile> files, bool copied, CancellationToken token)
    {
        var root = _storage.LibraryRoot;
        if (files.Any(f => !f.Published || f.TrackId is null || f.Path != f.Old || !_files.FileExists(f.Old) || !CollectionPaths.IsInLibrary(f.New, root, checkLinks: false)
            && f.New != f.Old))
        {
            throw new AlbumCancelledException("changed");
        }

        var waits = await _writer.Database.ReadAsync(c =>
        {
            CheckOwner(c, job, files.Select(f => f.FileId));
            return files.Any(f => Replacing(c, f.FileId)
                || c.Scalar<long>(
                    $"SELECT count(*) FROM enrichment_item e WHERE e.file_id = @f AND e.write_state IS NOT NULL AND NOT {AlbumChangeRules.NameWaits}", ("@f", f.FileId)) > 0);
        }, token).ConfigureAwait(false);
        if (waits)
        {
            throw new AlbumBusyException("waits");
        }

        foreach (var file in files.Where(f => f.New != f.Old && files.All(o => o.Old != f.New)))
        {
            // The places the files of this album leave are free for each other, whatever the case of the letters.
            var leaving = files.Where(o => o == file || PathKey(o.Old) != PathKey(o.New)).Select(o => o.FileId).ToList();
            if (await IsReservedAsync(file.New, leaving, token).ConfigureAwait(false) || _files.FileExists(file.New)
                && !files.Any(o => PathKey(o.Old) == PathKey(file.New) && IsSameDocument(o.Old, file.New)))
            {
                throw new AlbumBusyException("occupied");
            }
        }

        // Every file gets its copy in the collection, made from one in the private folder.
        var sizes = files.Select(f => _files.GetStamp(f.Old)?.Size ?? 0).ToList();
        if (!await HasRoomAsync(sizes.Sum(), token).ConfigureAwait(false))
        {
            // The originals go to the previous copies, and they are full: the album waits until some of them are purged.
            throw new AlbumBusyException(FileSwapService.PreviousFull);
        }

        sizes = files.Zip(sizes, (file, size) => size + PictureSize(file.Tags)).ToList();
        if (!copied && (_files.GetFreeSpace(root) < sizes.Sum() + sizes.Max() + SpaceReserve || _files.GetFreeSpace(_stage) < sizes.Max() + SpaceReserve))
        {
            throw new AlbumBusyException("space");
        }
    }

    private async Task<StagedFile> StageAsync(AlbumJob job, AlbumFile file, CancellationToken token)
    {
        var edit = file.Tags;
        if (file.Source is null)
        {
            // The bytes the change was decided for are not known, so nothing tells whether these are the ones.
            throw new AlbumCancelledException("changed");
        }

        var sniff = Sniff(file.Old);
        var before = ReadTags(file.Old, sniff);

        var writable = TagWriter.CanWrite(sniff.Container);
        // The names of a download that takes no tags are in the library only: what the change is taken back to comes from there.
        var known = writable ? null : await _writer.Database.ReadAsync(c => CatalogueTags.OnlyHere(c, file.FileId), token).ConfigureAwait(false);
        var undo = TidyUndo(edit, known?.ApplyTo(before) ?? before, file.Old);
        if (writable && (edit.CoverPath is not null || edit.SetsFormerCover) && job.UndoOf is null)
        {
            var cover = (_pictures ?? throw new IOException("The cover of a file could not be kept.")).SaveCoverOf(file.Old, sniff);
            undo = undo with { FormerCover = cover, RemoveCover = cover is null, CoverSha256 = before.Artwork?.Sha256 };
        }

        var copy = await CopyWithTagsAsync(job.Id, file, file.New, token).ConfigureAwait(false);
        var (part, oldSha, newSha, tags) = (copy.Part, copy.OldSha, copy.NewSha, copy.After);
        var written = _files.GetStamp(part) ?? throw new FileNotFoundException(null, part);
        var folder = await _writer.Database.ReadAsync(c => FolderArtworkOf(c, file.FileId), token).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("UPDATE album_change_member SET undo = @u WHERE change_id = @c AND file_id = @f",
            ("@u", job.UndoOf is null ? JsonSerializer.Serialize(undo, TagEditJson.Default.TagEdit) : null),
            ("@c", job.Id), ("@f", file.FileId)), CancellationToken.None).ConfigureAwait(false);
        var request = new IndexRequest(new FileFacts(file.New, written.Size, written.MtimeMs, sniff, folder), tags, newSha, Provenance.LocalScan,
            ReplacesFileId: file.FileId, KeepTrack: true);
        return new StagedFile(file, request, copy.Seen, oldSha, newSha, part);
    }

    // Both spellings lead to one file: storage that ignores the case of a letter, or the two ways to write a letter with its mark. Where both files are
    // listed they are two files, however alike their names look.
    internal bool IsSameDocument(string a, string b)
    {
        var storage = new CasePath(_files, _storage.LibraryRoot);
        return a == b || storage.ListedFile(a) is { } one && storage.ListedFile(b) is { } other && one == other;
    }

    /// <summary>
    /// Tells whether a file is on the disk, also one only the document provider of the owner's folder shows.
    /// </summary>
    /// <param name="path">
    /// The path.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when it is.
    /// </returns>
    internal bool Exists(string path) => _files.FileExists(path);

    /// <summary>
    /// The bytes a decision about a file is made from. Asked before its tags are read: a file that changes later is then not the one the decision is for.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="path">
    /// Its path.
    /// </param>
    /// <param name="known">
    /// Its size and time as the library read it.
    /// </param>
    /// <param name="sha">
    /// The hash the library has for it.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The SHA-256, or <see langword="null"/> when the file on the disk is not the one the library read.
    /// </returns>
    internal async Task<string?> SourceAsync(long fileId, string path, FileStamp known, string? sha, CancellationToken token)
    {
        if (_files.GetStamp(path) != known)
        {
            return null;
        }

        if (sha is not null)
        {
            return sha;
        }

        return await ScannedBytes.NameAsync(_writer, _events, _files, _reader, _time, fileId, path, known, token).ConfigureAwait(false);
    }

    internal string HashOf(string path) => _files.ComputeSha256(path);

    // The finished copy of a file with its new tags, beside its place. Its name and its hash are in the journal before it exists, and it is created as a new
    // file: a cleanup knows it by its bytes.
    private async Task<CopiedFile> CopyWithTagsAsync(long changeId, AlbumFile file, string place, CancellationToken token)
    {
        var edit = file.Tags;
        var seen = _files.GetStamp(file.Old) ?? throw new AlbumCancelledException("changed");
        var sniff = Sniff(file.Old);
        var before = ReadTags(file.Old, sniff);

        var oldSha = _files.ComputeSha256(file.Old);
        if (oldSha != file.Source)
        {
            // Another program put another file under this name since the change was decided.
            await ReadAgainAsync(file.FileId).ConfigureAwait(false);
            throw new AlbumCancelledException("changed");
        }

        var part = HiddenName.Beside(place, AlbumPartSuffix);
        var copy = TagWriter.CanWrite(sniff.Container) && (edit.SetsFormerCover || !edit.IsAlreadyIn(before))
            ? FinishCopy(file.Old, oldSha, part, edit, token)
            : new FinishedCopy(file.Old, oldSha, edit.ApplyTo(before));
        if (await SetPartAsync(changeId, file.FileId, part, oldSha, copy.Sha).ConfigureAwait(false) == 0)
        {
            // The change was taken back meanwhile: without its journal no copy is made.
            DeleteQuietly(StageOf(part));
            throw new AlbumCancelledException("withdrawn");
        }

        _crash.Reach(CrashAlbumPlanned);
        try
        {
            _files.CreateDirectory(Path.GetDirectoryName(place)!);
            PutCopy(copy, part, token);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!_files.FileExists(part))
            {
                await _writer.ExecuteAsync(c => c.Execute("UPDATE album_change_member SET part_path = NULL WHERE change_id = @c AND file_id = @f",
                    ("@c", changeId), ("@f", file.FileId)), CancellationToken.None).ConfigureAwait(false);
            }

            DeleteQuietly(StageOf(part));
            throw;
        }

        DeleteQuietly(StageOf(part));
        return new CopiedFile(part, sniff, before, copy.Tags, seen, oldSha, copy.Sha);
    }

    private Task<int> SetPartAsync(long changeId, long fileId, string part, string oldSha, string newSha) => _writer.ExecuteAsync(c =>
        c.Execute("UPDATE album_change_member SET part_path = @p, old_sha = @o, new_sha = @n WHERE change_id = @c AND file_id = @f",
            ("@p", part), ("@o", oldSha), ("@n", newSha), ("@c", changeId), ("@f", fileId)));

    // Under the gate of the scanner: the new files of an album are never listed before the library names them.
    private async Task<AlbumRun> CommitAlbumAsync(AlbumJob job, IReadOnlyList<AlbumFile> files, IReadOnlyList<StagedFile> staged, Func<bool>? mayGoOn)
    {
        // Playback may have begun and a peer may have asked while the copies were made. From here on no transfer of these files begins.
        using var hold = _uploads?.TryHold(files.Select(f => f.Old).ToList());
        IReadOnlyList<IndexOutcome> outcomes;

        // Asked again before every step up to the switch: the owner may press «Играть» at any moment of it.
        void StopWhenNotCalm()
        {
            if (files.Any(IsHeldByPlayer) || mayGoOn?.Invoke() == false)
            {
                throw new AlbumBusyException("held");
            }
        }

        try
        {
            if (_uploads is not null && hold is null)
            {
                throw new AlbumBusyException("held");
            }

            StopWhenNotCalm();

            var (current, members) = await LoadAlbumAsync(job.Id, default).ConfigureAwait(false);
            if (current?.State != "planned" || members.Count != staged.Count)
            {
                throw new AlbumCancelledException("changed");
            }

            await CheckAlbumAsync(job, members, copied: true, default).ConfigureAwait(false);
            foreach (var item in staged)
            {
                // A program may write other bytes and keep the size and the time of the file: the bytes themselves are compared.
                StopWhenNotCalm();
                if (_files.ComputeSha256(item.File.Old) != item.OldSha || _files.GetStamp(item.File.Old) != item.Before)
                {
                    throw new AlbumCancelledException("changed");
                }
            }

            await SetAlbumStateAsync(job.Id, "installing").ConfigureAwait(false);
            hold?.Changed();
            var old = files.Select(f => PathKey(f.Old)).ToHashSet(StringComparer.Ordinal);
            foreach (var item in staged.Where(s => !old.Contains(PathKey(s.File.New))))
            {
                StopWhenNotCalm();
                _files.Move(item.Part, item.File.New);
                _crash.Reach(CrashAlbumInstalled);
            }

            _crash.Reach(CrashAlbumReady);
            outcomes = await _writer.ExecuteAsync(c =>
            {
                CheckOwner(c, job, files.Select(f => f.FileId));
                StopWhenNotCalm();
                var switched = SwitchAlbum(c, job, staged, _time.GetUtcNow().ToUnixTimeMilliseconds());
                foreach (var item in staged.Where(s => s.File.New != s.File.Old && old.Contains(PathKey(s.File.New))))
                {
                    // Its place still holds the old file of another track: until that one is gone, the library names the finished copy where it is.
                    c.Execute("UPDATE file SET path = @p WHERE id = @f", ("@p", item.Part), ("@f", item.File.FileId));
                }

                return switched;
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AlbumBusyException or AlbumCancelledException or IOException or UnauthorizedAccessException or SqliteException)
        {
            return await GiveUpAsync(job, exception).ConfigureAwait(false);
        }

        _crash.Reach(CrashAlbumSwitched);

        // Who holds the former paths asks the library for the new ones before the old files go.
        LibraryIndexer.RaiseEvents(_events, outcomes);
        RaiseMoved(files);
        try
        {
            return await FinishAlbumAsync(job, (await LoadAlbumAsync(job.Id, default).ConfigureAwait(false)).Files).ConfigureAwait(false) ? AlbumRun.Done : AlbumRun.Busy;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The library has the album; what is left of the old files goes with the next pass or at the next start.
            _logger.LogInformation($"The old files of an album could not be removed yet ({exception.GetType().Name}).");
            return AlbumRun.Busy;
        }
    }

    private void RaiseMoved(IReadOnlyList<AlbumFile> files) => _events.Raise(new LibraryChange(
        files.Where(f => f.TrackId is not null).Select(f => f.TrackId!.Value).Distinct().ToList(), LibraryChangeKind.Updated) { PrimaryFilesChanged = true });

    private static List<IndexOutcome> SwitchAlbum(SqliteConnection c, AlbumJob job, IReadOnlyList<StagedFile> staged, long now)
    {
        var links = staged.Where(s => s.File.TrackId is not null).Select(s => (Track: s.File.TrackId!.Value, From: s.File.ReleaseId)).Distinct().ToList();
        var requests = staged.Select(s => s.Request).ToList();
        var albums = CompilationAssembly.AlbumsOf(c, requests);

        // The paths may pass from one file of the album to another: all of them are free before the first is given.
        foreach (var item in staged)
        {
            c.Execute("UPDATE file SET path = path || char(0) || 'album:' || id, tag_digest = NULL WHERE id = @f", ("@f", item.File.FileId));
        }

        if (job.Kind == AlbumChangePlan.Regroup)
        {
            KeepAlbumRow(c, staged);
            foreach (var (track, _) in links)
            {
                c.Execute("UPDATE track SET release_id = NULL WHERE id = @t", ("@t", track));
            }
        }

        var outcomes = requests.Select(request => LibraryIndexer.Index(c, request, now)).ToList();
        CompilationAssembly.Assemble(c, albums, now);
        foreach (var item in staged)
        {
            FollowFile(c, new Job(item.File.FileId, item.File.Old, item.OldSha, "swapped", null, item.File.New, item.Part, item.File.Old, item.NewSha, item.OldSha,
                item.File.TrackId), item.File.New, tidy: true);
        }

        FollowAlbumRows(c, links);
        if (job.Kind == AlbumChangePlan.Regroup)
        {
            PlayBetterCopies(c, job);
            FollowTidyNames(c, job, staged);
            foreach (var file in staged.Select(s => s.File.FileId))
            {
                // A tidied name the file waited for is given up: it has the name of its place in the album now.
                c.Execute("UPDATE enrichment_item SET write_state = NULL, write_tags = NULL WHERE file_id = @f", ("@f", file));
            }

            // The paired device may have the song without its source, and then it cannot find the album by itself.
            foreach (var file in c.Query("SELECT file_id FROM album_change_member WHERE change_id = @c AND evidence = @e", r => r.GetInt64(0),
                ("@c", job.UndoOf ?? job.Id), ("@e", AlbumRegroups.SourceEvidence)))
            {
                Sync.SyncChanges.Decided(c, Sync.SyncChanges.Tags, file, now);
            }
        }

        var release = c.Query($"SELECT release_id FROM track WHERE release_id IS NOT NULL AND id IN ({string.Join(',', links.Select(l => l.Track))}) GROUP BY release_id ORDER BY count(*) DESC LIMIT 1",
            r => (long?)r.GetInt64(0)).FirstOrDefault();
        foreach (var file in staged.Select(s => s.File.FileId))
        {
            // The choice of the copy peers see belongs to the latest change of the file.
            c.Execute("UPDATE album_change_member SET lesser_of = NULL WHERE file_id = @f AND change_id < @c AND @regroup", ("@f", file), ("@c", job.Id),
                ("@regroup", job.Kind == AlbumChangePlan.Regroup));
        }

        if (job.UndoOf is { } undone)
        {
            c.Execute("UPDATE album_change SET decision = 'undone', updated_at = @now WHERE id = @c", ("@c", undone), ("@now", now));
        }

        c.Execute("UPDATE album_change SET state = 'switched', release_id = @r, problem = NULL, updated_at = @now WHERE id = @c",
            ("@r", release), ("@now", now), ("@c", job.Id));
        return outcomes;
    }

    // The album of the library the tracks come from becomes the gathered one, when they are all of it: its pins and its place among the recent stay.
    private static void KeepAlbumRow(SqliteConnection c, IReadOnlyList<StagedFile> staged)
    {
        var target = staged.Select(s => (Tags: s.Request.Tags, Descriptor: TrackDescriptor.From(s.Request.Facts.Path, s.Request.Tags)))
            .Where(t => t.Descriptor.AlbumNorm is not null)
            .GroupBy(t => (Artist: t.Descriptor.AlbumArtist.NameNorm, Album: t.Descriptor.AlbumNorm, Edition: t.Tags.ReleaseMbid))
            .OrderByDescending(g => g.Count()).FirstOrDefault()?.First();
        if (target is not { } album)
        {
            return;
        }

        var artist = LibraryIndexer.FindOrCreateArtist(c, album.Descriptor.AlbumArtist);
        if (c.Scalar<long>("SELECT count(*) FROM release WHERE album_artist_id = @a AND title_norm = @t AND coalesce(mbid, '') = @m",
                ("@a", artist), ("@t", album.Descriptor.AlbumNorm), ("@m", album.Tags.ReleaseMbid ?? string.Empty)) > 0)
        {
            return;
        }

        var tracks = string.Join(',', staged.Where(s => s.File.TrackId is not null).Select(s => s.File.TrackId!.Value).Distinct());
        foreach (var release in staged.Where(s => s.File.ReleaseId is not null).GroupBy(s => s.File.ReleaseId!.Value).OrderByDescending(g => g.Count()).Select(g => g.Key))
        {
            if (c.Scalar<long>($"SELECT count(*) FROM track WHERE release_id = @r AND state <> 'deleted' AND id NOT IN ({tracks})", ("@r", release)) == 0)
            {
                c.Execute(
                    """
                    UPDATE release SET title = @title, title_norm = @norm, album_artist_id = @artist, album_credit_norm = @credit, mbid = @mbid, date = @date,
                        disc_count = @discs, source_edition = NULL, download_source_key = NULL
                    WHERE id = @r AND hidden_at IS NULL
                    """,
                    ("@title", album.Descriptor.Album), ("@norm", album.Descriptor.AlbumNorm), ("@artist", artist), ("@credit", album.Descriptor.AlbumArtist.NameNorm),
                    ("@mbid", album.Tags.ReleaseMbid), ("@date", album.Tags.Date), ("@discs", Math.Max(1, album.Tags.DiscTotal ?? 1)), ("@r", release));
                return;
            }
        }
    }

    // What the owner did with an album that went into another one goes there too: its reactions, its place in playback, its pin.
    private static void FollowAlbumRows(SqliteConnection c, IReadOnlyList<(long Track, long? From)> links)
    {
        var moves = links.Select(l => (l.Track, l.From, To: c.Scalar<long?>("SELECT release_id FROM track WHERE id = @t", ("@t", l.Track))))
            .Where(m => m.To is not null).Select(m => (m.Track, m.From, Target: m.To!.Value)).ToList();
        CompilationAssembly.FollowResumePoints(c, moves.Where(m => m.From != m.Target).ToList());
        foreach (var source in links.Where(l => l.From is not null).Select(l => l.From!.Value).Distinct())
        {
            var targets = moves.Where(m => m.From == source).Select(m => m.Target).Distinct().ToList();
            if (targets is [var only] && only != source && c.Scalar<long>("SELECT count(*) FROM track WHERE release_id = @r AND state <> 'deleted'", ("@r", source)) == 0)
            {
                CompilationAssembly.PassReleaseGroup(c, source, only);
                c.Execute("UPDATE OR IGNORE pin SET target_id = @to WHERE target_type = 'release' AND target_id = @from", ("@to", only), ("@from", source));
            }

            LibraryIndexer.RecomputeReleaseArtwork(c, source);
            LibraryIndexer.Cleanup(c, source);
        }

        foreach (var target in moves.Select(m => m.Target).Distinct())
        {
            LibraryIndexer.RecomputeReleaseArtwork(c, target);
        }
    }

    // Of two copies the library already knows as one track, the better one plays and is shared.
    private static void PlayBetterCopies(SqliteConnection c, AlbumJob job)
    {
        if (job.UndoOf is null)
        {
            c.Execute(
                """
                UPDATE album_change_member SET was_primary = 1 WHERE change_id = @c AND EXISTS (
                    SELECT 1 FROM track_file lesser JOIN track_file better ON better.track_id = lesser.track_id AND better.file_id = album_change_member.lesser_of
                    WHERE lesser.file_id = album_change_member.file_id AND lesser.is_primary = 1)
                """, ("@c", job.Id));
        }

        foreach (var (lesser, better) in c.Query("SELECT file_id, lesser_of FROM album_change_member WHERE change_id = @c AND was_primary = 1 AND lesser_of IS NOT NULL",
            r => (r.GetInt64(0), r.GetInt64(1)), ("@c", job.UndoOf ?? job.Id)))
        {
            var (from, to) = job.UndoOf is null ? (lesser, better) : (better, lesser);
            if (c.Scalar<long?>("SELECT a.track_id FROM track_file a JOIN track_file b ON b.track_id = a.track_id AND b.file_id = @to WHERE a.file_id = @from AND a.is_primary = 1",
                    ("@from", from), ("@to", to)) is { } track)
            {
                c.Execute("UPDATE track_file SET is_primary = 0 WHERE track_id = @t", ("@t", track));
                c.Execute("UPDATE track_file SET is_primary = 1 WHERE track_id = @t AND file_id = @f", ("@t", track), ("@f", to));
            }
        }
    }

    // «Вернуть как было» of a name does not take the track out of its album; after the undo of the album it is what it was.
    private static void FollowTidyNames(SqliteConnection c, AlbumJob job, IReadOnlyList<StagedFile> staged)
    {
        foreach (var file in staged.Select(s => s.File.FileId))
        {
            if (job.UndoOf is { } undone)
            {
                c.Execute(
                    """
                    UPDATE tidy_name SET undo_tags = m.tidy_undo, after_album = m.tidy_album FROM album_change_member m
                    WHERE tidy_name.file_id = @f AND tidy_name.state = 'fixed' AND m.change_id = @c AND m.file_id = @f AND m.tidy_undo IS NOT NULL
                    """, ("@f", file), ("@c", undone));
                continue;
            }

            var tidy = c.Query("SELECT undo_tags FROM tidy_name WHERE file_id = @f AND state = 'fixed' AND undo_tags IS NOT NULL", r => r.GetString(0), ("@f", file))
                .FirstOrDefault();
            if (tidy is null || JsonSerializer.Deserialize(tidy, TagEditJson.Default.TagEdit) is not { } undo)
            {
                continue;
            }

            c.Execute("UPDATE album_change_member SET tidy_undo = @u, tidy_album = (SELECT after_album FROM tidy_name WHERE file_id = @f) WHERE change_id = @c AND file_id = @f",
                ("@u", tidy), ("@c", job.Id), ("@f", file));
            c.Execute("UPDATE tidy_name SET undo_tags = @u, after_album = (SELECT fact_album FROM file WHERE id = @f) WHERE file_id = @f",
                ("@u", JsonSerializer.Serialize(AlbumChangeRules.WithoutAlbum(undo), TagEditJson.Default.TagEdit)), ("@f", file));
        }
    }

    private async Task<bool> FinishHeldAsync(AlbumJob job, IReadOnlyList<AlbumFile> files)
    {
        using var hold = _uploads?.TryHold([.. files.SelectMany(f => new[] { f.Old, f.New }).Distinct()]);
        if (_uploads is not null && hold is null)
        {
            return false;
        }

        hold?.Changed();
        return await FinishAlbumAsync(job, files).ConfigureAwait(false);
    }

    // After the switch the library names the new files. An original steps aside only where its place is needed, and all of them stay until every new file
    // was read in its place: then they go to the previous copies (the copies an undo replaces go for good). Each step is taken only on a file whose bytes
    // were checked right then. A file another program put into a place is not one of the album and stays: its track goes with a verified file or is
    // reported as missing, and the scanner reads what is there as a file of its own.
    private async Task<bool> FinishAlbumAsync(AlbumJob job, IReadOnlyList<AlbumFile> files)
    {
        var known = new KnownFiles(_files);
        var members = files.Where(f => f.Problem is null).ToList();
        var clean = true;
        foreach (var file in members.Where(f => f.Aside is not null && _files.FileExists(f.Aside) && !known.Is(f.Aside, f.OldSha)))
        {
            // What stepped aside was not the original: it goes back to whoever put it there.
            _files.PutBack(file.Aside!, file.Old);
        }

        known.Forget();
        for (var i = members.Count - 1; i >= 0; i--)
        {
            if (await SecureCopyAsync(job, members[i], members, known).ConfigureAwait(false) is { } secured)
            {
                members[i] = secured;
                continue;
            }

            // Neither the original nor its copy is anywhere: another program put its own file there. It stays, and the scanner reads it.
            _logger.LogWarning($"MD-001 File {members[i].FileId} of an album was replaced by another program while the album changed; it is reported as missing.");
            await _writer.ExecuteAsync(c =>
            {
                c.Execute("UPDATE album_change_member SET problem = 'changed', part_path = NULL WHERE change_id = @c AND file_id = @f", ("@c", job.Id), ("@f", members[i].FileId));
                Detach(c, members[i].FileId, _time.GetUtcNow().ToUnixTimeMilliseconds());
            }).ConfigureAwait(false);
            RaiseLost(members[i].TrackId);
            members.RemoveAt(i);
            clean = false;
        }

        for (var i = 0; i < members.Count; i++)
        {
            members[i] = await FreePlaceAsync(job, members[i], members, known).ConfigureAwait(false);
        }

        bool IsFinal(AlbumFile file) => known.Is(file.New, file.NewSha) && (file.Part is null || !_files.FileExists(file.Part));

        for (var i = 0; i < members.Count; i++)
        {
            var file = members[i];
            if (known.Is(file.Aside, file.OldSha) || !known.Is(file.Old, file.OldSha)
                || members.Any(m => IsFinal(m) && IsSameDocument(m.New, file.Old)) || !members.Any(m => !IsFinal(m) && IsSameDocument(m.New, file.Old)))
            {
                continue;
            }

            (members[i], var taken) = await SetAsideAsync(job, file).ConfigureAwait(false);
            clean &= taken == Taken.Original;
            known.Forget();
        }

        foreach (var file in members.Where(f => f.Part is not null && _files.FileExists(f.Part)))
        {
            if (known.Is(file.New, file.NewSha) && !IsSameDocument(file.New, file.Part!))
            {
                clean &= DeleteVerified(file.Part!, file.NewSha!);
            }
            else if (!_files.FileExists(file.New) && known.Is(file.Part, file.NewSha) && RunUnheld(file.Part!, () => _files.Move(file.Part!, file.New)))
            {
                // The player may have opened the copy under the name it has for now.
                known.Forget();
                if (known.Is(file.New, file.NewSha))
                {
                    // At once: the library may still name the copy where it was.
                    await FollowPlaceAsync(job, file).ConfigureAwait(false);
                }
            }
            else
            {
                clean = false;
            }

            known.Forget();
        }

        known.Forget();
        foreach (var file in members)
        {
            if (known.Is(file.New, file.NewSha))
            {
                await FollowPlaceAsync(job, file).ConfigureAwait(false);
            }
            else
            {
                clean = false;
            }
        }

        var changed = members.Select(f => f.New).ToList();
        if (clean)
        {
            _crash.Reach(CrashAlbumVerified);
            foreach (var file in members)
            {
                clean &= await RetireAlbumFileAsync(job, file, members, known, changed).ConfigureAwait(false);
            }
        }

        RaiseMoved(files);
        if (!clean)
        {
            _media.NotifyChanged(changed);
            return false;
        }

        await SetAlbumStateAsync(job.Id, "done").ConfigureAwait(false);
        await _originals.BringHomeAsync(CancellationToken.None).ConfigureAwait(false);
        foreach (var folder in files.Select(f => Path.GetDirectoryName(f.Old)!).Distinct())
        {
            RemoveEmptyFolder(folder);
        }

        _media.NotifyChanged(changed);
        foreach (var track in files.Where(f => f.TrackId is not null).Select(f => f.TrackId!.Value).Distinct())
        {
            await RefreshPlaylistsAsync(track).ConfigureAwait(false);
        }

        return true;
    }

    // The original steps aside under a hidden name the journal has first.
    private async Task<(AlbumFile File, Taken Taken)> SetAsideAsync(AlbumJob job, AlbumFile file)
    {
        if (file.TrackId is { } track && _playing.IsInUse(track))
        {
            return (file, Taken.Held);
        }

        var aside = file.Aside ?? HiddenName.Beside(file.Old, AsideSuffix);
        if (file.Aside is null)
        {
            await SetAsidePathAsync(job, file, aside).ConfigureAwait(false);
        }

        return (file with { Aside = aside }, TakeAside(file.Old, aside, file.OldSha!));
    }

    private Task SetAsidePathAsync(AlbumJob job, AlbumFile file, string? aside) => _writer.ExecuteAsync(c => c.Execute(
        "UPDATE album_change_member SET aside_path = @a WHERE change_id = @c AND file_id = @f", ("@a", aside), ("@c", job.Id), ("@f", file.FileId)));

    // Every new file of the album was read in its place: this original is not needed there any more.
    private async Task<bool> RetireAlbumFileAsync(AlbumJob job, AlbumFile file, IReadOnlyList<AlbumFile> members, KnownFiles known, List<string> changed)
    {
        if (!known.Is(file.Aside, file.OldSha))
        {
            if (!known.Is(file.Old, file.OldSha) || members.Any(m => IsSameDocument(m.New, file.Old)))
            {
                // It went before, or the place is the one of a new file or of somebody else's.
                return true;
            }

            (file, var taken) = await SetAsideAsync(job, file).ConfigureAwait(false);
            if (taken != Taken.Original)
            {
                return taken == Taken.Other;
            }

            changed.Add(file.Old);
        }

        var stamp = _files.GetStamp(file.Aside!) ?? throw new FileNotFoundException(null, file.Aside);
        await _writer.ExecuteAsync(c =>
        {
            PreviousCopies.Register(c, file.FileId, file.Aside!, stamp, file.OldSha!, file.NewSha!, file.Old, _time.GetUtcNow().ToUnixTimeMilliseconds());
            c.Execute("UPDATE album_change_member SET aside_path = NULL WHERE change_id = @c AND file_id = @f", ("@c", job.Id), ("@f", file.FileId));
        }).ConfigureAwait(false);

        _crash.Reach(CrashAlbumRemoved);
        return true;
    }

    // Where the finished copy of a file is. A copy that got lost on its way (the process died inside the replacement of the storage) is made again from
    // the old file, which is whole then. Null when neither is there.
    private async Task<AlbumFile?> SecureCopyAsync(AlbumJob job, AlbumFile file, IReadOnlyList<AlbumFile> members, KnownFiles known)
    {
        if (known.Is(file.New, file.NewSha) || known.Is(file.Part, file.NewSha))
        {
            return file;
        }

        string? Beside(string? sha) => !_files.DirectoryExists(Path.GetDirectoryName(file.New)!) ? null
            : _files.List(Path.GetDirectoryName(file.New)!).FirstOrDefault(entry => !entry.IsDirectory && DocumentRenameJournal.IsSuffixed(entry.Path, file.New)
                && members.All(m => m.New != entry.Path) && known.Is(entry.Path, sha))?.Path;

        if (Beside(file.NewSha) is { } rescued)
        {
            // Another writer took the place, and the storage kept the finished copy beside it.
            return await SetPlaceAsync(job, file, rescued).ConfigureAwait(false);
        }

        var source = known.Is(file.Aside, file.OldSha) ? file.Aside! : file.Old;
        if (!known.Is(source, file.OldSha))
        {
            if (file.New != file.Old || Beside(file.OldSha) is not { } original || await IsReservedAsync(original, [file.FileId], CancellationToken.None).ConfigureAwait(false))
            {
                return null;
            }

            // The same, with the original: the file goes on from there.
            file = await SetPlaceAsync(job, file, original, isOriginal: true).ConfigureAwait(false);
            source = file.Old;
        }

        var copy = await CopyWithTagsAsync(job.Id, file with { Source = file.OldSha, Old = source }, file.New, CancellationToken.None).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("UPDATE album_change_member SET new_sha = @n WHERE change_id = @c AND file_id = @f",
            ("@n", copy.NewSha), ("@c", job.Id), ("@f", file.FileId))).ConfigureAwait(false);
        return file with { Part = copy.Part, NewSha = copy.NewSha };
    }

    // A file of somebody else that came to the new place stays there: the copy takes a free name beside it, as the replacement of the storage does.
    private async Task<AlbumFile> FreePlaceAsync(AlbumJob job, AlbumFile file, IReadOnlyList<AlbumFile> members, KnownFiles known)
    {
        if (known.Is(file.New, file.NewSha) || !_files.FileExists(file.New)
            || members.Any(m => known.Is(m.Old, m.OldSha) && IsSameDocument(m.Old, file.New)))
        {
            return file;
        }

        var free = LibraryLayout.NextFreePath(file.New, path => _files.FileExists(path) || members.Any(m => PathKey(m.New) == PathKey(path)));
        _logger.LogInformation($"The new place of file {file.FileId} is taken; it goes beside it.");
        return await SetPlaceAsync(job, file, free).ConfigureAwait(false);
    }

    private async Task<AlbumFile> SetPlaceAsync(AlbumJob job, AlbumFile file, string place, bool isOriginal = false)
    {
        var old = isOriginal ? place : file.Old;
        await _writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE album_change_member SET new_path = @p, old_path = @o WHERE change_id = @c AND file_id = @f",
                ("@p", place), ("@o", old), ("@c", job.Id), ("@f", file.FileId));
            FollowFile(c, new Job(file.FileId, file.New, null, "swapped", null, place, file.Part, file.New, null, null, file.TrackId), place, tidy: true);
        }).ConfigureAwait(false);
        return file with { New = place, Old = old };
    }

    // The library says what is on the disk: the path, the bytes and the tags of the file that was just checked.
    private async Task FollowPlaceAsync(AlbumJob job, AlbumFile file)
    {
        var stamp = _files.GetStamp(file.New) ?? throw new FileNotFoundException(null, file.New);
        var (path, sha) = await _writer.Database.ReadAsync(c => c.Query("SELECT path, sha256 FROM file WHERE id = @f",
            r => (r.GetString(0), r.GetStringOrNull(1)), ("@f", file.FileId)).FirstOrDefault()).ConfigureAwait(false);
        if (sha == file.NewSha && (path == file.New || path == file.Part))
        {
            await _writer.ExecuteAsync(c => c.Execute("UPDATE file SET path = @p, size = @s, mtime = @m WHERE id = @f AND (path <> @p OR size <> @s OR mtime <> @m)",
                ("@p", file.New), ("@s", stamp.Size), ("@m", stamp.MtimeMs), ("@f", file.FileId))).ConfigureAwait(false);
            return;
        }

        var sniff = Sniff(file.New);
        var tags = ReadTags(file.New, sniff);
        if (!TagWriter.CanWrite(sniff.Container))
        {
            // Such a container keeps its new tags in the library alone.
            tags = file.Tags.ApplyTo(tags);
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var outcome = await _writer.ExecuteAsync(c =>
        {
            var request = new IndexRequest(new FileFacts(file.New, stamp.Size, stamp.MtimeMs, sniff, FolderArtworkOf(c, file.FileId)), tags, file.NewSha, Provenance.LocalScan,
                ReplacesFileId: file.FileId, KeepTrack: true);
            var indexed = LibraryIndexer.Index(c, request, now);
            FollowFile(c, new Job(file.FileId, path, sha, "swapped", null, file.New, file.Part, path, file.NewSha, sha, file.TrackId), file.New, tidy: true);
            return indexed;
        }).ConfigureAwait(false);
        LibraryIndexer.RaiseEvents(_events, [outcome]);
    }

    private static FolderArtwork? FolderArtworkOf(SqliteConnection c, long fileId) => c.Query(
        "SELECT a.source_path, a.sha256, a.mime, a.width, a.height FROM file f JOIN artwork a ON a.id = f.folder_artwork_id WHERE f.id = @f",
        r => new FolderArtwork(r.GetString(0), new ArtworkFacts(r.GetString(1), r.GetString(2), r.GetInt32OrNull(3), r.GetInt32OrNull(4))),
        ("@f", fileId)).FirstOrDefault();

    // The folder of an album, then the folder of its artist.
    private void RemoveEmptyFolder(string folder)
    {
        var root = _storage.LibraryRoot;
        try
        {
            for (var level = 0; level < 2 && folder != root && CollectionPaths.IsInLibrary(folder, root, checkLinks: false); level++)
            {
                _files.DeleteDirectoryIfEmpty(folder);
                folder = Path.GetDirectoryName(folder)!;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "An empty folder could not be removed.");
        }
    }

    // Before the switch no original was moved. A copy goes only when the original it was made from was read at its path; otherwise it is the last one with
    // that sound and stays. Nothing else is touched.
    private async Task RollBackAlbumAsync(long changeId)
    {
        var (job, files) = await LoadAlbumAsync(changeId, default).ConfigureAwait(false);
        if (job is null)
        {
            return;
        }

        var known = new KnownFiles(_files);
        foreach (var file in files.Where(f => f.Part is not null))
        {
            known.Forget();
            var installed = job.State == "installing" && !_files.FileExists(file.Part!) && files.All(f => PathKey(f.Old) != PathKey(file.New));
            var copy = installed ? file.New : file.Part!;
            var whole = known.Is(file.Old, file.OldSha);
            if (!whole && known.Is(copy, file.NewSha))
            {
                await KeepCopyAsync(file, copy).ConfigureAwait(false);
            }
            else if (!whole && file.OldSha is not null && _files.FileExists(file.Old))
            {
                // Another file is at its place and no copy was finished: the row does not answer for those bytes.
                _logger.LogWarning($"MD-001 The original of file {file.FileId} was replaced while its album changed.");
                await _writer.ExecuteAsync(c => Detach(c, file.FileId, _time.GetUtcNow().ToUnixTimeMilliseconds())).ConfigureAwait(false);
                RaiseLost(file.TrackId);
            }
            else
            {
                RemoveCopy(copy, file.NewSha, file.Old, file.OldSha);
            }

            RemoveEmptyFolder(Path.GetDirectoryName(file.New)!);
        }

        await ForgetCopiesAsync(changeId).ConfigureAwait(false);
        await SetAlbumStateAsync(changeId, "planned").ConfigureAwait(false);
    }

    // Another program took the old place, so the copy is all that is left of the file: it is shown in its new place. The row waits without a path and with
    // the hash of the copy: the scanner gives it back there, and reads what came to the old place as a file of its own.
    private async Task KeepCopyAsync(AlbumFile file, string copy)
    {
        var place = copy == file.New ? copy : _files.PutBack(copy, file.New);
        _logger.LogWarning($"MD-001 The original of file {file.FileId} was replaced while its album changed; its copy stays.");
        var stamp = _files.GetStamp(place) ?? throw new FileNotFoundException(null, place);
        await _writer.ExecuteAsync(c =>
        {
            Detach(c, file.FileId, _time.GetUtcNow().ToUnixTimeMilliseconds());
            c.Execute("UPDATE file SET sha256 = @h, size = @s, mtime = @m WHERE id = @f", ("@h", file.NewSha), ("@s", stamp.Size), ("@m", stamp.MtimeMs), ("@f", file.FileId));
        }).ConfigureAwait(false);
        RaiseLost(file.TrackId);
    }

    private async Task<AlbumRun> AlbumFailedAsync(AlbumJob job, Exception exception)
    {
        _logger.LogInformation($"The files of an album were not changed ({exception.GetType().Name}: {exception.Message}); it is tried again later.");
        await ForgetCopiesAsync(job.Id).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("UPDATE album_change SET attempts = attempts + 1, problem = @p WHERE id = @c",
            ("@p", exception.GetType().Name), ("@c", job.Id))).ConfigureAwait(false);
        if (job.Attempts + 1 >= MaxFailures)
        {
            await CancelAlbumAsync(job.Id, "failed").ConfigureAwait(false);
            return AlbumRun.Cancelled;
        }

        return AlbumRun.Failed;
    }

    private async Task<AlbumRun> AlbumWaitsAsync(long changeId, string problem)
    {
        _logger.LogInformation($"A change of album {changeId} waits ({problem}).");
        await _writer.ExecuteAsync(c => c.Execute("UPDATE album_change SET problem = @p WHERE id = @c", ("@p", problem), ("@c", changeId))).ConfigureAwait(false);
        return AlbumRun.Busy;
    }

    private Task ForgetCopiesAsync(long changeId) => _writer.ExecuteAsync(c =>
        c.Execute("UPDATE album_change_member SET part_path = NULL, new_sha = NULL WHERE change_id = @c", ("@c", changeId)));

    private Task CancelAlbumAsync(long changeId, string problem) => _writer.ExecuteAsync(c =>
    {
        c.Execute("UPDATE album_change_member SET part_path = NULL, new_sha = NULL WHERE change_id = @c", ("@c", changeId));
        c.Execute("UPDATE album_change SET state = 'cancelled', problem = @p, updated_at = @now WHERE id = @c",
            ("@p", problem), ("@now", _time.GetUtcNow().ToUnixTimeMilliseconds()), ("@c", changeId));
    });

    private Task SetAlbumStateAsync(long changeId, string state) => _writer.ExecuteAsync(c =>
        c.Execute("UPDATE album_change SET state = @s, updated_at = @now WHERE id = @c",
            ("@s", state), ("@now", _time.GetUtcNow().ToUnixTimeMilliseconds()), ("@c", changeId)));

    private Task<(AlbumJob? Job, IReadOnlyList<AlbumFile> Files)> LoadAlbumAsync(long changeId, CancellationToken token) => _writer.Database.ReadAsync(c =>
    {
        var job = c.Query("SELECT id, kind, state, automatic, undo_of, attempts FROM album_change WHERE id = @c",
            r => new AlbumJob(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetInt64OrNull(4), r.GetInt32(5)), ("@c", changeId)).FirstOrDefault();
        var files = c.Query(
            """
            SELECT m.file_id, t.id, t.release_id, m.edit, m.old_path, m.new_path, m.source_sha, m.old_sha, m.new_sha, m.part_path, f.path,
                f.publish_state = 'published', f.sha256, m.problem, m.aside_path
            FROM album_change_member m JOIN file f ON f.id = m.file_id
            LEFT JOIN track t ON t.id = (SELECT tf.track_id FROM track_file tf WHERE tf.file_id = f.id ORDER BY tf.is_primary DESC, tf.track_id LIMIT 1)
            WHERE m.change_id = @c ORDER BY m.disc, m.position, m.lesser_of IS NOT NULL, m.file_id
            """,
            r => new AlbumFile(r.GetInt64(0), r.GetInt64OrNull(1), r.GetInt64OrNull(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetStringOrNull(6),
                r.GetStringOrNull(7), r.GetStringOrNull(8), r.GetStringOrNull(9), r.GetString(10), r.GetBoolean(11), r.GetStringOrNull(12), r.GetStringOrNull(13),
                r.GetStringOrNull(14)),
            ("@c", changeId));
        return (job, (IReadOnlyList<AlbumFile>)files);
    }, token);
}
