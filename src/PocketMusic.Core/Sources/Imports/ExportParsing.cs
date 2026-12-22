using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PocketMusic.Core.Library.Import;

namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Reads an export on the phone: a ZIP through the same limits as an audio archive, then JSON, CSV, M3U or text.
/// Nothing is written and no request leaves the phone.
/// </summary>
public static class ExportReader
{
    private static readonly Encoding Cp1251 = CreateCp1251();

    /// <summary>
    /// Reads a file. A ZIP is recognised from its entries; anything else from the name and the contents.
    /// </summary>
    /// <param name="path">
    /// The file. It is hashed and read, and it is not copied.
    /// </param>
    /// <param name="columns">
    /// Columns the owner picked for a CSV whose headers were not recognised.
    /// </param>
    /// <param name="progress">
    /// Record counts while a large history is read.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the read. Nothing is written either way.
    /// </param>
    /// <returns>
    /// The records that were kept.
    /// </returns>
    public static Task<ParsedExport> ReadAsync(string path, CsvColumnChoice? columns, IProgress<ParseProgress>? progress, CancellationToken cancellationToken)
    {
        return ReadAsync(path, null, columns, progress, cancellationToken);
    }

    /// <summary>
    /// Reads a file, using <paramref name="displayName"/> for playlist titles and format detection.
    /// </summary>
    /// <param name="path">
    /// The file. It is hashed and read, and it is not copied.
    /// </param>
    /// <param name="displayName">
    /// The name the provider gave the file. The path's own name is used when this is empty.
    /// </param>
    /// <param name="columns">
    /// Columns the owner picked for a CSV whose headers were not recognised.
    /// </param>
    /// <param name="progress">
    /// Record counts while a large history is read.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the read. Nothing is written either way.
    /// </param>
    /// <returns>
    /// The records that were kept.
    /// </returns>
    public static async Task<ParsedExport> ReadAsync(string path, string? displayName, CsvColumnChoice? columns, IProgress<ParseProgress>? progress, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
        file.Position = 0;
        var name = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(path) : displayName;
        ParsedExport export;
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            export = await ReadZipAsync(file, columns, progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            export = await ReadOneAsync(file, name, columns, file.Length, progress, cancellationToken).ConfigureAwait(false);
        }

        return new ParsedExport(export.Kind, export.Problem)
        {
            Playlists = export.Playlists,
            Loved = export.Loved,
            Listens = export.Listens,
            UnrecognizedLines = export.UnrecognizedLines,
            HtmlHistory = export.HtmlHistory,
            NeedsColumnChoice = export.NeedsColumnChoice,
            Headers = export.Headers,
            SampleRows = export.SampleRows,
            FileHash = hash,
            Recognized = export.Recognized,
        };
    }

