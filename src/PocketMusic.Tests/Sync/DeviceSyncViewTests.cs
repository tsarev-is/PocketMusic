using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Sync;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Sync;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Sync;

/// <summary>
/// The page of the sync on both devices.
/// </summary>
public sealed class DeviceSyncViewTests
{
    private sealed class FakeScanner : ISyncScanner
    {
        public (SyncScanEnd, string?) Answer { get; set; }

        public Task<(SyncScanEnd End, string? Text)> ScanAsync() => Task.FromResult(Answer);
    }

    private static T? Find<T>(Control page, string name) where T : Control =>
        page.GetVisualDescendants().OfType<T>().FirstOrDefault(control => control.Name == name && control.IsEffectivelyVisible);

    private static void Click(Control page, string name) =>
        (Find<Button>(page, name) ?? throw new AssertionException("No button " + name + ": " + Texts(page))).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private static string Texts(Control page) => string.Join(" | ", page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text));

    private static Task Until(Func<bool> done, string what) => DownloadHarness.WaitUntilAsync(done, what);

    [AvaloniaTest]
    public async Task ThePhoneScans_BothShowTheResult_AndAForgottenDeviceNeedsACode()
    {
        await using var pair = await SyncPair.CreateAsync();
        await pair.Host.PutAsync(("One", 1), ("Two", 2));
        var scanner = new FakeScanner { Answer = (SyncScanEnd.Denied, null) };
        var computer = new DeviceSyncView(new(pair.Host.Device), isPhone: false);
        var phone = new DeviceSyncView(new(pair.Guest.Device, scanner), isPhone: true);
        var there = DesignTestApp.Show(new SheetHost { Page = computer });
        var here = DesignTestApp.Show(new SheetHost { Page = phone });
        try
        {
            await Until(() => Find<QrPicture>(computer, "SyncCode") is not null, "the code");
            Assert.That(SyncCode.Parse(Find<TextBlock>(computer, "SyncTypedCode")!.Text), Is.Not.Null);

            Click(phone, "SyncScan");
            await Until(() => Texts(phone).Contains(Strings.Sync_CameraDenied, StringComparison.Ordinal), "the way without the camera");
            Assert.That(Find<Button>(phone, "SyncType"), Is.Not.Null);

            scanner.Answer = (SyncScanEnd.Read, "https://example.org");
            Click(phone, "SyncScan");
            await Until(() => Texts(phone).Contains(Strings.Sync_BadCode, StringComparison.Ordinal), "a foreign code");
            Click(phone, "SyncAgain");

            scanner.Answer = (SyncScanEnd.Read, pair.Host.Device.Status.Offer!.Picture);
            await Until(() => Find<Button>(phone, "SyncScan") is not null, "the first page");
            Click(phone, "SyncScan");
            await Until(() => Find<Button>(phone, "SyncDone") is not null && Find<Button>(computer, "SyncDone") is not null, "the results");
            Assert.That(Texts(phone), Does.Contain(string.Format(Strings.Sync_Added, "2")).And.Contain(string.Format(Strings.Sync_Done, "Computer")));
            Assert.That(Texts(computer), Does.Contain(Strings.Sync_NothingChanged).And.Contain(string.Format(Strings.Sync_Done, "Phone")));

            Click(phone, "SyncDone");
            await Until(() => Find<Button>(phone, "SyncNow") is not null, "the button of the known computer");
            Click(computer, "SyncDone");
            await Until(() => Find<QrPicture>(computer, "SyncCode") is not null && Texts(computer).Contains(Strings.Sync_ComputerKnown, StringComparison.Ordinal), "the next code");

            var forget = phone.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Name == "SyncForget");
            ((Button)forget.FocusTarget).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Until(() => Find<Button>(here, "SyncForgetConfirm") is not null, "the question");
            Click(here, "SyncForgetConfirm");
            await Until(() => Find<Button>(phone, "SyncNow") is null && Find<Button>(phone, "SyncScan") is not null, "the first page again");
        }
        finally
        {
            here.Close();
            there.Close();
        }

        await SyncPair.UntilAsync(() => pair.Host.Device.Port == 0);
    }

    [AvaloniaTest]
    public async Task TheComputerLetsNobodyIn_WhileAnotherTabIsOpen()
    {
        await using var pair = await SyncPair.CreateAsync();
        await using var shell = ShellHarness.Create();
        shell.Navigator.Pages.Register<DeviceSyncRef>(_ => new DeviceSyncViewModel(pair.Host.Device), model => new DeviceSyncView((DeviceSyncViewModel)model, isPhone: false));
        Assert.That(shell.Navigator.Open(new DeviceSyncRef()), Is.True);
        await Until(() => pair.Host.Device.Port != 0, "the page listens");
        var (own, other) = (shell.Shell.SelectedTab.Id, shell.Shell.Tabs.First(tab => tab != shell.Shell.SelectedTab).Id);

        shell.Shell.SelectTab(other);
        await Until(() => pair.Host.Device.Port == 0, "the port is closed");

        shell.Shell.SelectTab(own);
        await Until(() => pair.Host.Device.Port != 0, "the page listens again");
    }

    [AvaloniaTest]
    public async Task APhoneWithItsScreenOff_DrawsTheResultWhenTheOwnerIsBack()
    {
        await using var pair = await SyncPair.CreateAsync();
        await using var shell = ShellHarness.Create();
        var page = new DeviceSyncView(new(pair.Guest.Device), isPhone: true);
        shell.Navigator.Pages.Register<DeviceSyncRef>(_ => new DeviceSyncViewModel(pair.Guest.Device), _ => page);
        Assert.That(shell.Navigator.Open(new DeviceSyncRef()), Is.True);
        await Until(() => Find<Button>(page, "SyncScan") is not null, "the first page");

        shell.Shell.IsInBackground = true;
        await pair.SyncedAsync();
        await Task.Delay(100);
        shell.Pump();
        Assert.That(Find<Button>(page, "SyncDone"), Is.Null);

        shell.Shell.IsInBackground = false;
        await Until(() => Find<Button>(page, "SyncDone") is not null, "the result");
    }

    [AvaloniaTest]
    public async Task Removals_AreAskedOnThePage_ByName()
    {
        await using var pair = await SyncPair.CreateAsync();
        pair.Guest.Decision = null;
        await pair.Host.PutAsync([.. Enumerable.Range(1, 12).Select(n => ($"Track {n}", n))]);
        await pair.SyncedAsync();
        pair.Host.Device.Dismiss();
        pair.Guest.Device.Dismiss();
        await pair.Host.Library.Commands.TrashTracksAsync([.. Enumerable.Range(1, 8).Select(n => pair.Host.Track($"Track {n}"))]);
        pair.Host.Device.Open();
        var phone = new DeviceSyncView(new(pair.Guest.Device), isPhone: true);
        var window = DesignTestApp.Show(new SheetHost { Page = phone });
        try
        {
            await Until(() => Find<Button>(phone, "SyncNow") is not null, "the button");
            Click(phone, "SyncNow");
            await Until(() => Find<Button>(phone, "SyncKeep") is not null, "the question");
            Assert.That(Texts(phone), Does.Contain(string.Format(Strings.Sync_QuestionTracks, 8, string.Format(Strings.Sync_QuestionMore, string.Join(", ", Enumerable.Range(1, 5).Select(n => string.Format(Strings.Health_Quoted, $"Track {n}"))), 3))));
            Click(phone, "SyncKeep");
            await Until(() => Find<Button>(phone, "SyncDone") is not null, "the result");
            Assert.That(pair.Host.Library.Count("SELECT count(*) FROM track WHERE state = 'active'"), Is.EqualTo(12), "they are back on the computer");
        }
        finally
        {
            window.Close();
        }
    }
}
