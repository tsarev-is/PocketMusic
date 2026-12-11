using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Sources.Telegram;
using TL;

namespace PocketMusic.Tests.Sources.Telegram;

/// <summary>
/// The real adapter at its boundary, without a Telegram account: a local socket stands for the server.
/// </summary>
public sealed class TelegramWireTests
{
    // The 2048-bit safe prime Telegram sends in account.password (g = 3).
    private const string TelegramPrime =
        "c71caeb9c6b1c9048e6c522f70f13f73980d40238e3e21c14934d037563d930f48198a0aa7c14058229493d22530f4dbfa336f6e0ac925139543aed44cce7c37" +
        "20fd51f69458705ac68cd4fe6b6b13abdc9746512969328454f18faf8c595f642477fe96bb2a941d5bcd1d4ac8cc49880708fa9b378e3c4f3a9060bee67cf9a4" +
        "a4a695811051907e162753b56b0f6b410dba74d8a84b2a14b3144e0ef1284754fd17ed950d5965b4b9dd46582db1178d169c6bc465b0d6ff9ca3928fef5b9ae4" +
        "e418fc15e83ebea0f87fa9ff5eed70050ded2849f47bf959d956850ce929851f0d8115f635b105ee2e4e15d04b2454bf6f4fadf034b10403119cd8e3b92fcc5b";

