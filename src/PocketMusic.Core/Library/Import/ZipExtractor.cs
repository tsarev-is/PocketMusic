using System.Globalization;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// The limits of an archive (the numbers are part of the behaviour: a larger archive is refused whole).
/// </summary>
/// <param name="MaxEntries">
/// Most entries.
/// </param>
/// <param name="MaxTotalBytes">
/// Most unpacked bytes.
/// </param>
/// <param name="MaxRatio">
/// Most unpacked bytes per packed byte of one file.
/// </param>
/// <param name="RatioFloorBytes">
/// Files up to this size are not held to the ratio: small text files pack well and are harmless.
/// </param>
public sealed record ZipLimits(int MaxEntries, long MaxTotalBytes, int MaxRatio, long RatioFloorBytes)
{
    /// <summary>
    /// 2 000 entries, 8 GB, 20:1, ratio checked for files above 1 MB.
    /// </summary>
    public static ZipLimits Default { get; } = new(2000, 8L * 1024 * 1024 * 1024, 20, 64 * 1024);
}

/// <summary>
/// One entry of an archive after it was looked at.
/// </summary>
/// <param name="Name">
/// Name shown in the sheet (the file name without folders).
/// </param>
/// <param name="Path">
/// The unpacked file; <see langword="null"/> when nothing was kept.
/// </param>
/// <param name="Size">
/// Size of the unpacked file.
/// </param>
/// <param name="Kind">
/// Audio or image for a kept file.
/// </param>
/// <param name="State">
/// <see cref="ImportItemState.Staged"/> for a kept file, <see cref="ImportItemState.Skipped"/> or <see cref="ImportItemState.Failed"/> otherwise.
/// </param>
/// <param name="Reason">
/// Why the entry was left out.
/// </param>
public sealed record ZipEntryInfo(string Name, string? Path, long Size, ImportKind Kind, ImportItemState State, string? Reason);

/// <summary>
/// Result of unpacking an archive.
/// </summary>
/// <param name="FailureReason">
/// <see cref="ImportReasons"/> value when the archive as a whole was refused; <see langword="null"/> on success.
/// </param>
/// <param name="FailureDetail">
/// For <see cref="ImportReasons.NoSpace"/>: <c>needed/free</c> in bytes.
/// </param>
/// <param name="Entries">
/// The entries in the order of the archive; empty for a refused archive.
/// </param>
public sealed record ZipResult(string? FailureReason, string? FailureDetail, IReadOnlyList<ZipEntryInfo> Entries)
{
    /// <summary>
    /// Whether the archive was unpacked.
    /// </summary>
    public bool IsSuccess => FailureReason is null;
}

/// <summary>
/// Unpacks a ZIP archive that lies in staging, only into a folder of staging: entries with a root path, a drive letter or a
/// <c>..</c> segment are not unpacked, files are written flat as <c>NNNN-name</c>, only audio of M1 and images are kept, and the
/// number of entries, the unpacked size, the ratio of packing and the free space are watched while it runs.
/// </summary>
public sealed class ZipExtractor
{
    private static readonly string[] SkippedExtensions =
        [".txt", ".nfo", ".log", ".cue", ".pdf", ".m3u", ".m3u8", ".url", ".ini", ".db", ".md", ".html", ".htm", ".sfv", ".md5", ".doc", ".docx"];

    private static readonly string[] AudioExtensions = [".mp3", ".m4a", ".aac", ".flac", ".ogg", ".oga", ".opus", ".webm", ".mp4"];

    private static readonly string[] AudioLikeExtensions = [.. AudioExtensions, ".wma", ".wav", ".aiff", ".aif", ".alac", ".ape", ".wv", ".mka", ".mpc"];

    private readonly ImportTypeDetector _detector;
    private readonly IPublishFileSystem _files;
    private readonly ZipLimits _limits;
    private readonly ILogger<ZipExtractor> _logger;

    /// <summary>
    /// Creates the extractor.
    /// </summary>
    /// <param name="detector">
    /// Recognises what an unpacked file is.
    /// </param>
    /// <param name="files">
    /// File operations (free space, deletion).
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="limits">
    /// The limits; <see cref="ZipLimits.Default"/> when absent.
    /// </param>
    public ZipExtractor(ImportTypeDetector detector, IPublishFileSystem files, ILogger<ZipExtractor> logger, ZipLimits? limits = null)
    {
        _detector = detector;
        _files = files;
        _logger = logger;
        _limits = limits ?? ZipLimits.Default;
    }

