using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace PocketMusic.Core.Extractor;

internal interface IPythonPrefixFiles
{
    IEnumerable<string> Directories(string path);
    void CreateDirectory(string path);
    void DeleteDirectory(string path);
    void MoveDirectory(string source, string destination);
    void DeleteFile(string path);
    long FileLength(string path);
    Stream Read(string path);
    Stream Create(string path);
    string? ReadLink(string path);
    void CreateLink(string path, string target);
    long AvailableBytes();
}

internal sealed class PythonPrefixInstaller(IPythonPrefixFiles files, string root, string apkKey, Func<Stream> openArchive, TimeProvider? time = null)
{
    // Hashing all of Python takes a while on a phone, and most failed commands are not its fault.
    private static readonly TimeSpan HashInterval = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private long? _hashed;
    private const string StaticArchive = "usr/lib/quickjs/libquickjs.a";
    private string Target => Path.Combine(root, apkKey);

    public void EnsureReady(CancellationToken cancellationToken)
    {
        var target = Target;
        var temporary = target + ".tmp";
        files.CreateDirectory(root);
        var directories = files.Directories(root);
        foreach (var directory in directories)
        {
            if (directory != target)
                files.DeleteDirectory(directory);
        }

        // A completed installation can be checked with metadata reads alone.
        if (CheckInventory(verifyHashes: false, cancellationToken))
            return;

        if (directories.Contains(target))
            files.DeleteDirectory(target);

        using var archive = new ZipArchive(openArchive(), ZipArchiveMode.Read);
        var entries = archive.Entries.Where(entry => entry.Name.Length != 0 && entry.FullName != StaticArchive).ToArray();

        // Reserve a block per file in addition to the payload, including links and the completion inventory.
        if (files.AvailableBytes() < entries.Sum(entry => entry.Length + 4096))
            throw new ExtractorInsufficientStorageException();

        var installed = false;
        try
        {
            files.CreateDirectory(temporary);
            var inventory = new List<PythonPrefixEntry>(entries.Length);
            foreach (var entry in entries.Where(entry => !IsLink(entry)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = SafePath(temporary, entry.FullName);
                files.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var input = entry.Open())
                using (var output = files.Create(path))
                    input.CopyTo(output);

                using var extracted = files.Read(path);
                inventory.Add(new PythonPrefixEntry(entry.FullName, entry.Length, Convert.ToHexString(SHA256.HashData(extracted)), null));
            }

            // Create links after files, so extraction never follows an archive-created link when writing.
            foreach (var entry in entries.Where(IsLink))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = SafePath(temporary, entry.FullName);
                var link = ReadLink(entry);
                SafePath(temporary, Path.Combine(Path.GetDirectoryName(entry.FullName)!, link));
                files.CreateDirectory(Path.GetDirectoryName(path)!);
                files.CreateLink(path, link);
                inventory.Add(new PythonPrefixEntry(entry.FullName, 0, null, link));
            }

            using (var marker = files.Create(Path.Combine(temporary, "complete")))
            {
                JsonSerializer.Serialize(marker, new PythonPrefixInventory(apkKey, inventory.ToArray()),
                    ExtractorJsonContext.Default.PythonPrefixInventory);
            }

            cancellationToken.ThrowIfCancellationRequested();
            files.MoveDirectory(temporary, target);
            installed = true;
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) == 28)
        {
            throw new ExtractorInsufficientStorageException();
        }
        finally
        {
            if (!installed)
                DeleteUnfinished(temporary);
        }
    }

    // A half-extracted copy must not go on taking the space that has just run out.
    private void DeleteUnfinished(string temporary)
    {
        try
        {
            if (files.Directories(root).Contains(temporary))
                files.DeleteDirectory(temporary);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next preparation deletes it.
        }
    }

    public bool IsIntact(CancellationToken cancellationToken)
    {
        if (_hashed is { } hashed && _clock.GetElapsedTime(hashed) < HashInterval)
            return CheckInventory(verifyHashes: false, cancellationToken);
        if (!CheckInventory(verifyHashes: true, cancellationToken))
            return false;
        _hashed = _clock.GetTimestamp();
        return true;
    }

    public void Invalidate()
    {
        _hashed = null;
        files.DeleteFile(Path.Combine(Target, "complete"));
    }

    private bool CheckInventory(bool verifyHashes, CancellationToken cancellationToken)
    {
        try
        {
            var target = Target;
            using var marker = files.Read(Path.Combine(target, "complete"));
            var inventory = JsonSerializer.Deserialize(marker, ExtractorJsonContext.Default.PythonPrefixInventory);
            if (inventory?.Apk != apkKey || inventory.Entries is not { Length: > 0 })
                return false;

            foreach (var entry in inventory.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Path))
                    return false;

                var path = SafePath(target, entry.Path);
                if (entry.Link is { } link)
                {
                    if (files.ReadLink(path) != link)
                        return false;
                    continue;
                }

                if (entry.Sha256 is not { Length: 64 } || files.FileLength(path) != entry.Length)
                    return false;

                if (verifyHashes)
                {
                    using var input = files.Read(path);
                    if (entry.Sha256 != Convert.ToHexString(SHA256.HashData(input)))
                        return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool IsLink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    private static string ReadLink(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open());
        var link = reader.ReadToEnd();
        if (Path.IsPathRooted(link))
            throw new InvalidDataException("A Python prefix link must be relative.");
        return link;
    }

    private static string SafePath(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("A Python prefix entry points outside the installation.");
        return path;
    }
}

internal sealed record PythonPrefixInventory(string Apk, PythonPrefixEntry[] Entries);
internal sealed record PythonPrefixEntry(string Path, long Length, string? Sha256, string? Link);
