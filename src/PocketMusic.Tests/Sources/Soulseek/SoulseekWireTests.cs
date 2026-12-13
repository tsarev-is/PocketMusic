using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PocketMusic.Core.Sources.Soulseek;

namespace PocketMusic.Tests.Sources.Soulseek;

public sealed class SoulseekWireTests
{
    [TestCase(null, false, "Connected")]
    [TestCase("INVALIDPASS", false, "WrongPassword")]
    [TestCase("INVALIDUSERNAME", false, "InvalidUsername")]
    [TestCase("INVALIDVERSION", false, "Unreachable")]
    [TestCase("SVRFULL", false, "Unreachable")]
    [TestCase(null, true, "ConnectedWithoutListener")]
    public async Task LoopbackLoginSendsZeroSharesAndReportsTheServerDecision(string? refusal, bool busyPort, string expected)
    {
        var accepted = refusal is null;
        await using var fixture = await SoulseekFixture.CreateAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var occupied = new TcpListener(IPAddress.Any, 0);
        occupied.Start();
        using var wire = new SoulseekWire(fixture.Shares, fixture.Library.Time, fixture.Library.Log.For<SoulseekWire>(),
            (IPEndPoint)listener.LocalEndpoint, listenPort: ((IPEndPoint)occupied.LocalEndpoint).Port);
        var login = wire.LoginAsync("fake-owner", "fake-pass", listen: busyPort, limit.Token);
        using var socket = await listener.AcceptTcpClientAsync(limit.Token);
        using var stream = socket.GetStream();

        var request = await ReadFrameAsync(stream, limit.Token);
        using var reader = new BinaryReader(new MemoryStream(request));
        Assert.That(reader.ReadInt32(), Is.EqualTo(1));
        Assert.That(ReadString(reader), Is.EqualTo("fake-owner"));
        Assert.That(ReadString(reader), Is.EqualTo("fake-pass"));
        Assert.That(reader.ReadInt32(), Is.EqualTo(170));
        _ = ReadString(reader);
        Assert.That(reader.ReadInt32(), Is.EqualTo(SoulseekWire.ClientMinorVersion));

        using var bytes = new MemoryStream();
        using var response = new BinaryWriter(bytes);
        response.Write(1);
        response.Write(accepted);
        WriteString(response, refusal ?? "Welcome");
        if (accepted)
        {
            response.Write(new byte[] { 1, 0, 0, 127 });
            WriteString(response, "");
            response.Write(false);
        }

        await stream.WriteAsync(BitConverter.GetBytes((int)bytes.Length), limit.Token);
        await stream.WriteAsync(bytes.ToArray(), limit.Token);
        Assert.That(await login, Is.EqualTo(Enum.Parse<SoulseekLoginResult>(expected)));
        if (accepted)
        {
            byte[] frame;
            do
            {
                frame = await ReadFrameAsync(stream, limit.Token);
            }
            while (BinaryPrimitives.ReadInt32LittleEndian(frame) != 35);

            Assert.That(frame.AsSpan(4).ToArray(), Is.EqualTo(new byte[8]));
        }
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var data = new byte[BinaryPrimitives.ReadInt32LittleEndian(header)];
        await stream.ReadExactlyAsync(data, token);
        return data;
    }

    private static string ReadString(BinaryReader reader) => Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32()));

    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
}
