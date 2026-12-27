using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using ATL;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Worker;
using Microsoft.Extensions.Logging;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// Reads tags and technical data with ATL (<c>z440.atl.core</c>) from a file whose container <see cref="ContainerSniffer"/>
/// recognised. The file is opened read-only.
/// </summary>
public sealed class TagReader
{
    private static readonly Lock SettingsLock = new();

    // Set by ATL when the tag holds only a year; not public, and not reliable for MP3 (Id3Probe covers MP3).
    private static readonly FieldInfo? YearExplicit = typeof(Track).GetField("isYearExplicit", BindingFlags.NonPublic | BindingFlags.Instance);
    private static bool _configured;

    private readonly Platform.IPublishFileSystem _files;
    private readonly ILogger<TagReader> _logger;
    private readonly IFileFacts? _elsewhere;
    private long _reads;

    /// <summary>
    /// Creates the reader.
    /// </summary>
    /// <param name="logger">
    /// Logger.
    /// </param>
    /// <param name="files">
    /// The file system.
    /// </param>
    /// <param name="elsewhere">
    /// Reads the files instead of this process, on a system that has a worker.
    /// </param>
    public TagReader(ILogger<TagReader> logger, Platform.IPublishFileSystem files, IFileFacts? elsewhere = null)
    {
        _logger = logger;
        _elsewhere = elsewhere;
        _files = files;
        OpenFile = _files.OpenRead;
        Configure();
    }

    /// <summary>
    /// How many times this reader has opened a file for its tags.
    /// </summary>
    public long ReadCount => Interlocked.Read(ref _reads);

    /// <summary>
    /// Reads the tags of a file.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <param name="sniff">
    /// The supported container the file has.
    /// </param>
    /// <returns>
    /// The snapshot; when the tags do not parse, a snapshot without tags whose <see cref="TagSnapshot.ProblemCode"/> is
    /// <see cref="LibraryCodes.TagsUnreadable"/>, with whatever technical data could be read.
    /// </returns>
    public TagSnapshot Read(string path, SniffResult sniff)
    {
        return Read(path, sniff, withArtwork: true);
    }

    /// <summary>
    /// Reads the tags of a file, with or without its embedded cover.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <param name="sniff">
    /// The supported container the file has.
    /// </param>
    /// <param name="withArtwork">
    /// Whether the embedded cover is decoded and hashed; the tag facts of untagged compilations do not need it.
    /// </param>
    /// <returns>
    /// The snapshot, as <see cref="Read(string, SniffResult)"/>; <see cref="TagSnapshot.Artwork"/> is empty without the cover.
    /// </returns>
    public TagSnapshot Read(string path, SniffResult sniff, bool withArtwork)
    {
        Interlocked.Increment(ref _reads);
        if (_elsewhere is not null)
        {
            return _elsewhere.Read(path, sniff, withArtwork);
        }

        using var stream = new WatchedStream(OpenFile(path));
        var tags = Read(stream, sniff, path, withArtwork);

        // The parser may swallow a failed read and give partial or no tags: what the file said is not known then.
        return stream.Failed ? tags with { ReadInterrupted = true } : tags;
    }

    /// <summary>
    /// Opens a file for its tags; tests replace it to make a read fail.
    /// </summary>
    internal Func<string, Stream> OpenFile { get; set; }

