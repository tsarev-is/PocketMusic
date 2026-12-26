using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// The staging copies of received files between the intake and the library: takes on what a kill left of them, gives them a usable name and deletes
/// them when nothing needs them. The folder of a copy is its record: whoever owns the folder owns the file in it.
/// </summary>
internal sealed class ImportStaging(ImportStore store, ImportIntake intake, IPublishFileSystem files, IAppDirectories directories, ILogger logger)
{
    private static readonly string[] AudioExtensions = [".mp3", ".m4a", ".aac", ".flac", ".ogg", ".oga", ".opus", ".webm", ".mp4"];

    /// <summary>
    /// The folder an archive is unpacked into.
    /// </summary>
    public string ArchiveFolder(ImportItem item) => Path.Combine(intake.BatchFolder(item.BatchId), "zip-" + item.Id.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// The copy of an item that another process was receiving when it was killed. A copy that got its real name was complete (it was
    /// flushed first), so it is taken on; one that is still a part file is not, and the sender has to send it again.
    /// </summary>
    public async Task SettleCutOffReceiveAsync(ImportItem item)
    {
        var finished = FindFinishedCopy(item);
        if (finished is not null)
        {
            try
            {
                string sha256;
                long size;
                using (var stream = files.OpenRead(finished))
                {
                    sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream).ConfigureAwait(false));
                    size = stream.Length;
                }

                if (await store.StageOrDuplicateAsync(item.Id, finished, sha256, size).ConfigureAwait(false))
                {
                    Delete(item with { StagingPath = finished });
                }

                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "The copy {Path} could not be read back.", finished);
            }
        }

        Delete(item);
        if (item.StagingPath is { } path && Path.GetDirectoryName(path) is { } folder)
        {
            foreach (var leftover in files.EnumerateFiles(folder).ToList())
            {
                files.Delete(leftover);
            }

            files.DeleteDirectoryIfEmpty(folder);
        }

        await store.SetStateAsync(item.Id, ImportItemState.Failed, ImportReasons.ReceiveFailed, clearStaging: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes up the copy of an item whose file was renamed before its new path was saved.
    /// </summary>
    public async Task<ImportItem> AdoptAsync(ImportItem item)
    {
        if (FindFinishedCopy(item) is { } found && !string.Equals(found, item.StagingPath, StringComparison.Ordinal))
        {
            await store.SetStagingPathAsync(item.Id, found).ConfigureAwait(false);
            return item with { StagingPath = found };
        }

        return item;
    }

    /// <summary>
    /// A staging copy with an extension that says nothing about audio (<c>.bin</c> from a messenger) gets the extension of its
    /// container, so that the library file has a name the scanner and other players know.
    /// </summary>
    public async Task<ImportItem> EnsureAudioExtensionAsync(ImportItem item)
    {
        if (item.StagingPath is not { } path || AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
        {
            return item;
        }

        var sniff = ContainerSniffer.Sniff(path);
        var extension = sniff.Container switch
        {
            ContainerKind.Mp3 => ".mp3",
            ContainerKind.Mp4 => ".m4a",
            ContainerKind.Flac => ".flac",
            ContainerKind.Ogg => sniff.Codec == "opus" ? ".opus" : ".ogg",
            ContainerKind.WebM => ".webm",
            _ => null,
        };
        if (extension is null)
        {
            return item;
        }

        var renamed = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + extension);
        try
        {
            files.Move(path, renamed);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "{Path} could not be renamed.", path);
            return item;
        }

        await store.SetStagingPathAsync(item.Id, renamed).ConfigureAwait(false);
        return item with { StagingPath = renamed };
    }

    /// <summary>
    /// Deletes the staging files that no item refers to: what a crash left behind, and the leftovers of finished imports.
    /// </summary>
    public async Task SweepAsync()
    {
        // A file is kept when the folder it lies in belongs to an item: the folder is the record of the item's copy, so a copy
        // that was renamed a moment before a kill is still safe. The folders of archives that are being unpacked belong to them.
        var items = await store.GetAllItemsAsync().ConfigureAwait(false);
        var referenced = items
            .Select(i => i.StagingPath)
            .OfType<string>()
            .Select(Path.GetDirectoryName)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        foreach (var item in items.Where(i => i.State == ImportItemState.Extracting))
        {
            referenced.Add(ArchiveFolder(item));
        }

        var root = Path.Combine(directories.StagingDirectory, "import");
        try
        {
            foreach (var file in files.EnumerateFiles(root).ToList())
            {
                if (Path.GetDirectoryName(file) is { } folder && !referenced.Contains(folder))
                {
                    logger.LogInformation("A leftover of staging is deleted: {Path}", file);
                    files.Delete(file);
                }
            }

            TrimEmptyFolders(root, keepRoot: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Staging could not be swept.");
        }
    }

    /// <summary>
    /// Removes the empty folders inside a folder, and the folder itself unless it is the root.
    /// </summary>
    public void TrimEmptyFolders(string folder, bool keepRoot = false)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }

            foreach (var directory in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            {
                files.DeleteDirectoryIfEmpty(directory);
            }

            if (!keepRoot)
            {
                files.DeleteDirectoryIfEmpty(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(exception, "{Path} could not be trimmed.", folder);
        }
    }

    public void Delete(ImportItem item)
    {
        if (item.StagingPath is not { } path)
        {
            return;
        }

        try
        {
            files.Delete(path);
            if (Path.GetDirectoryName(path) is { } folder && CollectionPaths.IsInside(folder, directories.StagingDirectory)
                && !string.Equals(folder, directories.StagingDirectory, StringComparison.Ordinal))
            {
                files.DeleteDirectoryIfEmpty(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "{Path} could not be deleted.", path);
        }
    }

    /// <summary>
    /// The finished copy in the folder of an item: its only file that is not a part file.
    /// </summary>
    private string? FindFinishedCopy(ImportItem item)
    {
        if (item.StagingPath is not { } path || Path.GetDirectoryName(path) is not { } folder)
        {
            return null;
        }

        var finished = files.EnumerateFiles(folder)
            .Where(f => !f.EndsWith(ImportIntake.PartSuffix, StringComparison.Ordinal))
            .ToList();
        return finished.Count == 1 ? finished[0] : null;
    }
}
