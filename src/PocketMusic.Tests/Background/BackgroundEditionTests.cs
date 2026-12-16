using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Tests.Recommendations;

namespace PocketMusic.Tests.Background;

/// <summary>
/// The mixes under the switches of «Фоновые процессы», and those made again by the wish of the owner.
/// </summary>
public sealed class BackgroundEditionTests
{
    [Test]
    public async Task AMixIsMadeAgainInPlaceOfItself()
    {
        await using var rig = await CreateAsync();
        var before = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        await rig.Store.MarkSeenAsync(before.Id);
        var editions = Editions(rig);
        Assert.That(await rig.Service.RunDueAsync(ahead: false), Is.Zero, "everything is here");

        Assert.That(await rig.Service.RemakeAsync(), Is.Positive);

        var after = (await rig.ShownAsync(EditionCatalog.Mix, 1))!;
        Assert.That(after.Id, Is.Not.EqualTo(before.Id));
        Assert.That(after.Day, Is.EqualTo(before.Day));
        Assert.That(after.Rows, Is.Not.Empty);
        Assert.That(Editions(rig), Is.EqualTo(editions), "one edition a day, as before");
        Assert.That(rig.Count("SELECT count(*) FROM playlist p WHERE kind = 'generated' AND NOT EXISTS (SELECT 1 FROM generated_issue i WHERE i.playlist_id = p.id)"), Is.Zero);
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue_item i WHERE NOT EXISTS (SELECT 1 FROM generated_issue g WHERE g.id = i.issue_id)"), Is.Zero);
    }

    [Test]
    public async Task AMixStaysWhenThereIsNothingToMakeItOfAnyMore()
    {
        await using var rig = await CreateAsync();
        var before = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;

        Assert.That(await rig.Store.PublishAsync([new EditionDraft(EditionCatalog.Mix, 1, before.Day, [])], replace: true), Is.False);

        var after = (await rig.ShownAsync(EditionCatalog.Mix, 1))!;
        Assert.That((after.Id, after.Rows.Count), Is.EqualTo((before.Id, before.Rows.Count)));
    }

    [Test]
    public async Task AListTheEndOfThePowerPrecedesIsNotMade()
    {
        await using var rig = await CreateAsync();
        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        rig.At(3, 4, 12);
        var power = new PowerRig();
        power.Unplug(50);
        using (var run = power.Calm.FollowWork(default))
        using (ScheduledRun.Begin(() => run.Holds))
        {
            power.Phone.IsQuiet = true;
            power.Phone.BatteryLevel = 30;
            Assert.CatchAsync<OperationCanceledException>(() => rig.Service.RunDueAsync(ahead: false, run.Token));
        }

        Assert.That((await rig.ShownAsync(EditionCatalog.Mix, 1))!.Id, Is.EqualTo(mix.Id));
        Assert.That(await rig.Service.RunDueAsync(ahead: false), Is.Positive, "the next run makes it");
        Assert.That((await rig.ShownAsync(EditionCatalog.Mix, 1))!.Id, Is.Not.EqualTo(mix.Id));
    }

    [Test]
    public async Task OnlyAMissedMorningIsToBeCaughtUp()
    {
        await using var rig = await CreateAsync();
        await rig.MakeAsync(EditionCatalog.Mix, 1);
        await rig.Service.RunDueAsync(ahead: false);
        Assert.That(await rig.Service.IsDueAsync(), Is.False);

        rig.At(3, 4, 12);
        Assert.That(await rig.Service.IsDueAsync(), Is.True);
        rig.Switches.Editions = false;
        Assert.That(await rig.Service.IsDueAsync(), Is.False);
        rig.Switches.Editions = true;
        await rig.Service.RunDueAsync(ahead: false);
        Assert.That(await rig.Service.IsDueAsync(), Is.False);
    }

    [Test]
    public async Task WithTheSwitchOffTheLastMixesStayAndNoneIsMade()
    {
        await using var rig = await CreateAsync();
        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        rig.Switches.Editions = false;
        rig.At(3, 4, 12);

        Assert.That(await rig.Service.RunDueAsync(ahead: true), Is.Zero);
        Assert.That(await rig.Service.RunSlotAsync(), Is.False);
        Assert.That((await rig.ShownAsync(EditionCatalog.Mix, 1))!.Id, Is.EqualTo(mix.Id));

        rig.Switches.Editions = true;
        Assert.That(await rig.Service.RunDueAsync(ahead: false), Is.Positive);
        Assert.That((await rig.ShownAsync(EditionCatalog.Mix, 1))!.Id, Is.Not.EqualTo(mix.Id));
    }

    [Test]
    public async Task WithoutNewMusicTheMixesAreMadeOfTheCollection()
    {
        await using var rig = await CreateAsync();
        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        Assert.That(mix.Rows.Count(r => r.NetworkId is not null), Is.Positive);

        rig.Taste.Services.SetDiscoveryCandidatesEnabled(false);
        await rig.Service.RemakeAsync();

        mix = (await rig.ShownAsync(EditionCatalog.Mix, 1))!;
        Assert.That(mix.Rows, Is.Not.Empty);
        Assert.That(mix.Rows.Count(r => r.NetworkId is not null), Is.Zero);
    }

    private static string Editions(EditionRig rig) => string.Join(", ", rig.Taste.Library.Read(c => c.Query(
        "SELECT generator || ' ' || slot || ' ' || issue_date FROM generated_issue ORDER BY 1", r => r.GetString(0))));

    private static async Task<EditionRig> CreateAsync()
    {
        var rig = await EditionRig.CreateAsync();
        for (var i = 0; i < 12; i++)
        {
            await rig.ArtistAsync("Рок " + i, 10, i < 3 ? 1 : 0, "рок");
        }

        for (var i = 0; i < 40; i++)
        {
            await rig.Taste.NetworkTrackAsync("Из сети " + i, "Сеть " + i % 20, ["рок"], id: "n" + i);
        }

        rig.At(3, 2, 12);
        return rig;
    }
}