    /// <summary>
    /// Unpacks the archive. On a refusal, a corrupt archive or a stop nothing stays in <paramref name="targetFolder"/>.
    /// </summary>
    /// <param name="zipPath">
    /// Absolute path of the archive in staging.
    /// </param>
    /// <param name="targetFolder">
    /// Absolute path of the folder in staging that takes the files.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the unpacking.
    /// </param>
    /// <returns>
    /// What was unpacked, or why the archive was refused.
    /// </returns>
    public ZipResult Extract(string zipPath, string targetFolder, CancellationToken cancellationToken = default)
    {
        try
        {
            using var stream = _files.OpenRead(zipPath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            return ExtractEntries(archive, targetFolder, cancellationToken);
        }
        catch (InvalidDataException exception)
        {
            _logger.LogWarning("{Code} The archive does not read: {Reason}", ImportReasons.ZipCorrupt, exception.Message);
            DeleteTree(targetFolder);
            return Refused(ImportReasons.ZipCorrupt);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            DeleteTree(targetFolder);
            if (exception is OperationCanceledException)
            {
                throw;
            }

            if (exception is IOException && !_files.FileExists(zipPath))
            {
                return Refused(ImportReasons.SourceMissing);
            }

            _logger.LogWarning("{Code} The archive could not be unpacked: {Reason}", ImportReasons.ZipCorrupt, exception.Message);
            return Refused(ImportReasons.ZipCorrupt);
        }
    }

    private ZipResult ExtractEntries(ZipArchive archive, string targetFolder, CancellationToken cancellationToken)
    {
        var entries = archive.Entries;
        if (entries.Count > _limits.MaxEntries)
        {
            _logger.LogInformation("{Code} The archive has {Count} entries.", ImportReasons.ZipLimits, entries.Count);
            return Refused(ImportReasons.ZipLimits);
        }

        if (entries.Any(e => e.IsEncrypted))
        {
            return Refused(ImportReasons.ZipEncrypted);
        }

        // The sum of the declared sizes cannot overflow: it stops growing at the limit.
        long declared = 0;
        foreach (var entry in entries)
        {
            declared = entry.Length > _limits.MaxTotalBytes - declared ? long.MaxValue : declared + entry.Length;
            if (declared == long.MaxValue)
            {
                break;
            }
        }

        if (declared > _limits.MaxTotalBytes)
        {
            _logger.LogInformation("{Code} The archive unpacks to {Bytes} bytes.", ImportReasons.ZipLimits, declared);
            return Refused(ImportReasons.ZipLimits);
        }

        // The ratio of every entry that is going to be unpacked is checked from its header, before any byte is written; the actual
        // bytes are checked again while they are read. Entries that are skipped are never read, so their sizes cost nothing.
        foreach (var entry in entries)
        {
            if (WillBeUnpacked(entry) && BreaksRatio(entry, entry.Length))
            {
                _logger.LogInformation("{Code} An entry of the archive claims a ratio past the limit.", ImportReasons.ZipLimits);
                return Refused(ImportReasons.ZipLimits);
            }
        }

        // Unpacked files wait in staging together until they are published one by one, and the publication of the largest needs room
        // for its copy; the reserve is the larger of 256 MB and 5 % of what is free.
        var free = _files.GetFreeSpace(targetFolder);
        var needed = declared + entries.Select(e => e.Length).DefaultIfEmpty(0).Max() + Math.Max(256L * 1024 * 1024, free / 20);
        if (free < needed)
        {
            return new ZipResult(ImportReasons.NoSpace, string.Create(CultureInfo.InvariantCulture, $"{needed}/{free}"), []);
        }

        var result = new List<ZipEntryInfo>();
        long actualTotal = 0;
        var sequence = 0;
        try
        {
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || entry.Name.Length == 0)
                {
                    continue;
                }

                var info = ExtractEntry(entry, targetFolder, ++sequence, ref actualTotal, cancellationToken);
                if (info is null)
                {
                    DeleteTree(targetFolder);
                    return Refused(ImportReasons.ZipLimits);
                }

                result.Add(info);
            }
        }
        catch
        {
            DeleteTree(targetFolder);
            throw;
        }

