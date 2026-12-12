using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Library.Data;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The mixes by the facets of the taste: their names and numbers, the line about the change, and the way back to the rules of v1.
/// </summary>
public sealed class FacetMixTests
{
    // Twenty liked tracks of two tastes make four facets; with the tracks nobody heard yet each has enough for a mix.
    private static async Task<(EditionRig Rig, Dictionary<string, List<long>> Tastes)> CreateAsync(bool analysed = true)
    {
        var rig = await EditionRig.CreateAsync();
        await rig.WarmUpAsync();
        var tastes = new Dictionary<string, List<long>>();
        foreach (var (artist, direction, style, listens) in new[] { ("Туман", 0, "Rock---Shoegaze", 4), ("Бит", 3, "Electronic---Techno", 2) })
        {
            var tracks = await rig.Taste.LikedAsync(artist, direction, 20, style, listens);
            for (var i = 20; i < 100; i++)
            {
                tracks.Add(await rig.Taste.TrackAsync($"{artist} {i}", $"{artist} {i % 10}"));
                await rig.Taste.SoundAsync(tracks[^1], TasteRig.Near(direction, i), style);
            }

            tastes[style.Split("---")[1]] = tracks;
        }

        if (!analysed)
        {
            await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM track_vec"));
        }

        return (rig, tastes);
    }

    private static async Task<EditionState[]> MixesAsync(EditionRig rig) => (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix && s.IssueId is not null).ToArray();

    [Test]
    public async Task EveryMixIsOneFacetAndTheFirstOnesSayIt()
    {
        var (rig, tastes) = await CreateAsync();
        await using var _ = rig;

        await rig.Service.RunDueAsync(ahead: true);
        var states = await MixesAsync(rig);

        Assert.That(states, Has.Length.InRange(2, EditionCatalog.MaxMixes));
        Assert.That(states.Select(s => s.FirstBySound), Is.All.True);
        Assert.That(states.Select(s => s.Title), Is.EqualTo(states.Select(s => "Микс " + s.Slot)));
        foreach (var state in states)
        {
            var mix = (await rig.Store.OpenAsync(state.IssueId!.Value))!;
            var label = state.Subtitle!.Split(" · ")[0];
            Assert.That(EditionRig.Tracks(mix), Is.Not.Empty.And.SubsetOf(tastes[label]), "no track of another taste");
            Assert.That(state.Subtitle, Does.Match(@"^(Shoegaze · Туман \d, Туман \d и Туман \d|Techno · Бит \d, Бит \d и Бит \d)$"));
            Assert.That(mix.FirstBySound, Is.True);
            Assert.That(mix.Rows.Select(r => r.Reason), Has.None.Null);
        }

        Assert.That(states.Select(s => s.Subtitle!.Split(" · ")[0]).Distinct(), Is.EquivalentTo(tastes.Keys));
        Assert.That(EditionTexts.Line(states[0], new DateOnly(2026, 3, 2)), Does.Contain("Миксы теперь собираются по звучанию"));
    }

    [Test]
    public async Task AFacetThatStaysKeepsTheNumberOfItsMix()
    {
        var (rig, tastes) = await CreateAsync();
        await using var _ = rig;
        await rig.Service.RunDueAsync(ahead: true);
        var first = (await MixesAsync(rig)).ToDictionary(s => s.Slot, s => s.Subtitle!.Split(" · ")[0]);

        // In the next days techno is listened to much more: the order of the facets changes, the numbers do not.
        rig.At(3, 3, 12);
        foreach (var track in tastes["Techno"].Take(20))
        {
            for (var i = 0; i < 6; i++)
            {
                await rig.Taste.ListenAsync(track, ago: TimeSpan.FromHours(6 + i));
            }
        }

        await rig.Service.RunDueAsync(ahead: true);
        var second = await MixesAsync(rig);
        var weights = rig.Taste.Library.Read(c => FacetStore.Load(c, SoundSpace.Read(c)));

        Assert.That(weights[0].Label, Is.EqualTo("Techno"));
        Assert.That(second.ToDictionary(s => s.Slot, s => s.Subtitle!.Split(" · ")[0]), Is.EqualTo(first));
        Assert.That(second.Select(s => s.FirstBySound), Is.All.False, "only the first ones say it");
    }