    /// <summary>
    /// Whether a shared file should open the history import rather than the audio import.
    /// A ZIP is an export only when its entries are a known export; an audio archive is left to the audio import.
    /// </summary>
    /// <param name="path">
    /// A local copy of the shared file.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the history screen should open.
    /// </returns>
    public static bool IsHistoryFile(string path)
    {
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(name);
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".csv", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var stream = File.OpenRead(path);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            var kind = ExportArchive.Recognize(archive.Entries.Select(entry => entry.FullName));
            // Refused exports also belong to the import screen, which explains the refusal.
            var refused = kind == ExportArchiveKind.VkArchive
                ? ExportArchive.Refused(archive, kind)
                : ZipExtractor.RefuseArchive(archive, unsafePathIsFatal: true) is not null;
            return refused || kind != ExportArchiveKind.Unknown;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static async Task<ParsedExport> ReadZipAsync(Stream stream, CsvColumnChoice? columns, IProgress<ParseProgress>? progress, CancellationToken cancellationToken)
    {
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException)
        {
            return new ParsedExport(ExportKind.Spotify, ExportProblem.Corrupt);
        }

        using (archive)
        {
            var kind = ExportArchive.Recognize(archive.Entries.Select(entry => entry.FullName));
            if (kind == ExportArchiveKind.VkArchive)
                return new ParsedExport(ExportKind.VkArchive, ExportArchive.Refused(archive, kind) ? ExportProblem.Unsafe : ExportProblem.VkNoHistory);
            var refusal = ZipExtractor.RefuseArchive(archive, unsafePathIsFatal: true);
            if (refusal is not null)
            {
                return new ParsedExport(ExportKind.Spotify, refusal == ImportReasons.ZipCorrupt ? ExportProblem.Corrupt : ExportProblem.Unsafe);
            }

            var builder = new ExportBuilder();
            var isTakeout = kind == ExportArchiveKind.Takeout;
            if (isTakeout)
            {
                var library = await ExportArchive.ReadArchiveEntriesAsync(archive, null, cancellationToken).ConfigureAwait(false);
                if (library.Problem != ExportProblem.None)
                    return new ParsedExport(ExportKind.YouTubeMusic, library.Problem);
                builder.SawTakeout = true;
                builder.Playlists.AddRange(library.Playlists.Where(playlist => playlist.Tracks.Count > 0));
                builder.Loved.AddRange(library.SavedTracks);
            }
            long done = 0;
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Name.Length == 0 || entry.FullName.EndsWith('/') ||
                    isTakeout && ExportArchive.IsTakeoutLibraryEntry(entry.FullName))
                {
                    continue;
                }

                if (ZipExtractor.IsUnsafePath(entry.FullName))
                {
                    return new ParsedExport(ExportKind.Spotify, ExportProblem.Unsafe);
                }

                await using var limited = new LimitedEntryStream(entry.Open(), entry, ZipLimits.Default);
                IProgress<ParseProgress>? entryProgress = progress is null
                    ? null
                    : new EntryProgress(progress, done);
                var one = await ReadOneAsync(limited, entry.FullName, columns, entry.Length, entryProgress, cancellationToken).ConfigureAwait(false);
                if (limited.BrokeLimit)
                {
                    return new ParsedExport(builder.Kind, ExportProblem.Unsafe);
                }

                if (one.Problem == ExportProblem.Corrupt)
                {
                    return new ParsedExport(builder.Kind, ExportProblem.Corrupt);
                }

                builder.Absorb(one);
                done += one.Listens.Count + one.Loved.Count + one.Playlists.Sum(p => p.Tracks.Count);
                var estimate = entry.Length > 0 && limited.ReadBytes > 0
                    ? Math.Max(done, (long)(done * (double)entry.Length / limited.ReadBytes))
                    : done;
                progress?.Report(new ParseProgress(done, estimate));
            }

            builder.FillTakeoutTitles();
            if (!builder.Recognised)
            {
                return new ParsedExport(ExportKind.Spotify, ExportProblem.Unrecognized) { HtmlHistory = builder.HtmlHistory };
            }

            return builder.ToExport();
        }
    }

    private sealed class EntryProgress(IProgress<ParseProgress> progress, long completedEntries) : IProgress<ParseProgress>
    {
        public void Report(ParseProgress update)
        {
            var done = completedEntries + update.Done;
            progress.Report(new ParseProgress(done, Math.Max(completedEntries + update.EstimatedTotal, done)));
        }
    }

    private static async Task<ParsedExport> ReadOneAsync(Stream stream, string name, CsvColumnChoice? columns, long length, IProgress<ParseProgress>? progress, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(name);
        if (extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase))
        {
            var html = name.Contains("watch-history", StringComparison.OrdinalIgnoreCase)
                || name.Contains("YouTube and YouTube Music", StringComparison.OrdinalIgnoreCase);
            return new ParsedExport(ExportKind.YouTubeMusic, html ? ExportProblem.None : ExportProblem.Unrecognized) { HtmlHistory = html, Recognized = html };
        }

        if (extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase) || extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var text = await ReadTextAsync(stream, preferCp1251: extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase), cancellationToken).ConfigureAwait(false);
            return ListParsers.ReadM3u(text, Path.GetFileNameWithoutExtension(name));
        }

        if (extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            var text = await ReadTextAsync(stream, preferCp1251: true, cancellationToken).ConfigureAwait(false);
            var normalised = name.Replace('\\', '/');
            if (normalised.Contains("YouTube and YouTube Music/playlists/", StringComparison.OrdinalIgnoreCase))
            {
                return ListParsers.ReadTakeoutPlaylist(text, Path.GetFileNameWithoutExtension(name));
            }

            return ListParsers.ReadCsv(text, Path.GetFileNameWithoutExtension(name), columns);
        }

        if (extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            var text = await ReadTextAsync(stream, preferCp1251: true, cancellationToken).ConfigureAwait(false);
            return ListParsers.ReadText(text, Path.GetFileNameWithoutExtension(name));
        }

        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase) || extension.Length == 0)
        {
            return await JsonExports.ReadAsync(stream, name, length, progress, cancellationToken).ConfigureAwait(false);
        }

        return new ParsedExport(ExportKind.Spotify, ExportProblem.Unrecognized);
    }

    private static async Task<string> ReadTextAsync(Stream stream, bool preferCp1251, CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return ExportEncoding.Decode(memory.ToArray(), preferCp1251);
    }

    private static Encoding CreateCp1251()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1251);
    }

    internal static Encoding Windows1251 => Cp1251;
}

