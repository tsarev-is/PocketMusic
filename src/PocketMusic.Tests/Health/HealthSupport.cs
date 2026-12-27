using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Health;

/// <summary>
/// Builds a synthetic library for the report: tracks indexed from tags alone, with the analysis set by hand.
/// </summary>
internal static class HealthSupport
{
    private static int _next;

    /// <summary>
    /// Indexes a track without a file on disk.
    /// </summary>
    internal static async Task<(long Track, long File)> TrackAsync(this TempLibrary library, string title, string? artist = "Artist", string album = "Album",
        string? releaseMbid = null, string? recordingMbid = null)
    {
        var path = library.Lib(album, $"{Interlocked.Increment(ref _next):D4} {title}.mp3");
        var outcome = await library.IndexAsync(path, new TagSnapshot
        {
            Title = title, Artists = artist is null ? [] : [artist], Album = album, AlbumArtist = artist, ReleaseMbid = releaseMbid,
            RecordingMbid = recordingMbid, DurationMs = 200_000,
        }, sha256: Guid.NewGuid().ToString("N"));
        return (outcome.TrackId!.Value, outcome.FileId);
    }

    /// <summary>
    /// Marks a file analysed with the given measurements.
    /// </summary>
    internal static Task AnalysedAsync(this TempLibrary library, long file, string codec = "mp3", int? kbps = 320, string? fingerprint = null,
        int? band = null, string state = "done", string? mode = null, bool transcodeConfirmed = false, long? durationMs = null) =>
        library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE file SET codec = @codec, bitrate = @kbps, duration_ms = coalesce(@duration, duration_ms) WHERE id = @f",
                ("@codec", codec), ("@kbps", kbps), ("@duration", durationMs), ("@f", file));
            c.Execute(
                """
                UPDATE file_analysis SET state = @state, fingerprint = @fp, band_limit_hz = @band, effective_bitrate_kbps = @kbps,
                    bitrate_mode = @mode, transcode_confidence = CASE WHEN @confirmed THEN 'high' END,
                    transcode_reference_cutoff_hz = CASE WHEN @confirmed THEN 20000 END
                WHERE file_id = @f
                """,
                ("@state", state), ("@fp", fingerprint), ("@band", band), ("@kbps", kbps), ("@mode", mode), ("@confirmed", transcodeConfirmed), ("@f", file));
        });

    /// <summary>
    /// A synthetic fingerprint: <paramref name="length"/> pseudo-random items from a seed, with <paramref name="flips"/> bits changed per item.
    /// </summary>
    internal static string Fingerprint(int seed, int length = 200, int flips = 0)
    {
        var random = new Random(seed);
        var noise = new Random(seed * 31 + flips + 7);
        var items = new uint[length];
        for (var i = 0; i < length; i++)
        {
            items[i] = (uint)random.NextInt64(0, uint.MaxValue);
            for (var f = 0; f < flips; f++)
            {
                items[i] ^= 1u << noise.Next(32);
            }
        }

        return ChromaprintCodec.Encode(items);
    }

    internal static HealthQueries Queries(this TempLibrary library) => new(library.Database, heavy: library.Heavy);
}