    [Test]
    public async Task TheFirstSignInConnectsBeforeItAsksForTheCode()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var address = "127.0.0.1:" + ((IPEndPoint)server.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var accepted = Task.Run(async () =>
        {
            // The handshake of MTProto starts: the server takes the connection and closes it, as an unreachable Telegram would.
            using var client = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var buffer = new byte[64];
            var read = await client.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            return read;
        });
        using var wire = new TelegramClientWire(new TelegramAppData(12345, "0123456789abcdef0123456789abcdef"), null, "test",
            NullLogger.Instance, address);
        var gates = 0;
        wire.Gate = _ =>
        {
            gates++;
            return Task.CompletedTask;
        };

        var error = Assert.ThrowsAsync<TelegramException>(() => wire.SendCodeAsync("+79000000000", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.That(await accepted, Is.GreaterThan(0), "the connection was opened and the handshake sent before any request");
        Assert.That(error!.Code, Does.Not.Contain("connect to Telegram first").IgnoreCase);
        Assert.That(error.InnerException?.Message ?? "", Does.Not.Contain("You must connect"));
        Assert.That(gates, Is.EqualTo(1), "the connection passed the gate; the code was never asked");
    }

    [Test]
    public async Task TheCloudPasswordLeavesTheAdapterOnlyAsTheSrpProof()
    {
        var password = "секретный-пароль-42";
        var p = BigInteger.Parse("0" + TelegramPrime, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var b = BigInteger.Parse("0" + Convert.ToHexString(Enumerable.Range(1, 255).Select(i => (byte)(i * 7 + 3)).ToArray()),
            NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var srpB = BigInteger.ModPow(3, b, p).ToByteArray(isUnsigned: true, isBigEndian: true);
        var settings = new Account_Password
        {
            flags = Account_Password.Flags.has_password,
            current_algo = new PasswordKdfAlgoSHA256SHA256PBKDF2HMACSHA512iter100000SHA256ModPow
            {
                salt1 = Encoding.ASCII.GetBytes("salt-one"),
                salt2 = Encoding.ASCII.GetBytes("salt-two"),
                g = 3,
                p = Convert.FromHexString(TelegramPrime),
            },
            srp_B = srpB,
            srp_id = 77,
        };

        var check = await TelegramClientWire.PasswordCheckAsync(settings, password);
        Assert.That(check.srp_id, Is.EqualTo(77));
        Assert.That(check.A, Has.Length.EqualTo(256));
        Assert.That(check.M1, Has.Length.EqualTo(32));
        var sent = Convert.ToHexString(check.A) + Convert.ToHexString(check.M1);
        foreach (var form in new[] { Encoding.UTF8.GetBytes(password), Encoding.Unicode.GetBytes(password) })
            Assert.That(sent, Does.Not.Contain(Convert.ToHexString(form)), "the password never goes as text");
        var again = await TelegramClientWire.PasswordCheckAsync(settings, password);
        Assert.That(again.A, Is.Not.EqualTo(check.A), "every proof has its own random part");
    }

    [Test]
    public async Task ARequestTheCallerStoppedWaitingForStillReportsALateWait()
    {
        var running = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<TelegramException>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();

        var call = TelegramCalls.RunAsync(() => running.Task, stop.Token, error => late.TrySetResult(error));
        stop.Cancel();
        Assert.CatchAsync<OperationCanceledException>(() => call);

        running.SetException(new RpcException(420, "FLOOD_WAIT_X", 300));
        var reported = await late.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(reported.Problem, Is.EqualTo(TelegramProblem.FloodWait));
        Assert.That(reported.Wait, Is.EqualTo(TimeSpan.FromMinutes(5)));
    }

    [Test]
    public async Task AnErrorOfARequestThatWasAwaitedIsNotReportedTwice()
    {
        var reported = 0;
        var error = Assert.ThrowsAsync<TelegramException>(() => TelegramCalls.RunAsync<int>(
            () => Task.FromException<int>(new RpcException(420, "FLOOD_WAIT_X", 30)), CancellationToken.None, _ => reported++));
        Assert.That(error!.Problem, Is.EqualTo(TelegramProblem.FloodWait));
        await Task.Delay(50);
        Assert.That(reported, Is.Zero);
    }

    [Test]
    public async Task AFileKeptOnAnotherDataCenterIsAskedThereForTheSamePart()
    {
        var asked = new List<int>();
        var bytes = await TelegramCalls.ChunkAsync(2, async dc =>
        {
            asked.Add(dc);
            await Task.Yield();
            if (dc == 2)
                throw TelegramCalls.Map(new RpcException(303, "FILE_MIGRATE_X", 4))!;
            return [1, 2, 3];
        });
        Assert.That(asked, Is.EqualTo(new[] { 2, 4 }));
        Assert.That(bytes, Is.EqualTo(new byte[] { 1, 2, 3 }));

        // Another error is not a move.
        Assert.ThrowsAsync<TelegramException>(() => TelegramCalls.ChunkAsync(2,
            _ => throw TelegramCalls.Map(new RpcException(400, "FILE_REFERENCE_EXPIRED"))!));
    }

    [Test]
    public async Task PagesAreAskedOneByOneUntilTheLastOneOrTheLimit()
    {
        var offsets = new List<string?>();
        var pages = await TelegramCalls.CollectPagesAsync<string>((offset, _) =>
        {
            offsets.Add(offset);
            return Task.FromResult<string?>(offsets.Count < 3 ? "page" + offsets.Count : null);
        }, 50, CancellationToken.None);
        Assert.That(pages, Is.EqualTo(3));
        Assert.That(offsets, Is.EqualTo(new string?[] { null, "page1", "page2" }));

        var endless = await TelegramCalls.CollectPagesAsync<string>((_, _) => Task.FromResult<string?>("more"), 4, CancellationToken.None);
        Assert.That(endless, Is.EqualTo(4));
    }

    [Test]
    public void TheAnswerThatAsksForTheCloudPasswordDoesNotEndTheSession()
    {
        var error = TelegramCalls.Map(new RpcException(401, "SESSION_PASSWORD_NEEDED"))!;
        Assert.That(error.Problem, Is.Not.EqualTo(TelegramProblem.SessionEnded));
        Assert.That(error.Code, Is.EqualTo("SESSION_PASSWORD_NEEDED"));
        Assert.That(TelegramCalls.Map(new ObjectDisposedException("Client"))!.Problem, Is.EqualTo(TelegramProblem.Unreachable));
    }
}
