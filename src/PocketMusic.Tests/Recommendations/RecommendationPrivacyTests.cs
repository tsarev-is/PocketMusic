using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Tests.DataSafety;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// What of the taste goes into which part of a backup.
/// </summary>
public sealed class RecommendationPrivacyTests
{
    private static readonly string[] Taste = ["taste_signal", "affinity_cache", "artist_edge", "graph_artist", "exposure", "popularity_bucket", "rec_metric", "rec_baseline", "rec_guess", "taste_state"];

    [Test]
    public async Task TheOpenPartHoldsNeverAndHeartsAndNothingElseOfTheTaste()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var library = fixture.Data.Library;
        var reactions = new TasteReactions(library.Writer, library.Time);
        await reactions.NeverAsync(new NeverTarget(FeedbackTargetType.Style, 0, "Шансон"), "test");
        await reactions.ReactAsync(2, TasteReaction.LessLike, "test");
        await library.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO style (key, name) VALUES ('забытый', 'Забытый');
            INSERT INTO affinity_cache VALUES (1, 120, 0, 1, 0, 1);
            INSERT INTO artist_edge VALUES ('mbid:a', 'mbid:b', 'cooc_own', 1, NULL, 1);
            INSERT INTO graph_artist VALUES ('mbid:b', 'b', 'Сосед');
            INSERT INTO exposure (list_id, surface, position, track_id, candidate_source, score, shown_at) VALUES ('r', 'my_radio', 0, 1, 'library', 1, 1);
            INSERT INTO popularity_bucket VALUES ('YouTubeMusic', 40, 2);
            INSERT INTO rec_metric VALUES (1, 'my_radio', 1, 1, 0, 1, 0, 0, 0);
            INSERT INTO rec_baseline VALUES (1, 1, 1, 1, 0);
            INSERT INTO rec_guess VALUES (1, '[1]', '[2]');
            INSERT INTO release_language VALUES ('not-in-the-library', 'rus', 'Cyrl');
            """));
        await new AffinityStore(library.Writer, library.Time, NullLogger<AffinityStore>.Instance).ResetAsync();
        var reset = library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        await library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO affinity_cache VALUES (1, 121, 0, 1, 0, 1)"));
        Directory.CreateDirectory(fixture.Data.Directories.WorkDirectory);
        var open = Path.Combine(fixture.Data.Directories.WorkDirectory, "open.db");
        var closed = Path.Combine(fixture.Data.Directories.WorkDirectory, "private.db");

        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, open);
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Private, closed);

        Assert.Multiple(() =>
        {
            foreach (var table in Taste)
            {
                Assert.That(BackupFixture.Count(open, $"SELECT COUNT(*) FROM {table}"), Is.Zero, table + " in the open part");
                Assert.That(BackupFixture.Count(closed, $"SELECT COUNT(*) FROM {table}"), Is.Positive, table + " in the encrypted part");
            }

            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM feedback WHERE kind = 'never'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM feedback WHERE kind = 'like'"), Is.EqualTo(1));
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM style"), Is.EqualTo(1), "only a style with «Никогда»");
            Assert.That(BackupFixture.Count(closed, "SELECT value FROM taste_state WHERE key = 'reset_at'"), Is.EqualTo(reset), "the restored profile starts where it was reset");
            Assert.That(BackupFixture.Count(open, $"SELECT COUNT(*) FROM app_setting WHERE key LIKE 'recommendations%' OR value = '{reset}'"), Is.Zero);
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM release_language"), Is.Zero, "only releases of the library");
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM play_event"), Is.Zero);
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM affinity_dirty"), Is.Zero, "cutting the copy leaves no trace of the listens");
            Assert.That(BackupFixture.Count(open, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'taste_%'"), Is.Positive,
                "a restored library notes its signals again");
        });
    }
}