        return new ZipResult(null, null, result);
    }

    /// <summary>
    /// Unpacks one entry; <see langword="null"/> means that a limit was broken and the archive must be refused.
    /// </summary>
    private ZipEntryInfo? ExtractEntry(ZipArchiveEntry entry, string targetFolder, int sequence, ref long actualTotal, CancellationToken cancellationToken)
    {
        var name = entry.FullName.Replace('\\', '/');
        var shortName = name[(name.LastIndexOf('/') + 1)..];
        if (!IsSafe(name))
        {
            _logger.LogWarning("{Code} Entry with an unsafe path is not unpacked.", ImportReasons.UnsafePath);
            return Skipped(shortName, ImportReasons.UnsafePath);
        }

        var extension = Path.GetExtension(shortName).ToLowerInvariant();
        if (SkippedExtensions.Contains(extension))
        {
            return Skipped(shortName, ImportReasons.NotAudio);
        }

        if (extension == ".zip")
        {
            return Skipped(shortName, ImportReasons.NestedArchive);
        }

        var path = Path.Combine(
            targetFolder,
            sequence.ToString("D4", CultureInfo.InvariantCulture) + "-" + LibraryLayout.SanitizeComponent(Path.GetFileNameWithoutExtension(shortName), extension.Length > 8 ? string.Empty : extension));
        Directory.CreateDirectory(targetFolder);
        long written = 0;
        uint crc = 0;
        using (var input = entry.Open())
        using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
        {
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                written += read;
                actualTotal += read;
                crc = Crc32Of(crc, buffer.AsSpan(0, read));
                if (written > entry.Length || actualTotal > _limits.MaxTotalBytes || BreaksRatio(entry, written))
                {
                    _logger.LogWarning("{Code} The archive unpacks past its limits.", ImportReasons.ZipLimits);
                    return null;
                }

                output.Write(buffer, 0, read);
            }

            output.Flush(flushToDisk: true);
        }

        // The decompressor does not check what it read: the length and the CRC of the header are compared here. An entry that
        // reads without an error and is still not what the archive says makes the whole archive damaged.
        if (written != entry.Length || crc != entry.Crc32)
        {
            throw new InvalidDataException("The entry does not match its length or CRC: " + shortName);
        }

        var type = _detector.Detect(path);
        if (type.Kind == ImportKind.Zip)
        {
            DeleteQuietly(path);
            return Skipped(shortName, ImportReasons.NestedArchive);
        }

        if (type.Kind == ImportKind.Audio)
        {
            return new ZipEntryInfo(shortName, path, written, ImportKind.Audio, ImportItemState.Staged, null);
        }

        if (type.Kind == ImportKind.Image && type.ImageExtension is not null)
        {
            return new ZipEntryInfo(shortName, path, written, ImportKind.Image, ImportItemState.Staged, null);
        }

        DeleteQuietly(path);
        if (type.Reason == ImportReasons.Unreadable && AudioExtensions.Contains(extension))
        {
            // It says it is audio and it is not readable: that is worth telling, unlike a stray file.
            return new ZipEntryInfo(shortName, null, written, ImportKind.Audio, ImportItemState.Failed, ImportReasons.Unreadable);
        }

        if (type.Reason == ImportReasons.UnsupportedFormat && AudioLikeExtensions.Contains(extension))
        {
            // Music in a format the app does not take (WMA, WAV): the owner is told, unlike for a stray file.
            return Skipped(shortName, ImportReasons.UnsupportedFormat);
        }

        return Skipped(shortName, ImportReasons.NotAudio);
    }

    private bool BreaksRatio(ZipArchiveEntry entry, long written)
    {
        if (written <= _limits.RatioFloorBytes)
        {
            return false;
        }

        return ExceedsRatio(_limits, entry.CompressedLength, written);
    }

    /// <summary>
    /// Whether an entry path leaves the archive: a root path, a drive letter or a <c>..</c> segment.
    /// </summary>
    /// <param name="name">
    /// The entry name with slashes.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the path must not be followed.
    /// </returns>
    public static bool IsUnsafePath(string name)
    {
        var normalized = name.Replace('\\', '/');
        if (normalized.StartsWith('/') || (normalized.Length >= 2 && normalized[1] == ':'))
        {
            return true;
        }

        return normalized.Split('/').Any(segment => segment == "..");
    }

    /// <summary>
    /// Whether unpacked bytes of one entry pass the compression ratio. Files up to the floor are not held to it.
    /// </summary>
    /// <param name="limits">
    /// The limits shared with audio archives.
    /// </param>
    /// <param name="compressedLength">
    /// Packed size of the entry.
    /// </param>
    /// <param name="written">
    /// Unpacked bytes seen so far.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the entry is past the ratio.
    /// </returns>
    public static bool ExceedsRatio(ZipLimits limits, long compressedLength, long written)
    {
        if (written <= limits.RatioFloorBytes)
        {
            return false;
        }

        var packed = Math.Max(1, compressedLength);
        return written > (long)limits.MaxRatio * packed;
    }

    /// <summary>
    /// Checks an archive before it is read: entry count, encryption, declared size and ratio. When
    /// <paramref name="unsafePathIsFatal"/> is set, a path with <c>..</c> or an absolute path refuses the whole archive.
    /// </summary>
    /// <param name="archive">
    /// An open archive.
    /// </param>
    /// <param name="limits">
    /// The limits; <see cref="ZipLimits.Default"/> when absent.
    /// </param>
    /// <param name="unsafePathIsFatal">
    /// History exports stop on an unsafe path. Audio archives skip that entry instead.
    /// </param>
    /// <returns>
    /// An <see cref="ImportReasons"/> code, or <see langword="null"/> when the archive may be read.
    /// </returns>
    public static string? RefuseArchive(ZipArchive archive, ZipLimits? limits = null, bool unsafePathIsFatal = false)
    {
        limits ??= ZipLimits.Default;
        var entries = archive.Entries;
        if (entries.Count > limits.MaxEntries)
        {
            return ImportReasons.ZipLimits;
        }

        if (entries.Any(e => e.IsEncrypted))
        {
            return ImportReasons.ZipEncrypted;
        }

        long declared = 0;
        foreach (var entry in entries)
        {
            if (unsafePathIsFatal && IsUnsafePath(entry.FullName.Replace('\\', '/')))
            {
                return ImportReasons.UnsafePath;
            }

            declared = entry.Length > limits.MaxTotalBytes - declared ? long.MaxValue : declared + entry.Length;
            if (declared == long.MaxValue || declared > limits.MaxTotalBytes)
            {
                return ImportReasons.ZipLimits;
            }

            if (entry.Name.Length > 0 && ExceedsRatio(limits, entry.CompressedLength, entry.Length))
            {
                return ImportReasons.ZipLimits;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the entry is read and written at all: a folder, an unsafe path, a text file or a nested archive is not.
    /// </summary>
    private static bool WillBeUnpacked(ZipArchiveEntry entry)
    {
        if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || entry.Name.Length == 0)
        {
            return false;
        }

        var name = entry.FullName.Replace('\\', '/');
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return IsSafe(name) && !SkippedExtensions.Contains(extension) && extension != ".zip";
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }

    internal static uint Crc32Of(uint previous, ReadOnlySpan<byte> data)
    {
        var crc = ~previous;
        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static bool IsSafe(string name)
    {
        return !IsUnsafePath(name);
    }

    private static ZipEntryInfo Skipped(string name, string reason)
    {
        return new ZipEntryInfo(name, null, 0, ImportKind.Other, ImportItemState.Skipped, reason);
    }

    private static ZipResult Refused(string reason)
    {
        return new ZipResult(reason, null, []);
    }

    /// <summary>
    /// Deletes a folder with everything in it.
    /// </summary>
    /// <param name="folder">
    /// Absolute path of a folder of staging.
    /// </param>
    internal void DeleteTree(string folder)
    {
        try
        {
            foreach (var file in _files.EnumerateFiles(folder).ToList())
            {
                _files.Delete(file);
            }

            if (Directory.Exists(folder))
            {
                foreach (var directory in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                {
                    _files.DeleteDirectoryIfEmpty(directory);
                }

                _files.DeleteDirectoryIfEmpty(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "{Path} could not be deleted.", folder);
        }
    }

    private void DeleteQuietly(string path)
    {
        try
        {
            _files.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "{Path} could not be deleted.", path);
        }
    }
}