    /// <summary>
    /// Reads the embedded picture with the given SHA-256 from a file.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the audio file.
    /// </param>
    /// <param name="sha256">
    /// SHA-256 of the wanted picture.
    /// </param>
    /// <returns>
    /// The picture bytes, or <see langword="null"/> when the file no longer has it.
    /// </returns>
    public byte[]? ReadPicture(string path, string sha256)
    {
        if (_elsewhere is not null)
        {
            return _elsewhere.ReadPicture(path, sha256);
        }

        try
        {
            var sniff = Sniff(path);
            if (sniff.Status != SniffStatus.Supported)
            {
                return null;
            }

            using var stream = OpenFile(path);
            var track = new Track(stream, sniff.MimeType);
            return track.EmbeddedPictures
                .Select(p => p.PictureData)
                .FirstOrDefault(data => data is { Length: > 0 } && Convert.ToHexStringLower(SHA256.HashData(data)) == sha256);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "Embedded picture of {Path} could not be read.", path);
            return null;
        }
    }

    /// <summary>
    /// Recognises the container and codec of a file.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <returns>
    /// The result, as <see cref="ContainerSniffer.Sniff(string, Func{string, Stream})"/>.
    /// </returns>
    public SniffResult Sniff(string path) => _elsewhere?.Sniff(path) ?? ContainerSniffer.Sniff(path, _files.OpenRead);

    /// <summary>
    /// Computes the SHA-256 of a file where its tags are read.
    /// </summary>
    /// <param name="files">
    /// The file system of the caller, for a system without a worker.
    /// </param>
    /// <param name="path">
    /// Absolute path of the file.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up the wait for the worker.
    /// </param>
    /// <returns>
    /// The hash in lowercase hex.
    /// </returns>
    internal string Hash(Platform.IPublishFileSystem files, string path, CancellationToken cancellationToken = default) =>
        _elsewhere?.Hash(path, cancellationToken) ?? files.ComputeSha256(path);

    private TagSnapshot Read(Stream stream, SniffResult sniff, string path, bool withArtwork)
    {
        Id3Info? id3 = null;
        if (sniff.Container == ContainerKind.Mp3)
        {
            try
            {
                id3 = Id3Probe.Probe(stream);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not IOException)
            {
                // A tag block the probe cannot walk is a damaged tag, never a reason to stop the scan.
                _logger.LogDebug(exception, "ID3 probe failed: {Path}", path);
                id3 = new Id3Info { HasV2 = true, IsCorrupt = true };
            }

            stream.Position = 0;
        }

        var webmDuration = sniff.Container == ContainerKind.WebM ? MatroskaIndex.DurationMs(stream) : null;
        stream.Position = 0;
        Track track;
        try
        {
            track = new Track(stream, sniff.MimeType);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("{Code} Tags do not parse ({Reason}): {Path}", LibraryCodes.TagsUnreadable, exception.Message, path);
            return TagSnapshot.Empty with { ProblemCode = LibraryCodes.TagsUnreadable, SampleRate = sniff.SampleRate, Channels = sniff.Channels };
        }

        var technical = ReadTechnical(track, sniff, stream);
        if (webmDuration is { } duration)
        {
            // File size over segment duration is the average rate of the audio-only WebM, including container overhead.
            technical = technical with { DurationMs = duration, Bitrate = MatroskaIndex.AverageBitrateKbps(stream.Length, duration) };
        }
        if (id3 is { IsCorrupt: true })
        {
            _logger.LogWarning("{Code} Tags do not parse (damaged ID3v2 block): {Path}", LibraryCodes.TagsUnreadable, path);
            return technical with { ProblemCode = LibraryCodes.TagsUnreadable };
        }

        try
        {
            var tags = ReadTags(track, technical, id3, sniff, path, withArtwork);
            return tags with { Lyrics = ReadLyrics(track, stream, sniff, path, out var read), LyricsRead = read };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("{Code} Tags do not parse ({Reason}): {Path}", LibraryCodes.TagsUnreadable, exception.Message, path);
            return technical with { ProblemCode = LibraryCodes.TagsUnreadable };
        }
    }

    /// <summary>
    /// The lyrics of the tags. They are read with the tags, so that the track has them as soon as it is indexed; a failure here
    /// costs the lyrics only, never the tags.
    /// </summary>
    private Lyrics.LyricsText? ReadLyrics(Track track, Stream stream, SniffResult sniff, string path, out bool read)
    {
        try
        {
            var lyrics = PocketMusic.Core.Lyrics.LyricsTagReader.Extract(track, stream, sniff.Container);
            read = true;
            return lyrics;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not IOException)
        {
            _logger.LogDebug(exception, "Lyrics of the tags could not be read: {Path}", path);
            read = false;
            return null;
        }
    }

    private static TagSnapshot ReadTechnical(Track track, SniffResult sniff, Stream stream)
    {
        var sampleRate = track.SampleRate > 0 ? (int)Math.Round(track.SampleRate) : sniff.SampleRate;
        var channels = track.ChannelsArrangement?.NbChannels is > 0 and var n ? n : sniff.Channels;
        var mp3 = sniff.Container == ContainerKind.Mp3 ? MeasureMp3(stream) : default;
        return new TagSnapshot
        {
            DurationMs = mp3.DurationMs ?? (track.DurationMs > 0 ? (long)Math.Round(track.DurationMs) : null),
            Bitrate = sniff.Container == ContainerKind.Mp3 ? mp3.Bitrate : track.Bitrate > 0 ? track.Bitrate : null,
            SampleRate = sampleRate,
            BitDepth = track.BitDepth > 0 ? track.BitDepth : null,
            Channels = channels,
        };
    }

    // A disk error while the frame headers are measured is a cut-off read, as anywhere else in the reader: the watched stream
    // has marked it, the snapshot says ReadInterrupted and the scan tries the file again.
    private static (int? Bitrate, long? DurationMs) MeasureMp3(Stream stream)
    {
        try
        {
            return Mp3Header.Measure(stream);
        }
        catch (IOException)
        {
            return default;
        }
    }

    private TagSnapshot ReadTags(Track track, TagSnapshot technical, Id3Info? id3, SniffResult sniff, string path, bool withArtwork)
    {
        var fields = TextFields(track);
        var legacy = id3 is not null && DecodeLegacy(fields, id3).Count > 0;

        var extra = new Dictionary<string, string>();
        foreach (var (key, value) in track.AdditionalFields)
        {
            var normalized = NormalizeKey(key);
            if (!extra.ContainsKey(normalized) && !string.IsNullOrWhiteSpace(value))
            {
                extra[normalized] = value.Trim('\0', ' ');
            }
        }

        string? Extra(params string[] keys)
        {
            foreach (var key in keys)
            {
                if (extra.TryGetValue(key, out var value) && value.Length > 0)
                {
                    return value;
                }
            }

            return null;
        }

        var recordingMbid = Extra("musicbrainztrackid") ?? id3?.MusicBrainzRecordingId ?? ParseUfid(Extra("ufid"));
        double? trackGain = ParseGain(Extra("replaygaintrackgain"));
        double? albumGain = ParseGain(Extra("replaygainalbumgain"));
        if (sniff.Codec == "opus")
        {
            trackGain = R128ToReplayGain(Extra("r128trackgain")) ?? trackGain;
            albumGain = R128ToReplayGain(Extra("r128albumgain")) ?? albumGain;
        }

        var artists = Split(fields["TPE1"]);
        var artistIds = Identifiers(Extra("musicbrainzartistid"));
        var albumArtistIds = Identifiers(Extra("musicbrainzalbumartistid"));
        var compilation = Extra("tcmp", "cpil", "compilation", "itunescompilation");
        var date = track.Year is > 0 and var y ? y.ToString(CultureInfo.InvariantCulture) : null;
        if (track.Date is { Year: > 1 } d && (d.Month != 1 || d.Day != 1 || HasExplicitDay(track, id3, sniff)))
        {
            date = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return technical with
        {
            Title = fields["TIT2"],
            Comment = Clean(track.Comment),
            Artists = artists,
            CreditedArtists = Credited(artists, Split(Extra("artists")), artistIds),
            Album = fields["TALB"],
            Label = Clean(track.Publisher) ?? Extra("label", "publisher", "tpub"),
            AlbumArtist = fields["TPE2"],
            CreditedAlbumArtists = Credited(Split(fields["TPE2"]), Split(Extra("albumartists")), albumArtistIds),
            Genres = Split(fields["TCON"]),
            TrackNumber = track.TrackNumber is > 0 and var t ? t : null,
            DiscNumber = track.DiscNumber is > 0 and var dn ? dn : null,
            DiscTotal = track.DiscTotal is > 0 and var dt ? dt : null,
            TrackTotal = track.TrackTotal is > 0 and var tt ? tt : null,
            Year = track.Year is > 0 and var year ? year : null,
            Date = date,
            IsCompilation = compilation is "1" or "true" or "True" or "TRUE",
            RecordingMbid = recordingMbid,
            ReleaseMbid = Extra("musicbrainzalbumid"),
            ReleaseGroupMbid = Extra("musicbrainzreleasegroupid"),
            ReleaseType = FirstValue(Extra("musicbrainzalbumtype", "releasetype")),
            ArtistMbid = artistIds.FirstOrDefault(),
            AlbumArtistMbid = albumArtistIds.FirstOrDefault(),
            ArtistMbidField = FirstValue(Extra("musicbrainzartistid")),
            AlbumArtistMbidField = FirstValue(Extra("musicbrainzalbumartistid")),
            Isrc = Clean(track.ISRC) ?? Extra("isrc", "tsrc"),
            RgTrackGain = trackGain,
            RgTrackPeak = ParseNumber(Extra("replaygaintrackpeak")),
            RgAlbumGain = albumGain,
            RgAlbumPeak = ParseNumber(Extra("replaygainalbumpeak")),
            Artwork = withArtwork ? PickArtwork(track, path) : null,
            LegacyEncoding = legacy,
        };
    }

    /// <summary>
    /// Reads the single-byte fields of an MP3 that hold cp1251 text («Теги в старой кодировке»), decoded as the index has them.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <returns>
    /// The decoded text keyed by ID3v2.3 frame ID (<c>TIT2</c>, <c>TPE1</c>, <c>TALB</c>, <c>TPE2</c>, <c>TCON</c>); empty when the tags are
    /// not in the old encoding or the file is not an MP3.
    /// </returns>
    public IReadOnlyDictionary<string, string> ReadLegacyFields(string path)
    {
        if (_elsewhere is not null)
        {
            return _elsewhere.ReadLegacyFields(path);
        }

        var sniff = Sniff(path);
        if (sniff.Container != ContainerKind.Mp3)
        {
            return new Dictionary<string, string>();
        }

        using var stream = OpenFile(path);
        var id3 = Id3Probe.Probe(stream);
        if (id3.IsCorrupt)
        {
            return new Dictionary<string, string>();
        }

        stream.Position = 0;
        var track = new Track(stream, sniff.MimeType);
        var fields = TextFields(track);
        return DecodeLegacy(fields, id3);
    }

    private static Dictionary<string, string?> TextFields(Track track) => new()
    {
        ["TIT2"] = Clean(track.Title),
        ["TPE1"] = Clean(track.Artist),
        ["TALB"] = Clean(track.Album),
        ["TPE2"] = Clean(track.AlbumArtist),
        ["TCON"] = Clean(track.Genre),
    };

    /// <summary>
    /// Decodes the single-byte fields that hold cp1251 text in place and gives the decoded ones.
    /// </summary>
    private static Dictionary<string, string> DecodeLegacy(Dictionary<string, string?> fields, Id3Info id3)
    {
        var singleByte = new Dictionary<string, string>();
        foreach (var (frame, value) in fields)
        {
            if (value is not null && id3.IsSingleByte(frame, inV1: frame is "TIT2" or "TPE1" or "TALB"))
            {
                singleByte[frame] = value;
            }
        }

        var decoded = new Dictionary<string, string>();
        foreach (var (frame, value) in LegacyCyrillicDecoder.DecodeFile(singleByte))
        {
            if (value != singleByte[frame])
            {
                decoded[frame] = value;
                fields[frame] = value;
            }
        }

        return decoded;
    }

    private ArtworkFacts? PickArtwork(Track track, string path)
    {
        var pictures = track.EmbeddedPictures.Where(p => p.PictureData is { Length: > 0 }).ToList();
        var picture = pictures.FirstOrDefault(p => p.PicType == ATL.PictureInfo.PIC_TYPE.Front) ?? pictures.FirstOrDefault();
        if (picture is null)
        {
            return null;
        }

        var info = ImageProbe.TryRead(picture.PictureData);
        if (info is null)
        {
            _logger.LogWarning("{Code} Embedded cover does not decode: {Path}", LibraryCodes.ArtworkBad, path);
            return null;
        }

        return new ArtworkFacts(Convert.ToHexStringLower(SHA256.HashData(picture.PictureData)), info.Mime, info.Width, info.Height);
    }

    /// <summary>
    /// Whether a January 1 date was tagged as such: ATL fills a year-only tag in as January 1. For MP3 the ID3 date frames
    /// tell; elsewhere ATL's own flag, which it keeps private, does.
    /// </summary>
    private static bool HasExplicitDay(Track track, Id3Info? id3, SniffResult sniff)
    {
        if (sniff.Container == ContainerKind.Mp3)
        {
            return id3?.DateHasDay == true;
        }

        return YearExplicit?.GetValue(track) is false;
    }

    private static void Configure()
    {
        lock (SettingsLock)
        {
            if (_configured)
            {
                return;
            }

            ATL.Settings.UseFileNameWhenNoTitle = false;
            ATL.Settings.NullAbsentValues = true;
            ATL.Settings.DisplayValueSeparator = '\0';
            ATL.Settings.OutputStacktracesToConsole = false;
            _configured = true;
        }
    }

    internal static string NormalizeKey(string key)
    {
        var colon = key.LastIndexOf(':');
        var name = colon >= 0 ? key[(colon + 1)..] : key;
        return new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    private static string? Clean(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var trimmed = value.Trim('\0', ' ', '\t', '\r', '\n');
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static IReadOnlyList<string> Split(string? value)
    {
        if (value is null)
        {
            return [];
        }

        return value.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
    }

    // Several identifiers stand in one field with the separator of the program that wrote them; no separator is part of an identifier.
    private static IReadOnlyList<string> Identifiers(string? value) =>
        value?.Split(['\0', '/', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList() ?? [];

    // The field with the separate names tells who is behind a credit; without it, as many identifiers as the credit has names do.
    private static IReadOnlyList<CreditedArtist> Credited(IReadOnlyList<string> written, IReadOnlyList<string> names, IReadOnlyList<string> ids)
    {
        if (names.Count < 2)
        {
            names = written.Count == 1 && ids.Count > 1 ? Indexing.CreditText.Names(written[0]) : written;
            if (names.Count != ids.Count)
            {
                return [];
            }
        }

        return names.Count < 2 ? [] : names.Select((name, i) => new CreditedArtist(name, names.Count == ids.Count ? ids[i] : null)).ToList();
    }

    private static string? FirstValue(string? value)
    {
        return value?.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
    }

    private static string? ParseUfid(string? value)
    {
        const string owner = "http://musicbrainz.org";
        if (value is null || !value.StartsWith(owner, StringComparison.Ordinal))
        {
            return null;
        }

        var id = value[owner.Length..].Trim('\0', ' ');
        return id.Length == 0 ? null : id;
    }

    private static double? ParseGain(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var text = value.Replace("dB", "", StringComparison.OrdinalIgnoreCase).Trim();
        return ParseNumber(text);
    }

    private static double? ParseNumber(string? value)
    {
        return double.TryParse(value?.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;
    }

    /// <summary>
    /// R128 gain (Q7.8 dB relative to -23 LUFS) to ReplayGain (relative to -18 LUFS): value / 256 + 5 dB.
    /// </summary>
    private static double? R128ToReplayGain(string? value)
    {
        return short.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var q78) ? q78 / 256.0 + 5.0 : null;
    }

    /// <summary>
    /// A file stream that remembers whether reading or seeking it failed (an I/O error, not damaged content).
    /// </summary>
    private sealed class WatchedStream(Stream inner) : Stream
    {
        public bool Failed { get; private set; }

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => Watch(() => inner.Length);

        public override long Position
        {
            get => Watch(() => inner.Position);
            set => Watch(() => inner.Position = value);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return Watch(() => inner.Read(buffer, offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            try
            {
                return inner.Read(buffer);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Failed = true;
                throw;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            return Watch(() => inner.Seek(offset, origin));
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private T Watch<T>(Func<T> action)
        {
            try
            {
                return action();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Failed = true;
                throw;
            }
        }
    }
}
