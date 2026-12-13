using System.Diagnostics;
using System.Reflection;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The first show of «Возможные дубликаты» on a library of 5 000 analysed files (the report shows in 1 s at most).
/// </summary>
// The time is measured alone: beside the other fixtures it would tell how busy the machine is, not how fast the search is.
[NonParallelizable]
public sealed class DuplicateScanTimingTests
{
    private const int Files = 5_000;

    // A fingerprint of 120 s of audio has about 950 items.
    private const int FingerprintItems = 950;

    [Test]
    public async Task FiveThousandFiles_AreGroupedWithinASecond()
    {
        await using var library = await TempLibrary.CreateAsync();
        var random = new Random(5);
        var durations = new long[Files];
        var fingerprints = new string[Files];
        for (var i = 0; i < Files; i++)
        {
            // Every 50th file is a second copy of the one before it; the rest are songs of 2.5 to 5.5 minutes.
            var copy = i % 50 == 1;
            durations[i] = copy ? durations[i - 1] : 150_000 + random.Next(180_000);
            fingerprints[i] = HealthSupport.Fingerprint(copy ? i - 1 : i, FingerprintItems, flips: copy ? 1 : 0);
        }

        await library.Writer.ExecuteAsync(c =>
        {
            // Straight rows: the indexer would spend a minute on 5 000 files, and the report reads only these columns.
            for (var i = 0; i < Files; i++)
            {
                var artist = c.Insert("INSERT INTO artist (name, name_norm, sort_name, kind) VALUES (@n, @n, @n, 'normal')", ("@n", "artist " + i));
                var recording = c.Insert("INSERT INTO recording (title) VALUES (@t)", ("@t", "Song " + i));
                c.Execute("INSERT INTO recording_artist (recording_id, artist_id, role, position) VALUES (@r, @a, 'primary', 0)",
                    ("@r", recording), ("@a", artist));
                var track = c.Insert("INSERT INTO track (recording_id, title_norm, added_at, state) VALUES (@r, @t, 1, 'active')",
                    ("@r", recording), ("@t", "song " + i));
                var file = c.Insert(
                    """
                    INSERT INTO file (path, size, mtime, sha256, container, codec, bitrate, duration_ms, publish_state, tags_read_at)
                    VALUES (@p, 1000, 1, @sha, 'mp3', 'mp3', 320, @d, 'published', 1)
                    """,
                    ("@p", library.Lib(i + ".mp3")), ("@sha", "sha" + i), ("@d", durations[i]));
                c.Execute("INSERT INTO track_file (track_id, file_id, is_primary) VALUES (@t, @f, 1)", ("@t", track), ("@f", file));
                c.Execute("UPDATE file_analysis SET state = 'done', fingerprint = @fp WHERE file_id = @f", ("@fp", fingerprints[i]), ("@f", file));
            }
        });

        var watch = Stopwatch.StartNew();
        var groups = library.Read(DuplicateFinder.Find);
        watch.Stop();
        TestContext.Out.WriteLine($"{Files} files grouped in {watch.ElapsedMilliseconds} ms (first read of the process)");

        // A Debug build compares without the optimizer, several times slower than the app: there the bound only guards against a return to
        // comparing every pair in full (35 s before the early exit).
        var optimized = typeof(DuplicateFinder).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled != true;
        Assert.Multiple(() =>
        {
            Assert.That(groups, Has.Count.EqualTo(Files / 50));
            Assert.That(groups.All(group => group.Copies.Count == 2), Is.True);
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(optimized ? 1 : 5)));
        });
    }
}
