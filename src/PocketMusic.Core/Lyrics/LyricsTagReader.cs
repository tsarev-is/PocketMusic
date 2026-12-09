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
public sealed class LyricsTagReader(ILogger<LyricsTagReader> logger)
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
        try
        {
            var sniff = ContainerSniffer.Sniff(path);
            if (sniff.Status == SniffStatus.Unreadable)
            {
                logger.LogDebug("Lyrics of {Path} could not be read: {Reason}.", path, sniff.Reason);
                return LyricsRead.Failed;
            }

            if (sniff.Status != SniffStatus.Supported)
            {
                return LyricsRead.None;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            var track = new Track(stream, sniff.MimeType);
            string? plain = null, synced = null;
            foreach (var info in track.Lyrics ?? [])
            {
                if (synced is null && info.SynchronizedLyrics is { Count: > 0 } phrases)
                {
                    synced = ToLrc(phrases);
                }

                if (!string.IsNullOrWhiteSpace(info.UnsynchronizedLyrics))
                {
                    var text = info.UnsynchronizedLyrics.Trim();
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

            var result = new LyricsText(plain, synced);
            return result.Exists ? new LyricsRead(true, result) : LyricsRead.None;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogDebug(exception, "Lyrics of {Path} could not be read.", path);
            return LyricsRead.Failed;
        }
    }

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
                .Append(phrase.Text).Append('\n');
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