    [Test]
    public async Task TheMixesOfV1GiveWayToTheFacetsOnce()
    {
        var (rig, _) = await CreateAsync(analysed: false);
        await using var _1 = rig;
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(await MixesAsync(rig), Is.Empty, "neither the graph nor the tags connect these artists");
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE facet_model IS NOT NULL"), Is.Zero);

        // The model was installed, and the night has heard the collection.
        foreach (var (track, title) in rig.Taste.Library.Read(c => c.Query("SELECT id, title_norm FROM track WHERE title_norm LIKE 'бит%' OR title_norm LIKE 'туман%'", r => (r.GetInt64(0), r.GetString(1)))))
        {
            var fog = title.StartsWith("туман", StringComparison.Ordinal);
            await rig.Taste.SoundAsync(track, TasteRig.Near(fog ? 0 : 3, (int)track), fog ? "Rock---Shoegaze" : "Electronic---Techno");
        }

        rig.At(3, 3, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var states = await MixesAsync(rig);

        Assert.That(states.Select(s => s.FirstBySound), Is.All.True);
        Assert.That(states.Select(s => s.Subtitle!.Split(" · ")[0]).Distinct(), Is.EquivalentTo(new[] { "Shoegaze", "Techno" }));
    }

    [Test]
    public async Task ATrackThatWasNotAnalysedGoesWithItsArtist()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        var fresh = await rig.Taste.TrackAsync("Новая", "Туман 1");
        await rig.Taste.ListenAsync(fresh, ago: TimeSpan.FromDays(3));
        for (var i = 0; i < 4; i++)
        {
            await rig.Taste.ListenAsync(fresh, ago: TimeSpan.FromDays(9 + i));
        }

        await rig.Service.RunDueAsync(ahead: true);
        var found = new List<string>();
        foreach (var state in await MixesAsync(rig))
        {
            if (EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value)).Contains(fresh))
            {
                found.Add(state.Subtitle!.Split(" · ")[0]);
            }
        }

        Assert.That(found, Is.EqualTo(new[] { "Shoegaze" }));
    }

    [Test]
    public async Task TheReasonInAMixNamesATrackThatSoundsAlike()
    {
        var (rig, _) = await CreateAsync();
        await using var _1 = rig;
        var unheard = new List<long>();
        for (var i = 0; i < 20; i++)
        {
            var track = await rig.Taste.TrackAsync("Незнакомая " + i, "Незнакомец " + i);
            await rig.Taste.SoundAsync(track, TasteRig.Near(0, 500 + i));
            unheard.Add(track);
        }

        await rig.Service.RunDueAsync(ahead: true);
        var rows = new List<EditionRow>();
        foreach (var state in await MixesAsync(rig))
        {
            rows.AddRange((await rig.Store.OpenAsync(state.IssueId!.Value))!.Rows.Where(r => unheard.Contains(r.TrackId!.Value)));
        }

        // What stands at the end of a mix may be there only because it is new.
        var bySound = rows.Where(r => r.Reason!.Kind == ExplanationKind.SoundsLike).ToArray();
        Assert.That(bySound, Has.Length.GreaterThan(rows.Count / 2));
        Assert.That(rows.Except(bySound).Select(r => r.Reason!.Kind), Is.All.EqualTo(ExplanationKind.Exploring));
        Assert.That(bySound.Select(r => r.Reason!.Subject), Is.All.StartsWith("Туман "));
    }

    // Four tastes of twenty tracks that the tags and the graph would put into one mix.
    private static async Task<(EditionRig Rig, Dictionary<string, List<long>> Tastes)> CreateSmallAsync()
    {
        var rig = await EditionRig.CreateAsync();
        await rig.WarmUpAsync();
        var tastes = new Dictionary<string, List<long>>();
        foreach (var (artist, direction, style) in new[] { ("Туман", 0, "Rock---Shoegaze"), ("Бит", 3, "Electronic---Techno"), ("Труба", 6, "Jazz---Bop"), ("Хор", 9, "Classical---Choral") })
        {
            var tracks = await rig.Taste.LikedAsync(artist, direction, 10, style);
            for (var i = 10; i < 20; i++)
            {
                tracks.Add(await rig.Taste.TrackAsync($"{artist} {i}", $"{artist} {i % 5}"));
                await rig.Taste.SoundAsync(tracks[^1], TasteRig.Near(direction, i), style);
            }

            tastes[style.Split("---")[1]] = tracks;
        }

        await rig.Writer.ExecuteAsync(c => c.Execute("INSERT INTO track_genre (track_id, genre) SELECT id, 'музыка' FROM track WHERE title_norm <> 'разогрев'"));
        return (rig, tastes);
    }

    [Test]
    public async Task SmallFacetsMakeShorterMixesAndNotOneOfTheGraph()
    {
        var (rig, tastes) = await CreateSmallAsync();
        await using var _ = rig;
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET state = 'pending'"));
        await rig.Service.RunDueAsync(ahead: true);
        var before = await MixesAsync(rig);
        Assert.That(before, Is.Not.Empty.And.All.Matches<EditionState>(s => !s.FirstBySound), "the rules of v1 have a mix of these");
        var old = EditionRig.Tracks(await rig.Store.OpenAsync(before[0].IssueId!.Value));
        Assert.That(tastes.Values.Count(t => t.Intersect(old).Any()), Is.GreaterThan(1), "of several tastes");

        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET state = 'done'"));
        rig.At(3, 3, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var states = await MixesAsync(rig);

        Assert.That(states.Select(s => s.Subtitle!.Split(" · ")[0]), Is.EquivalentTo(tastes.Keys));
        foreach (var state in states)
        {
            var tracks = EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value));
            Assert.That(tracks, Has.Length.InRange(5, 20).And.SubsetOf(tastes[state.Subtitle!.Split(" · ")[0]]));
            Assert.That(state.FirstBySound, Is.True);
        }
    }

    [Test]
    public async Task AnEmptyGenerationDoesNotUseUpTheLineAboutTheChange()
    {
        var (rig, _) = await CreateSmallAsync();
        await using var _1 = rig;

        // Facets are there, but hardly a file is: nothing to make a mix of.
        await rig.Writer.ExecuteAsync(c =>
        {
            c.Execute("CREATE TABLE away AS SELECT * FROM track_file WHERE track_id % 10 <> 0");
            c.Execute("DELETE FROM track_file WHERE track_id % 10 <> 0");
        });
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(rig.Count("SELECT count(*) FROM taste_facet"), Is.EqualTo(4));
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'mix'"), Is.EqualTo(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'mix' AND state = 'empty'")));

        await rig.Writer.ExecuteAsync(c => c.Execute("INSERT INTO track_file SELECT * FROM away; DROP TABLE away"));
        rig.At(3, 3, 12);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await MixesAsync(rig)).Select(s => s.FirstBySound), Is.Not.Empty.And.All.True);
    }

    [Test]
    public async Task TheLineAboutTheChangeDoesNotComeBackWhenTheEditionsAreForgotten()
    {
        var (rig, _) = await CreateSmallAsync();
        await using var _1 = rig;
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await MixesAsync(rig)).Select(s => s.FirstBySound), Is.Not.Empty.And.All.True);

        // Four months by the rules of v1, without a model: no mix by a facet is kept.
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET state = 'pending'"));
        rig.At(7, 20, 12);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE facet_model IS NOT NULL"), Is.Zero);

        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track_vec SET state = 'done'"));
        rig.At(7, 22, 12);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE facet_model IS NOT NULL"), Is.GreaterThan(0));
        Assert.That((await MixesAsync(rig)).Select(s => s.FirstBySound), Is.All.False);
    }
}
