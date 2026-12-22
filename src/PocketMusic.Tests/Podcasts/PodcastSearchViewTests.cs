using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Podcasts;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

public sealed class PodcastSearchViewTests
{
    [AvaloniaTest]
    public async Task NoSearchWithoutPressAndNoArtworkUntilSubscription()
    {
        await using var rig = await CreateAsync(search: true);
        using var scene = new PodcastScene(rig, new PodcastSearchRef(), large: true);
        var query = scene.Get<TextBox>("PodcastQuery");
        Assert.That(scene.All<PocketMusic.Search.SearchField>().Single().Box, Is.SameAs(query));
        Assert.That(query.IsFocused, Is.True);
        Assert.That(TextInputOptions.GetReturnKeyType(query), Is.EqualTo(TextInputReturnKeyType.Search));
        query.Text = "космос";
        rig.Library.Time.Advance(TimeSpan.FromMinutes(2));
        scene.Pump();
        Assert.That(rig.Http.Calls, Is.Empty);
        scene.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        scene.Wait(() => !rig.Model.Busy);
        var row = scene.Get<ItemRow>("PodcastResult");
        Assert.That(AutomationProperties.GetName(row.Surface), Is.EqualTo("Nerdcast, Nerdcast, feeds.soundcloud.com, Подписаться"));
        Assert.That(row.Bounds.Width, Is.LessThanOrEqualTo(scene.Window.Width));
        Assert.That(row.Bounds.Height, Is.GreaterThanOrEqualTo(56));
        Assert.That(rig.Http.Calls.Single().Host, Is.EqualTo("itunes.apple.com"));
        rig.Http.Cover = true;
        scene.Click(row.Surface);
        scene.Wait(() => !rig.Model.Busy);
        Assert.That(AutomationProperties.GetName(scene.Get<ItemRow>("PodcastResult").Surface), Does.Contain("Вы подписаны"));
        Assert.That(rig.Http.Calls.Select(u => u.Host), Is.EqualTo(new[] { "itunes.apple.com", "feeds.soundcloud.com", "cover.example" }));
        Assert.That((await rig.Journal.ReadAsync()).Select(e => e.Operation),
            Is.EquivalentTo(new[] { OutboundOperation.PodcastFeed, OutboundOperation.PodcastSearch }));
        scene.Host.Page = new StackPanel(); scene.Pump();
        Assert.That(query.Text, Is.Empty);
        Assert.That(query.CanUndo, Is.False);
        Assert.That(rig.Model.Results, Is.Empty);
    }

    [AvaloniaTest]
    public async Task AFeedThatMovedIsShownAsSubscribed()
    {
        await using var rig = await CreateAsync(search: true);
        using var scene = new PodcastScene(rig, new PodcastSearchRef());
        await rig.Model.FindAsync("космос");
        var found = rig.Model.Results.Single();
        rig.Http.Handler = (r, _) => Task.FromResult(r.RequestUri == found.Feed
            ? new HttpResponseMessage(System.Net.HttpStatusCode.MovedPermanently) { Headers = { Location = new("https://new.example/feed") } }
            : r.RequestUri!.Host == "itunes.apple.com" ? Reply(Fixture("ITunesSearch/normal.json"), "application/json") : Reply(Feed()));
        scene.Pump();

        scene.Click(scene.Get<ItemRow>("PodcastResult").Surface);
        scene.Wait(() => !rig.Model.Busy);

        Assert.That(rig.Model.Shows.Single().Feed.Host, Is.EqualTo("new.example"));
        Assert.That(AutomationProperties.GetName(scene.Get<ItemRow>("PodcastResult").Surface), Does.Contain("Вы подписаны"));

        scene.Dispose();
        rig.Restart();
        using var next = new PodcastScene(rig, new PodcastSearchRef());
        await rig.Model.FindAsync("космос");
        next.Pump();
        Assert.That(AutomationProperties.GetName(next.Get<ItemRow>("PodcastResult").Surface), Does.Contain("Вы подписаны"));

        await rig.Model.RunAsync(_ => rig.Store.RemoveAsync(rig.Model.Shows.Single().Id), "");
        Assert.That(rig.Model.IsSubscribed(found), Is.False);
        Assert.That(await rig.Store.MovedAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task ConsentBeforeFieldAndWithdrawalClearsIt()
    {
        await using var rig = await CreateAsync();
        using var scene = new PodcastScene(rig, new PodcastSearchRef());
        Assert.That(scene.All<TextBox>(), Is.Empty);
        scene.Click(scene.All<Button>().Single(b => AutomationProperties.GetName(b) == "Найти подкаст"));
        Assert.That(scene.Get<TextBlock>("PodcastSearchConsentSheet").Text,
            Does.Contain("Текст").And.Contains("Apple").And.Contains("адресом телефона").And.Contains("подписки и коллекция не отправляются"));
        Assert.That(scene.All<TextBox>(), Is.Empty);
        scene.Click(scene.Get<Button>("PodcastSearchConsentAccept"));
        scene.Wait(() => scene.All<TextBox>().Any());
        Assert.That(rig.Http.Calls, Is.Empty);
        var field = scene.Get<TextBox>("PodcastQuery");
        field.Text = "космос";
        scene.Click(scene.Get<Button>("PodcastFind"));
        scene.Wait(() => !rig.Model.Busy);
        Assert.That(rig.Model.Results, Has.Count.EqualTo(1));
        await rig.Services.PodcastSearch.SetAsync(false);
        scene.Wait(() => !scene.All<TextBox>().Any());
        Assert.That(rig.Model.Results, Is.Empty);
        Assert.That(field.Text, Is.Empty);
    }

    [AvaloniaTest]
    public async Task EmptyOfflineAndUnavailableNeedAnotherPress()
    {
        await using var rig = await CreateAsync(search: true);
        using var scene = new PodcastScene(rig, new PodcastSearchRef());
        rig.Http.Results = "empty";
        await rig.Model.FindAsync("космос");
        Assert.That(rig.Model.Message, Is.EqualTo("Ничего не нашлось"));
        rig.Http.Handler = (_, _) => throw new HttpRequestException();
        await rig.Model.FindAsync("космос");
        Assert.That(rig.Model.Message, Is.EqualTo("Не удалось найти, проверьте сеть"));
        rig.Http.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        await rig.Model.FindAsync("космос");
        Assert.That(rig.Model.Message, Is.EqualTo("Поиск iTunes сейчас недоступен, можно добавить по ссылке"));
        rig.Library.Time.Advance(TimeSpan.FromHours(2));
        scene.Pump();
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(3));
    }
}
