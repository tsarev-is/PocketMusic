using System.Text;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Sources.Telegram;

public sealed class TelegramSessionTests
{
    [Test]
    public async Task FirstOpenAsksForTheDataOfTheAppAndContinueNeedsBothFields()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;

        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.AppData));
        Assert.That(fixture.Session.Status, Is.EqualTo(TelegramStatus.SignedOut));
        Assert.That(TelegramSession.IsAppDataComplete("", TelegramFixture.ApiHash), Is.False);
        Assert.That(TelegramSession.IsAppDataComplete("12345", ""), Is.False);
        Assert.That(TelegramSession.IsAppDataComplete("12345", "not-a-hash"), Is.False);
        Assert.That(TelegramSession.IsAppDataComplete(" 12345 ", TelegramFixture.ApiHash.ToUpperInvariant()), Is.True);
        Assert.That(await fixture.Session.SubmitAppDataAsync("abc", TelegramFixture.ApiHash), Is.EqualTo(TelegramLoginResult.AppDataInvalid));
        Assert.That(fixture.Wire.Calls, Is.Empty);
    }

    [Test]
    public async Task SignInWithoutTwoStepKeepsTheSessionOnlyInTheSecretStoreAndForgetsThePhone()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();

        Assert.That(fixture.Session.Status, Is.EqualTo(TelegramStatus.Ready));
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Ready));
        Assert.That(fixture.Session.Preferences.AccountName, Is.EqualTo("Владелец"));
        Assert.That(fixture.Wire.Calls, Is.EqualTo(new[] { "send_code", "sign_in" }));
        Assert.That(fixture.Wire.Sent.First(), Is.EqualTo("+79000000000"));

        var secret = fixture.Secrets.Values.Values.Single();
        Assert.That(secret, Does.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("session-after-code"))).And.Contain("12345"));
        Assert.That(secret, Does.Not.Contain("79000000000"));
        var settings = fixture.Library.Read(c => c.Scalar<string>("SELECT settings_json FROM source_account WHERE source='Telegram'"))!;
        Assert.That(settings, Does.Not.Contain("79000000000").And.Not.Contain("session").And.Not.Contain(TelegramFixture.ApiHash));

        var login = (await fixture.Journal.ReadAsync()).Single();
        Assert.That(login, Is.EqualTo(new OutboundEntry(OutboundOperation.TelegramLogin, OutboundProvider.Telegram, TempLibrary.Start, true, false)));
    }

    [Test]
    public async Task AWrongCodeKeepsTheCodeStep()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        await fixture.Session.SubmitPhoneAsync("+79000000000");
        fixture.Wire.SignIn = _ => throw new TelegramException(TelegramProblem.CodeInvalid, "PHONE_CODE_INVALID");

        Assert.That(await fixture.Session.SubmitCodeAsync("00000"), Is.EqualTo(TelegramLoginResult.CodeInvalid));
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Code));
        Assert.That(fixture.Session.SignedIn, Is.False);
    }

    [Test]
    public async Task AnExpiredCodeIsSentAgainToTheSameNumber()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        await fixture.Session.SubmitPhoneAsync("+7 900 111 22 33");
        fixture.Wire.SignIn = _ => throw new TelegramException(TelegramProblem.CodeExpired, "PHONE_CODE_EXPIRED");

        Assert.That(await fixture.Session.SubmitCodeAsync("12345"), Is.EqualTo(TelegramLoginResult.CodeExpired));
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Code));

        Assert.That(await fixture.Session.ResendCodeAsync(), Is.EqualTo(TelegramLoginResult.Next));
        Assert.That(fixture.Wire.Sent.Where(sent => sent.StartsWith('+')), Is.EqualTo(new[] { "+79001112233", "+79001112233" }));
        fixture.Wire.SignIn = _ => new(TelegramLoginNext.Done, Account: FakeTelegramWire.Owner);
        Assert.That(await fixture.Session.SubmitCodeAsync("54321"), Is.EqualTo(TelegramLoginResult.Done));
    }

    [Test]
    public async Task AFloodWaitAtSignInIsKeptOverARestartAndNothingIsSentUntilItEnds()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        fixture.Wire.SendCode = _ => throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_720", TimeSpan.FromMinutes(12));

        Assert.That(await fixture.Session.SubmitPhoneAsync("+79000000000"), Is.EqualTo(TelegramLoginResult.FloodWait));
        Assert.That(fixture.Session.WaitLeft, Is.EqualTo(TimeSpan.FromMinutes(12)));
        fixture.Wire.SendCode = _ => new(TelegramLoginNext.Code);
        Assert.That(await fixture.Session.SubmitPhoneAsync("+79000000000"), Is.EqualTo(TelegramLoginResult.FloodWait));
        Assert.That(fixture.Wire.Calls.Count(call => call == "send_code"), Is.EqualTo(1));

        var restarted = fixture.Restart();
        await restarted.Ready;
        fixture.Library.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.That(restarted.WaitLeft, Is.EqualTo(TimeSpan.FromMinutes(1)));
        Assert.That(await restarted.SubmitPhoneAsync("+79000000000"), Is.EqualTo(TelegramLoginResult.FloodWait));
        Assert.That(fixture.Wire.Calls.Count(call => call == "send_code"), Is.EqualTo(1));

        fixture.Library.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(restarted.WaitLeft, Is.Null);
        Assert.That(await restarted.SubmitPhoneAsync("+79000000000"), Is.EqualTo(TelegramLoginResult.Next));
    }

    [Test]
    public async Task AnInterruptedSignInStartsAgainAtThePhoneWithoutASession()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        await fixture.Session.SubmitPhoneAsync("+79000000000");
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Code));
        fixture.Wire.EmitSession("half-made-session");

        var restarted = fixture.Restart();
        await restarted.Ready;
        Assert.That(restarted.Step, Is.EqualTo(TelegramLoginStep.Phone));
        Assert.That(restarted.SignedIn, Is.False);
        Assert.That(fixture.Secrets.Values.Values.Single(), Does.Not.Contain("session").And.Not.Contain(
            Convert.ToBase64String(Encoding.UTF8.GetBytes("half-made-session"))));
    }

    [Test]
    public async Task TwoStepVerificationShowsTheHintAndTheCloudPasswordNeverLeavesAsText()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        await fixture.Session.SubmitPhoneAsync("+79000000000");
        fixture.Wire.SignIn = _ => new(TelegramLoginNext.Password, "имя кота");

        Assert.That(await fixture.Session.SubmitCodeAsync("11111"), Is.EqualTo(TelegramLoginResult.Next));
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Password));
        Assert.That(fixture.Session.PasswordHint, Is.EqualTo("имя кота"));

        fixture.Wire.Password = _ => throw new TelegramException(TelegramProblem.PasswordInvalid, "PASSWORD_HASH_INVALID") { PasswordHint = "имя кота" };
        Assert.That(await fixture.Session.SubmitPasswordAsync("wrong-cloud-pass"), Is.EqualTo(TelegramLoginResult.PasswordInvalid));
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Password));

        fixture.Wire.Password = _ => new(TelegramLoginNext.Done, Account: FakeTelegramWire.Owner);
        Assert.That(await fixture.Session.SubmitPasswordAsync("right-cloud-pass"), Is.EqualTo(TelegramLoginResult.Done));
        Assert.That(fixture.Session.SignedIn, Is.True);
        Assert.That(fixture.Wire.Sent, Has.None.Contains("cloud-pass"));
        Assert.That(fixture.Secrets.Values.Values, Has.None.Contains("cloud-pass"));
        Assert.That(fixture.Library.Log.Entries.Select(entry => entry.Message), Has.None.Contains("cloud-pass"));
        Assert.That(fixture.Library.Read(c => c.Scalar<string>("SELECT group_concat(operation || provider) FROM outbound_log")),
            Does.Not.Contain("cloud-pass"));
    }

    [Test]
    public async Task RejectedDataOfTheAppReturnsToTheirFields()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        fixture.Wire.SendCode = _ => throw new TelegramException(TelegramProblem.AppDataRejected, "API_ID_INVALID");

        Assert.That(await fixture.Session.SubmitPhoneAsync("+79000000000"), Is.EqualTo(TelegramLoginResult.AppDataRejected));
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.AppData));
    }

    [Test]
    public async Task ARestartOpensTheSavedSessionWithoutAnotherSignIn()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Channels = () => [TelegramFixture.Channel()];

        var restarted = fixture.Restart();
        await restarted.Ready;
        Assert.That(restarted.SignedIn, Is.True);
        Assert.That(restarted.Preferences.AccountName, Is.EqualTo("Владелец"));
        var feed = new TelegramFeed(restarted, fixture.Library.Writer, fixture.Library.Log.For<TelegramFeed>());
        Assert.That(await feed.ChannelsAsync(CancellationToken.None), Has.Count.EqualTo(1));

        Assert.That(fixture.Wire.Calls.Count(call => call is "send_code" or "sign_in"), Is.EqualTo(2));
        var (app, session) = fixture.Created.Last();
        Assert.That(app, Is.EqualTo(new TelegramAppData(12345, TelegramFixture.ApiHash)));
        Assert.That(Encoding.UTF8.GetString(session!), Is.EqualTo("session-after-code"));
        Assert.That((await fixture.Journal.ReadAsync()).Select(entry => entry.Operation),
            Is.SupersetOf(new[] { OutboundOperation.TelegramSession, OutboundOperation.TelegramDialogs }));
    }

    [Test]
    public async Task TheConnectionClosesAfterFiveIdleMinutesAndTheNextActionOpensItWithoutASignIn()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        Assert.That(fixture.Session.Connected, Is.True);
        fixture.Wire.EmitSession("session-refreshed");

        fixture.Library.Time.Advance(TelegramSession.IdleTime);
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => !fixture.Session.Connected, "idle close");
        Assert.That(fixture.Secrets.Values.Values.Single(), Does.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("session-refreshed"))));

        await fixture.Feed.ChannelsAsync(CancellationToken.None);
        Assert.That(fixture.Session.Connected, Is.True);
        Assert.That(fixture.Wire.Calls.Count(call => call == "resume"), Is.EqualTo(1));
        Assert.That(Encoding.UTF8.GetString(fixture.Created.Last().Session!), Is.EqualTo("session-refreshed"));
    }

    [Test]
    public async Task SignOutEndsTheSessionInTelegramAndForgetsItKeepingTheChannels()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(TelegramFixture.Channel());

        Assert.That(await fixture.Session.SignOutAsync(), Is.EqualTo(TelegramSignOut.Ended));
        Assert.That(fixture.Wire.Calls, Does.Contain("logout"));
        Assert.That(fixture.Session.Status, Is.EqualTo(TelegramStatus.SignedOut));
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Phone));
        Assert.That(fixture.Secrets.Values.Values.Single(), Does.Not.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("session-after-code"))));
        Assert.That(fixture.Session.Preferences.Channels, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task SignOutWithoutANetworkForgetsTheSessionOnThePhone()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.LogOut = () => throw new TelegramException(TelegramProblem.Unreachable, "SocketException");

        Assert.That(await fixture.Session.SignOutAsync(), Is.EqualTo(TelegramSignOut.LocalOnly));
        Assert.That(fixture.Session.SignedIn, Is.False);
        Assert.That(fixture.Secrets.Values.Values.Single(), Does.Not.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("session-after-code"))));
    }

    [Test]
    public async Task ASessionEndedByAnotherClientIsForgottenAndNotUsedAgain()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var restarted = fixture.Restart();
        await restarted.Ready;
        fixture.Wire.Resume = () => throw new TelegramException(TelegramProblem.SessionEnded, "SESSION_REVOKED");
        var feed = new TelegramFeed(restarted, fixture.Library.Writer, fixture.Library.Log.For<TelegramFeed>());

        var error = Assert.ThrowsAsync<TelegramException>(() => feed.ChannelsAsync(CancellationToken.None));
        Assert.That(error!.Problem, Is.EqualTo(TelegramProblem.SessionEnded));
        Assert.That(restarted.Status, Is.EqualTo(TelegramStatus.SessionEnded));
        Assert.That(fixture.Secrets.Values.Values.Single(), Does.Not.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("session-after-code"))));

        var calls = fixture.Wire.Calls.Count;
        Assert.ThrowsAsync<TelegramException>(() => feed.ChannelsAsync(CancellationToken.None));
        Assert.That(fixture.Wire.Calls.Count, Is.EqualTo(calls));
    }

    [Test]
    public async Task NeitherBackupPartHoldsTheSessionOrThePhoneButTheSelectionStaysInTheOpenPart()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(TelegramFixture.Channel(title: "Selected channel title"));
        var reference = fixture.Secrets.Values.Keys.Single();

        foreach (var part in new[] { TableClass.Open, TableClass.Private })
        {
            var database = Path.Combine(fixture.Library.Root, part + ".db");
            PartBuilder.BuildDatabase(fixture.Library.Database.Path, part, database);
            var bytes = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(database));
            Assert.That(bytes, Does.Not.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("session-after-code"))).And.Not.Contain(reference)
                .And.Not.Contain("79000000000").And.Not.Contain(TelegramFixture.ApiHash));
            if (part == TableClass.Open)
                Assert.That(bytes, Does.Contain("Selected channel title").And.Contain("needs-login"));
            else
                Assert.That(bytes, Does.Not.Contain("Selected channel title"));
        }
    }

    [Test]
    public async Task ARestoredLibraryShowsSignedOutWithTheChannelsSelected()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        await fixture.SelectAsync(TelegramFixture.Channel());
        // A restore on another phone: the reference of the secret is replaced and the secrets of the old phone are not there.
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE source_account SET secret_ref='needs-login' WHERE source='Telegram'"));
        fixture.Secrets.Values.Clear();

        var restored = fixture.Restart();
        await restored.Ready;
        Assert.That(restored.Status, Is.EqualTo(TelegramStatus.SignedOut));
        Assert.That(restored.Step, Is.EqualTo(TelegramLoginStep.AppData));
        Assert.That(restored.Preferences.Channels.Single().Id, Is.EqualTo(100));
    }

    [Test]
    public async Task TheRateLimitAllowsABurstOfFiveThenOneRequestASecond()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        var limiter = new TelegramRateLimiter(fixture.Library.Time);
        for (var i = 0; i < 5; i++)
            Assert.That(limiter.WaitAsync(CancellationToken.None).IsCompletedSuccessfully, Is.True);
        var sixth = limiter.WaitAsync(CancellationToken.None);
        Assert.That(sixth.IsCompleted, Is.False);
        fixture.Library.Time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.That(sixth.IsCompleted, Is.False);
        fixture.Library.Time.Advance(TimeSpan.FromMilliseconds(1));
        await sixth.WaitAsync(TimeSpan.FromSeconds(5));
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 5; i++)
            Assert.That(limiter.WaitAsync(CancellationToken.None).IsCompletedSuccessfully, Is.True, "the burst refills, but never above five");
        Assert.That(limiter.WaitAsync(CancellationToken.None).IsCompleted, Is.False);
    }

    [Test]
    public async Task AFloodWaitOfAnOperationIsSavedAndRefusesEveryRequestUntilItEnds()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.Wire.Channels = () => throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_900", TimeSpan.FromMinutes(15));

        var error = Assert.ThrowsAsync<TelegramException>(() => fixture.Feed.ChannelsAsync(CancellationToken.None));
        Assert.That(error!.Problem, Is.EqualTo(TelegramProblem.FloodWait));
        Assert.That(fixture.Library.Read(c => c.Scalar<long>("SELECT retry_after_utc FROM source_account WHERE source='Telegram'")),
            Is.EqualTo((TempLibrary.Start + TimeSpan.FromMinutes(15)).ToUnixTimeMilliseconds()));

        fixture.Wire.Channels = () => [];
        var restarted = fixture.Restart();
        await restarted.Ready;
        var calls = fixture.Wire.Calls.Count;
        var feed = new TelegramFeed(restarted, fixture.Library.Writer, fixture.Library.Log.For<TelegramFeed>());
        var waiting = Assert.ThrowsAsync<TelegramException>(() => feed.ChannelsAsync(CancellationToken.None));
        Assert.That(waiting!.Wait, Is.EqualTo(TimeSpan.FromMinutes(15)));
        Assert.That(fixture.Wire.Calls.Count, Is.EqualTo(calls));

        fixture.Library.Time.Advance(TimeSpan.FromMinutes(15));
        Assert.That(await feed.ChannelsAsync(CancellationToken.None), Is.Empty);
    }

    [Test]
    public async Task AWrongCodeThenTheRightOneLeavesTheSignInSucceededInTheJournal()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        await fixture.Session.SubmitPhoneAsync("+79000000000");
        fixture.Wire.SignIn = code => code == "11111" ? new(TelegramLoginNext.Done, Account: FakeTelegramWire.Owner)
            : throw new TelegramException(TelegramProblem.CodeInvalid, "PHONE_CODE_INVALID");

        Assert.That(await fixture.Session.SubmitCodeAsync("00000"), Is.EqualTo(TelegramLoginResult.CodeInvalid));
        Assert.That((await fixture.Journal.ReadAsync()).Single(entry => entry.Operation == OutboundOperation.TelegramLogin).Ok, Is.False);
        Assert.That(await fixture.Session.SubmitCodeAsync("11111"), Is.EqualTo(TelegramLoginResult.Done));
        Assert.That((await fixture.Journal.ReadAsync()).Single(entry => entry.Operation == OutboundOperation.TelegramLogin).Ok, Is.True);
    }

    [Test]
    public async Task AnUnfinishedSignInClosesAfterFiveIdleMinutesAndGoesBackToThePhone()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        await fixture.Session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        await fixture.Session.SubmitPhoneAsync("+79000000000");
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Code));
        var disposals = fixture.Wire.Disposals;

        fixture.Library.Time.Advance(TelegramSession.IdleTime - TimeSpan.FromSeconds(1));
        Assert.That(fixture.Session.Step, Is.EqualTo(TelegramLoginStep.Code));
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Session.Step == TelegramLoginStep.Phone, "the idle close");
        Assert.That(fixture.Wire.Disposals, Is.EqualTo(disposals + 1), "the connection of the sign-in is closed");
        Assert.That(await fixture.Session.SubmitCodeAsync("11111"), Is.EqualTo(TelegramLoginResult.CodeExpired));
    }

    [Test]
    public async Task AnOperationRunningPastFiveMinutesKeepsTheConnectionUntilItEnds()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var release = new TaskCompletionSource<IReadOnlyList<TelegramChannel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.ChannelsLater = () => release.Task;
        var running = fixture.Feed.ChannelsAsync(CancellationToken.None);
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Contains("channels"), "the request");

        fixture.Library.Time.Advance(TelegramSession.IdleTime * 2);
        await Task.Delay(50);
        Assert.That(fixture.Session.Connected, Is.True, "the idle close never takes a connection in use");
        release.SetResult([]);
        await running;
        fixture.Library.Time.Advance(TelegramSession.IdleTime);
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => !fixture.Session.Connected, "the idle close after the end");
    }

    [Test]
    public async Task EveryRequestOfACallWaitsForTheRateLimitNotOnlyTheCall()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.Session.Ready;
        var session = fixture.NewSession(new TelegramRateLimiter(fixture.Library.Time, 1, 1));
        fixture.Session.Dispose();
        await session.Ready;
        await session.SubmitAppDataAsync("12345", TelegramFixture.ApiHash);
        await session.SubmitPhoneAsync("+79000000000");
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        var signIn = session.SubmitCodeAsync("11111");
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await signIn, Is.EqualTo(TelegramLoginResult.Done));
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(5));
        fixture.Wire.Calls.Clear();

        // One call of two requests (a page and the next one): the second waits its own turn.
        var call = session.RunAsync(OutboundOperation.TelegramDialogs, async (wire, token) =>
        {
            await wire.ChannelsAsync(token);
            return await wire.ChannelsAsync(token);
        }, CancellationToken.None);
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Count == 1, "the first request");
        await Task.Delay(50);
        Assert.That(fixture.Wire.Calls, Has.Count.EqualTo(1), "the second request waits for the limit");
        fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
        await call.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(fixture.Wire.Calls, Has.Count.EqualTo(2));
        session.Dispose();
    }

    [Test]
    public async Task AWaitClosesTheConnectionSoNothingGoesOutDuringThePause()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var disposals = fixture.Wire.Disposals;
        fixture.Wire.Channels = () => throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_60", TimeSpan.FromMinutes(1));

        Assert.ThrowsAsync<TelegramException>(() => fixture.Feed.ChannelsAsync(CancellationToken.None));
        Assert.That(fixture.Session.Connected, Is.False);
        Assert.That(fixture.Wire.Disposals, Is.EqualTo(disposals + 1));
    }

    [TestCase(10, 1)]
    [TestCase(1, 10)]
    public async Task ParallelWaitsKeepTheLongerTermWhateverOrderTheyEndIn(int firstMinutes, int secondMinutes)
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var answers = new[]
        {
            new TaskCompletionSource<IReadOnlyList<TelegramChannel>>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<IReadOnlyList<TelegramChannel>>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var asked = 0;
        fixture.Wire.ChannelsLater = () => answers[Interlocked.Increment(ref asked) - 1].Task;
        var first = fixture.Feed.ChannelsAsync(CancellationToken.None);
        var second = fixture.Feed.ChannelsAsync(CancellationToken.None);
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => Volatile.Read(ref asked) == 2, "both requests");

        // The answers end one after the other; which call got which answer does not matter.
        answers[0].SetException(new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT", TimeSpan.FromMinutes(firstMinutes)));
        var ended = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(ended.IsFaulted, Is.True);
        answers[1].SetException(new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT", TimeSpan.FromMinutes(secondMinutes)));
        Assert.ThrowsAsync<TelegramException>(() => first.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.ThrowsAsync<TelegramException>(() => second.WaitAsync(TimeSpan.FromSeconds(10)));

        var longer = (TempLibrary.Start + TimeSpan.FromMinutes(Math.Max(firstMinutes, secondMinutes))).ToUnixTimeMilliseconds();
        Assert.That(fixture.Session.RetryAfter?.ToUnixTimeMilliseconds(), Is.EqualTo(longer));
        Assert.That(fixture.Library.Read(c => c.Scalar<long>("SELECT retry_after_utc FROM source_account WHERE source='Telegram'")), Is.EqualTo(longer));
    }

    [Test]
    public async Task AShorterWaitNeverShortensALongerOneAlreadySaved()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        // A longer term was saved by a write the session did not see yet.
        var saved = (TempLibrary.Start + TimeSpan.FromMinutes(20)).ToUnixTimeMilliseconds();
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE source_account SET retry_after_utc=@until WHERE source='Telegram'",
            ("@until", saved)));
        fixture.Wire.Channels = () => throw new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_30", TimeSpan.FromSeconds(30));

        Assert.ThrowsAsync<TelegramException>(() => fixture.Feed.ChannelsAsync(CancellationToken.None));
        Assert.That(fixture.Library.Read(c => c.Scalar<long>("SELECT retry_after_utc FROM source_account WHERE source='Telegram'")), Is.EqualTo(saved));
        Assert.That(fixture.Session.RetryAfter?.ToUnixTimeMilliseconds(), Is.EqualTo(saved));
    }

    [Test]
    public async Task ARevokedSessionStopsTheRequestsInFlightAndAdmitsNoNewOne()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var channel = TelegramFixture.Channel();
        var revoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Search = async (_, query, _, _, token) =>
        {
            if (query == "a")
            {
                await revoke.Task;
                throw new TelegramException(TelegramProblem.SessionEnded, "SESSION_REVOKED");
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        };
        Task<IReadOnlyList<TelegramAudio>> Ask(string query) => fixture.Session.RunAsync(OutboundOperation.TelegramSearch,
            (wire, token) => wire.SearchAsync(channel, query, TelegramFilter.Music, 0, 0, 50, token), CancellationToken.None);
        var a = Ask("a");
        var b = Ask("b");
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Count(call => call.StartsWith("search", StringComparison.Ordinal)) == 2,
            "both requests");

        revoke.SetResult();
        Assert.That(Assert.ThrowsAsync<TelegramException>(() => a.WaitAsync(TimeSpan.FromSeconds(10)))!.Problem, Is.EqualTo(TelegramProblem.SessionEnded));
        Assert.That(Assert.ThrowsAsync<TelegramException>(() => b.WaitAsync(TimeSpan.FromSeconds(5)))!.Problem, Is.EqualTo(TelegramProblem.SessionEnded),
            "the request in flight stops");
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Session.Step == TelegramLoginStep.Phone, "the session forgotten");
        Assert.That(fixture.Session.Status, Is.EqualTo(TelegramStatus.SessionEnded));
        Assert.That(fixture.Secrets.Values.Values.Single(), Does.Not.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("session-after-code"))));

        var calls = fixture.Wire.Calls.Count;
        var created = fixture.Created.Count;
        Assert.That(Assert.ThrowsAsync<TelegramException>(() => Ask("c"))!.Problem, Is.EqualTo(TelegramProblem.SessionEnded));
        Assert.That(fixture.Wire.Calls.Count, Is.EqualTo(calls));
        Assert.That(fixture.Created.Count, Is.EqualTo(created));
    }

    [Test]
    public async Task SignOutWhileTheSessionOpensKeepsNoConnectionAndSendsNoRequestOfTheAccount()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var session = fixture.Restart();
        await session.Ready;
        var resume = new TaskCompletionSource<TelegramAccount>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.ResumeLater = _ => resume.Task;
        var feed = new TelegramFeed(session, fixture.Library.Writer, fixture.Library.Log.For<TelegramFeed>());
        var channels = feed.ChannelsAsync(CancellationToken.None);
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Contains("resume"), "the session opening");

        var signOut = session.SignOutAsync();
        Assert.That(session.SignedIn, Is.False, "the admission closes at the press");
        fixture.Wire.ResumeLater = null;
        resume.SetResult(FakeTelegramWire.Owner);

        Assert.That(Assert.ThrowsAsync<TelegramException>(() => channels.WaitAsync(TimeSpan.FromSeconds(10)))!.Problem, Is.EqualTo(TelegramProblem.SignedOut));
        Assert.That(await signOut.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(TelegramSignOut.Ended));
        Assert.That(fixture.Wire.Calls, Does.Not.Contain("channels"));
        Assert.That(fixture.Wire.Calls, Does.Contain("logout"));
        Assert.That(session.Connected, Is.False);
        Assert.That(session.Step, Is.EqualTo(TelegramLoginStep.Phone));
        Assert.That(fixture.Secrets.Values.Values.Single(), Does.Not.Contain(Convert.ToBase64String(Encoding.UTF8.GetBytes("session-after-code"))));
    }

    [Test]
    public async Task ACallTheCallerLeftClosesTheConnectionOnlyAfterTheOtherOperationsAndItsLateWaitIsKept()
    {
        await using var fixture = await TelegramFixture.CreateAsync();
        await fixture.SignInAsync();
        var channel = TelegramFixture.Channel();
        var other = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Wire.Search = async (_, query, _, _, token) =>
        {
            if (query == "other")
                await other.Task;
            else
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        };
        using var stop = new CancellationTokenSource();
        var left = fixture.Session.RunAsync(OutboundOperation.TelegramSearch,
            (wire, token) => wire.SearchAsync(channel, "left", TelegramFilter.Music, 0, 0, 50, token), stop.Token);
        var parallel = fixture.Session.RunAsync(OutboundOperation.TelegramSearch,
            (wire, token) => wire.SearchAsync(channel, "other", TelegramFilter.Music, 0, 0, 50, token), CancellationToken.None);
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Wire.Calls.Count(call => call.StartsWith("search", StringComparison.Ordinal)) == 2,
            "both requests");

        stop.Cancel();
        Assert.CatchAsync<OperationCanceledException>(() => left.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(fixture.Session.Connected, Is.True, "another operation still uses the connection");
        other.SetResult();
        await parallel.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(fixture.Session.Connected, Is.False, "the connection with a left request closes when nothing uses it");

        // The request the caller left gets its answer later: a wait still reaches the session.
        fixture.Wire.EmitLate(new TelegramException(TelegramProblem.FloodWait, "FLOOD_WAIT_120", TimeSpan.FromMinutes(2)));
        await Tests.Acquisition.DownloadHarness.WaitUntilAsync(() => fixture.Session.WaitLeft is not null, "the late wait");
        Assert.That(fixture.Session.WaitLeft, Is.EqualTo(TimeSpan.FromMinutes(2)));
    }
}
