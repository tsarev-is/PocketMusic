using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Text;
using PocketMusic.Tests.Library;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// The names the app gave to mixes, recaps and the unknown artist follow the interface language; the owner's names never change.
/// </summary>
public sealed class LocalizedNamesTests
{
    private SqliteConnection _connection = null!;

    [SetUp]
    public async Task CreateLibraryOfThePreviousRelease()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        await new MigrationRunner(MigrationRunner.LoadEmbedded()).ApplyAsync(_connection, CancellationToken.None);

        // What the previous release stored: every name in Russian, as text.
        _connection.Execute(
            """
            INSERT INTO playlist (id, name, name_norm, kind, created_at, modified_at) VALUES (1, 'Микс для бега', 'микс для бега', 'manual', 1, 1);
            INSERT INTO playlist (id, name, name_norm, kind, source, created_at, modified_at) VALUES (2, 'Микс 1', 'микс 1', 'generated', 'mix', 1, 1);
            INSERT INTO playlist (id, name, name_norm, kind, source, created_at, modified_at) VALUES (3, 'Тихая грусть', 'тихая грусть', 'generated', 'weekly_mood', 1, 1);
            INSERT INTO playlist (id, name, name_norm, kind, source, created_at, modified_at) VALUES (4, 'Итоги февраля', 'итоги февраля', 'generated', 'recap.month', 1, 1);
            INSERT INTO playlist (id, name, name_norm, kind, source, created_at, modified_at) VALUES (5, 'Радар релизов', 'радар релизов', 'generated', 'release_radar', 1, 1);
            INSERT INTO playlist (id, name, name_norm, kind, source, created_at, modified_at) VALUES (6, 'Медленные вечера · пост-рок', 'медленные вечера · пост-рок', 'generated', 'weekly_mood', 1, 1);
            INSERT INTO generated_issue (generator, slot, issue_date, visible_from, visible_utc, state, playlist_id, created_at)
                VALUES ('mix', 1, '2026-12-01', '2026-12-01T04:00', 1, 'ready', 2, 1);
            INSERT INTO generated_issue (generator, slot, issue_date, visible_from, visible_utc, state, playlist_id, subtitle, created_at)
                VALUES ('weekly_mood', 0, '2026-11-30', '2026-11-30T04:00', 1, 'ready', 3, 'Тихая грусть', 1);
            INSERT INTO generated_issue (generator, slot, issue_date, visible_from, visible_utc, state, playlist_id, subtitle, created_at)
                VALUES ('weekly_mood', 0, '2026-11-23', '2026-11-23T04:00', 1, 'ready', 6, 'Медленные вечера · пост-рок', 1);
            INSERT INTO recap (kind, period_start, period_end, generated_at, payload_json, playlist_id)
                VALUES ('month', '2026-02-01', '2026-02-28', 1, '{}', 4);
            INSERT INTO artist (id, name, name_norm, sort_name, kind) VALUES (1, 'Неизвестный исполнитель', 'неизвестный исполнитель', 'Неизвестный исполнитель', 'unknown');
            INSERT INTO artist (id, name, name_norm, sort_name, kind) VALUES (2, 'Кино', 'кино', 'Кино', 'normal');
            """);
    }

    [TearDown]
    public void Close() => _connection.Dispose();

    [Test]
    public async Task ALanguageChosenDuringTheMigration_IsTheOneOfTheNames()
    {
        await using var library = TempLibrary.CreateUnmigrated();
        await using var services = new ServiceCollection().AddSingleton(library.Writer).BuildServiceProvider();
        var asked = 0;
        var renaming = PocketMusic.Composition.AppStart.RefreshLocalizedNamesAsync(services, () =>
        {
            asked++;
            return "ru";
        }, NullLogger.Instance);
        Assert.That(asked, Is.Zero, "the owner may still change it");

        await library.Writer.MigrateAsync(new MigrationRunner());
        await renaming;
        Assert.That(asked, Is.EqualTo(1));
    }

    [Test]
    public void MixSubtitlesFormatStoredArtistsForTheCurrentLanguage()
    {
        var day = new DateOnly(2026, 12, 1);
        var saved = new MixSubtitle("Rock", ["Earth, Wind & Fire", "Iron Mirrors", "Echo and the Bunnymen"]).Save();
        var mix = new Edition(1, EditionCatalog.Mix, 1, day, []) { Subtitle = saved };
        var legacy = new EditionState(EditionCatalog.Mix, 1, 1, null)
            { Subtitle = "Rock · Frozen Foxes, Iron Mirrors and Amber Tides" };
        Assert.That(mix.Subtitle, Is.EqualTo("Rock · Earth, Wind & Fire, Iron Mirrors и Echo and the Bunnymen"));
        Assert.That(legacy.Subtitle, Is.EqualTo("Rock · Frozen Foxes, Iron Mirrors и Amber Tides"));
        var recovered = MixSubtitle.Recover("Rock · Iron Mirrors and Echo and the Bunnymen", ["Iron Mirrors", "Echo and the Bunnymen"]);
        Assert.That(MixSubtitle.Display(recovered?.Save()), Is.EqualTo("Rock · Iron Mirrors и Echo and the Bunnymen"));

        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = TestLanguage.English;
            Assert.That(mix.Subtitle, Is.EqualTo("Rock · Earth, Wind & Fire, Iron Mirrors and Echo and the Bunnymen"));
            Assert.That(mix.Title, Is.EqualTo("Mix 1"));
            Assert.That(legacy.Subtitle, Is.EqualTo("Rock · Frozen Foxes, Iron Mirrors and Amber Tides"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void InEnglishTheAppsNamesAreEnglishAndTheOwnersStay()
    {
        LocalizedNames.Refresh(_connection, TestLanguage.English);

        Assert.Multiple(() =>
        {
            Assert.That(Name(1), Is.EqualTo("Микс для бега"));
            Assert.That(Name(2), Is.EqualTo("Mix 1"));
            Assert.That(Name(3), Is.EqualTo("Quiet sadness"));
            Assert.That(Name(6), Is.EqualTo("Slow evenings · пост-рок"), "the style after the mood is a tag and stays");
            Assert.That(Name(4), Is.EqualTo("February in review"));
            Assert.That(Name(5), Is.EqualTo("Радар релизов"), "a playlist without an issue of its generator is left as it is");
            Assert.That(_connection.Scalar<string>("SELECT name FROM artist WHERE id = 1"), Is.EqualTo("Unknown artist"));
            Assert.That(_connection.Scalar<string>("SELECT name_norm FROM artist WHERE id = 1"), Is.EqualTo("unknown artist"));
            Assert.That(_connection.Scalar<string>("SELECT name FROM artist WHERE id = 2"), Is.EqualTo("Кино"));
            Assert.That(_connection.Scalar<string>("SELECT name_norm FROM playlist WHERE id = 2"), Is.EqualTo("mix 1"));
        });
    }

    [Test]
    public void BackInRussianTheNamesReturnAndNothingElseChanges()
    {
        LocalizedNames.Refresh(_connection, TestLanguage.English);
        LocalizedNames.Refresh(_connection, TestLanguage.Russian);

        Assert.Multiple(() =>
        {
            Assert.That(Name(1), Is.EqualTo("Микс для бега"));
            Assert.That(Name(2), Is.EqualTo("Микс 1"));
            Assert.That(Name(3), Is.EqualTo("Тихая грусть"));
            Assert.That(Name(6), Is.EqualTo("Медленные вечера · пост-рок"));
            Assert.That(Name(4), Is.EqualTo("Итоги февраля"));
            Assert.That(_connection.Scalar<string>("SELECT name FROM artist WHERE id = 1"), Is.EqualTo("Неизвестный исполнитель"));
            Assert.That(LocalizedNames.Refresh(_connection, TestLanguage.Russian), Is.Zero, "a second run renames nothing");
        });
    }

    [Test]
    public async Task OneWriterRenamesToTheLanguageItIsGivenEitherWay()
    {
        var path = Path.Combine(Path.GetTempPath(), "pm-names-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using (var writer = new LibraryDbWriter(new LibraryDatabase(path), new TestLog().For<LibraryDbWriter>()))
            {
                // The writer starts under the Russian culture of this test and keeps it; the language comes with each call.
                await writer.MigrateAsync(new MigrationRunner(MigrationRunner.LoadEmbedded()));
                await writer.ExecuteAsync(c => c.Execute(
                    """
                    INSERT INTO playlist (id, name, name_norm, kind, source, created_at, modified_at) VALUES (2, 'Микс 1', 'микс 1', 'generated', 'mix', 1, 1);
                    INSERT INTO generated_issue (generator, slot, issue_date, visible_from, visible_utc, state, playlist_id, created_at)
                        VALUES ('mix', 1, '2026-12-01', '2026-12-01T04:00', 1, 'ready', 2, 1);
                    """));

                await writer.ExecuteAsync(c => LocalizedNames.Refresh(c, UiLanguage.Culture(UiLanguage.English)));
                Assert.That(await writer.ExecuteAsync(c => c.Scalar<string>("SELECT name FROM playlist WHERE id = 2")), Is.EqualTo("Mix 1"));
                await writer.ExecuteAsync(c => LocalizedNames.Refresh(c, UiLanguage.Culture(UiLanguage.Russian)));
                Assert.That(await writer.ExecuteAsync(c => c.Scalar<string>("SELECT name FROM playlist WHERE id = 2")), Is.EqualTo("Микс 1"));
                await writer.ExecuteAsync(c => LocalizedNames.Refresh(c, UiLanguage.Culture(UiLanguage.English)));
                Assert.That(await writer.ExecuteAsync(c => c.Scalar<string>("SELECT name FROM playlist WHERE id = 2")), Is.EqualTo("Mix 1"));
            }

            Assert.That(System.Globalization.CultureInfo.CurrentUICulture.Name, Is.EqualTo("ru-RU"), "the rename leaves the culture of the caller");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"))
                File.Delete(file);
        }
    }

    [Test, SetUICulture("en-US")]
    public void EditionAndRecapTitlesAreMadeWhenShown()
    {
        var mix = new Edition(1, EditionCatalog.Mix, 2, new DateOnly(2026, 12, 1), []);
        var mood = new Edition(2, EditionCatalog.WeeklyMood, 0, new DateOnly(2026, 12, 1), []) { Subtitle = "Тихая грусть" };
        var styled = new Edition(3, EditionCatalog.WeeklyMood, 0, new DateOnly(2026, 12, 1), []) { Subtitle = "Медленные вечера · пост-рок" };
        Assert.That(mix.Title, Is.EqualTo("Mix 2"));
        Assert.That(mood.Title, Is.EqualTo("Quiet sadness"));
        Assert.That(styled.Title, Is.EqualTo("Slow evenings · пост-рок"));
        Assert.That(RecapNames.Title(new RecapPeriod(RecapKind.Year, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31))), Is.EqualTo("My 2026"));
        Assert.That(TrackDescriptor.UnknownArtistName, Is.EqualTo("Unknown artist"));
    }

    [Test]
    public void TheUnknownArtistIsOneRowInEveryLanguage()
    {
        long english;
        using (TestLanguage.Use("en"))
            english = LibraryIndexer.FindOrCreateArtist(_connection, new ArtistRef(TrackDescriptor.UnknownArtistName, ArtistKind.Unknown));
        var russian = LibraryIndexer.FindOrCreateArtist(_connection, new ArtistRef(TrackDescriptor.UnknownArtistName, ArtistKind.Unknown));
        Assert.That(english, Is.EqualTo(1));
        Assert.That(russian, Is.EqualTo(1));
    }

    private string Name(long playlist) => _connection.Scalar<string>("SELECT name FROM playlist WHERE id = @id", ("@id", playlist))!;
}