internal sealed class ExportBuilder
{
    public ExportKind Kind { get; set; } = ExportKind.Spotify;

    public bool SawSpotify { get; set; }

    public bool SawExtended { get; set; }

    public bool SawTakeout { get; set; }

    public bool SawList { get; set; }

    public bool HtmlHistory { get; set; }

    public bool NeedsColumnChoice { get; set; }

    public int Unrecognized { get; set; }

    public List<ExportPlaylist> Playlists { get; } = [];

    public List<ExportTrack> Loved { get; } = [];

    public List<ExportListen> Listens { get; } = [];

    public List<string> Headers { get; } = [];

    public List<string[]> Samples { get; } = [];

    public bool Recognised => SawSpotify || SawExtended || SawTakeout || SawList || HtmlHistory || NeedsColumnChoice;

    public void Absorb(ParsedExport export)
    {
        if (export.Problem != ExportProblem.None)
        {
            return;
        }

        Playlists.AddRange(export.Playlists);
        Loved.AddRange(export.Loved);
        Listens.AddRange(export.Listens);
        Unrecognized += export.UnrecognizedLines;
        HtmlHistory |= export.HtmlHistory;
        NeedsColumnChoice |= export.NeedsColumnChoice;
        if (export.Headers.Count > 0)
        {
            Headers.AddRange(export.Headers);
            Samples.AddRange(export.SampleRows);
        }

        switch (export.Kind)
        {
            case ExportKind.Spotify when export.Recognized || export.Playlists.Count > 0 || export.Loved.Count > 0 || export.Listens.Count > 0:
                SawSpotify = true;
                break;
            case ExportKind.SpotifyExtended when export.Recognized || export.Listens.Count > 0:
                SawExtended = true;
                break;
            case ExportKind.YouTubeMusic:
                if (export.Recognized || export.Playlists.Count > 0 || export.Listens.Count > 0 || export.HtmlHistory)
                {
                    SawTakeout = true;
                }

                break;
            case ExportKind.M3u:
            case ExportKind.Csv:
            case ExportKind.Text:
                if (export.Recognized || export.Playlists.Count > 0 || export.Listens.Count > 0 || export.NeedsColumnChoice)
                {
                    SawList = true;
                    Kind = export.Kind;
                }

                break;
        }
    }

    public void FillTakeoutTitles()
    {
        var titles = new Dictionary<string, (string Artist, string Title)>(StringComparer.Ordinal);
        foreach (var listen in Listens)
        {
            if (listen.VideoId is { Length: > 0 } id && listen.Title.Length > 0)
            {
                titles.TryAdd(id, (listen.Artist, listen.Title));
            }
        }

        if (titles.Count == 0)
        {
            return;
        }

        for (var i = 0; i < Playlists.Count; i++)
        {
            var playlist = Playlists[i];
            var tracks = new List<ExportTrack>(playlist.Tracks.Count);
            var changed = false;
            foreach (var track in playlist.Tracks)
            {
                if (track.VideoId is { Length: > 0 } id && track.Title.Length == 0 && titles.TryGetValue(id, out var known))
                {
                    tracks.Add(track with { Artist = known.Artist, Title = known.Title });
                    changed = true;
                }
                else
                {
                    tracks.Add(track);
                }
            }

            if (changed)
            {
                Playlists[i] = playlist with { Tracks = tracks };
            }
        }
    }

