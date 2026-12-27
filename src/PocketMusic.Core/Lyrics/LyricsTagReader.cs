using System.Globalization;
using System.Text;
using ATL;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Lyrics;

/// <summary>
/// Reads only the lyrics fields of a file: SYLT/USLT in ID3, <c>LYRICS</c> in Vorbis comments, <c>©lyr</c> in MP4. An LRC text kept
/// in an unsynchronized field counts as synchronized.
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
public sealed class LyricsTagReader(ILogger<LyricsTagReader> logger, Platform.IPublishFileSystem files, Worker.IFileFacts? elsewhere = null)
{
    /// <summary>
    /// Reads the lyrics of a file.
    /// </summary>
    /// <param name="path">
    /// Absolute path.
    /// </param>
    /// <returns>
    /// The lyrics, or <see langword="null"/> when the file has none or cannot be read.
    /// </returns>
    public LyricsText? Read(string path) => TryRead(path).Lyrics;

    /// <summary>
    /// Reads the lyrics of a file and tells a file without lyrics from a file that could not be read.
    /// </summary>
    /// <param name="path">
    /// Absolute path.
    /// </param>
    /// <returns>
    /// Whether the file was read, and its lyrics.
    /// </returns>
    public LyricsRead TryRead(string path)
    {
        if (elsewhere is not null)
        {
            return elsewhere.ReadLyrics(path);
        }

        try
        {
            using var stream = files.OpenRead(path);
            var sniff = ContainerSniffer.Sniff(stream);
            if (sniff.Status == SniffStatus.Unreadable)
            {
                logger.LogDebug("Lyrics of {Path} could not be read: {Reason}.", path, sniff.Reason);
                return LyricsRead.Failed;
            }

            if (sniff.Status != SniffStatus.Supported)
            {
                return LyricsRead.None;
            }

            stream.Position = 0;
            var result = Extract(new Track(stream, sniff.MimeType), stream, sniff.Container);
            return result is null ? LyricsRead.None : new LyricsRead(true, result);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogDebug(exception, "Lyrics of {Path} could not be read.", path);
            return LyricsRead.Failed;
        }
    }

    /// <summary>
    /// Takes the lyrics out of the tags the tag library has read: the synchronized phrases, an LRC kept in a plain field, or the
    /// plain text. A text the library took for an LRC and read no line out of is read from the field as it is written.
    /// </summary>
    /// <param name="track">
    /// The tags of the file.
    /// </param>
    /// <param name="stream">
    /// The stream the tags were read from; readable and seekable.
    /// </param>
    /// <param name="container">
    /// The container of the file.
    /// </param>
    /// <returns>
    /// The lyrics, or <see langword="null"/> when the file has none.
    /// </returns>
    public static LyricsText? Extract(Track track, Stream stream, ContainerKind? container)
    {
        string? plain = null, synced = null;
        var unread = false;
        foreach (var info in track.Lyrics ?? [])
        {
            // The tag library takes a text with «[0» for an LRC; when it then reads no line out of it, it hands over nothing.
            unread |= info.Format == LyricsInfo.LyricsFormat.LRC && info.SynchronizedLyrics is not { Count: > 0 } && string.IsNullOrWhiteSpace(info.UnsynchronizedLyrics);
            if (synced is null && info.SynchronizedLyrics is { Count: > 0 } phrases)
            {
                synced = ToLrc(phrases);
            }

            if (!string.IsNullOrWhiteSpace(info.UnsynchronizedLyrics))
            {
                var text = WithoutByteOrderMarks(info.UnsynchronizedLyrics).Trim();
                if (LrcParser.IsSynced(text))
                {
                    synced ??= text;
                }
                else
                {
                    plain ??= text;
                }
            }
        }

        if (unread && plain is null && synced is null)
        {
            // A broken LRC is kept as a plain text, not lost.
            plain = RawLyricsReader.Read(stream, container) is { } raw ? WithoutByteOrderMarks(raw) : null;
            if (plain is not null && LrcParser.IsSynced(plain))
            {
                (plain, synced) = (null, plain);
            }
        }

        var result = new LyricsText(plain, synced);
        return result.Exists ? result : null;
    }

    /// <summary>
    /// Drops the byte order marks a UTF-16 frame leaves in front of each phrase: TalkBack, the search and «Поделиться» would carry
    /// them on.
    /// </summary>
    private static string WithoutByteOrderMarks(string? text) => (text ?? string.Empty).Replace("\uFEFF", string.Empty, StringComparison.Ordinal);

    private static string ToLrc(IEnumerable<LyricsInfo.LyricsPhrase> phrases)
    {
        var builder = new StringBuilder();
        foreach (var phrase in phrases.OrderBy(p => p.TimestampStart))
        {
            var time = TimeSpan.FromMilliseconds(Math.Max(0, phrase.TimestampStart));
            builder.Append('[')
                .Append(((int)time.TotalMinutes).ToString("00", CultureInfo.InvariantCulture)).Append(':')
                .Append(time.Seconds.ToString("00", CultureInfo.InvariantCulture)).Append('.')
                .Append((time.Milliseconds / 10).ToString("00", CultureInfo.InvariantCulture)).Append(']')
                .Append(WithoutByteOrderMarks(phrase.Text)).Append('\n');
        }

        return builder.ToString();
    }
}

/// <summary>
/// The outcome of reading the lyrics of a file.
/// </summary>
/// <param name="Readable">
/// Whether the file could be read; a file that could not keeps the lyrics taken from it earlier.
/// </param>
/// <param name="Lyrics">
/// The lyrics, or <see langword="null"/> when there are none.
/// </param>
public readonly record struct LyricsRead(bool Readable, LyricsText? Lyrics)
{
    /// <summary>
    /// Gets the outcome for a file that was read and has no lyrics.
    /// </summary>
    public static LyricsRead None => new(true, null);

    /// <summary>
    /// Gets the outcome for a file that could not be read.
    /// </summary>
    public static LyricsRead Failed => new(false, null);
}