    public ParsedExport ToExport()
    {
        var kind = SawTakeout && !SawSpotify && !SawExtended
            ? ExportKind.YouTubeMusic
            : SawExtended && !SawSpotify
                ? ExportKind.SpotifyExtended
                : SawList && !SawSpotify && !SawExtended && !SawTakeout
                    ? Kind
                    : ExportKind.Spotify;
        return new ParsedExport(kind, ExportProblem.None)
        {
            Playlists = Playlists,
            Loved = Loved,
            Listens = Listens,
            UnrecognizedLines = Unrecognized,
            HtmlHistory = HtmlHistory,
            NeedsColumnChoice = NeedsColumnChoice,
            Headers = Headers,
            SampleRows = Samples,
        };
    }
}

internal static class ExportEncoding
{
    public static (string Text, string EncodingName) DecodePage(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.Unicode.Preamble))
            return (Encoding.Unicode.GetString(bytes[2..]), "UTF-16LE");
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble))
            return (Encoding.BigEndianUnicode.GetString(bytes[2..]), "UTF-16BE");
        if (bytes.StartsWith(Encoding.UTF8.Preamble))
            return (Encoding.UTF8.GetString(bytes[3..]), "UTF-8");

        // A declaration breaks ties for ASCII. Non-ASCII bytes take precedence over a stale meta tag.
        var header = Encoding.ASCII.GetString(bytes[..Math.Min(bytes.Length, 2048)]);
        var cp = System.Text.RegularExpressions.Regex.IsMatch(header,
            """(?i)<meta\b[^>]*\bcharset\s*=\s*['"]?\s*(?:windows-|cp)1251\b""");
        if (System.Text.Unicode.Utf8.IsValid(bytes) && (!cp || !Ascii.IsValid(bytes)))
            return (Encoding.UTF8.GetString(bytes), "UTF-8");
        return (ExportReader.Windows1251.GetString(bytes), "windows-1251");
    }

    public static string Decode(byte[] bytes, bool preferCp1251)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes.AsSpan(3));
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes.AsSpan(2));
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes.AsSpan(2));
        }

        if (!preferCp1251 || IsUtf8(bytes))
        {
            return Encoding.UTF8.GetString(bytes);
        }

        return ExportReader.Windows1251.GetString(bytes);
    }

    private static bool IsUtf8(byte[] bytes)
    {
        try
        {
            var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            strict.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}

/// <summary>
/// A stream that stops when an entry breaks the archive limits while it is read.
/// </summary>
internal sealed class LimitedEntryStream : Stream
{
    private readonly Stream _inner;
    private readonly ZipArchiveEntry _entry;
    private readonly ZipLimits _limits;
    private long _read;

    public LimitedEntryStream(Stream inner, ZipArchiveEntry entry, ZipLimits limits)
    {
        _inner = inner;
        _entry = entry;
        _limits = limits;
    }

    public long ReadBytes => _read;

    internal bool Complete(ReadOnlySpan<byte> bytes) =>
        bytes.Length == _entry.Length && ZipExtractor.Crc32Of(0, bytes) == _entry.Crc32;

    public bool BrokeLimit { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (BrokeLimit || count <= 0)
        {
            return 0;
        }

        var n = _inner.Read(buffer, offset, count);
        Note(n);
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (BrokeLimit || buffer.Length == 0)
        {
            return 0;
        }

        var n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Note(n);
        return n;
    }

    private void Note(int n)
    {
        _read += n;
        if (_read > _limits.MaxTotalBytes || ZipExtractor.ExceedsRatio(_limits, _entry.CompressedLength, _read) || _read > _entry.Length)
        {
            BrokeLimit = true;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();
        base.Dispose(disposing);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
