using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Tmds.DBus.Protocol;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Keeps the key in the keyring of the desktop (GNOME Keyring, KWallet, KeePassXC) through the Secret Service of the session bus.
/// It never asks for a password: a locked keyring counts as one that cannot be read now.
/// </summary>
/// <param name="label">
/// The name the keyring shows for the key.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
internal sealed class SecretService(string label, ILogger<SecretService> logger) : IKeyPlace
{
    private const string Service = "org.freedesktop.secrets", Root = "/org/freedesktop/secrets", Collection = Root + "/aliases/default";
    private const string Prefix = "org.freedesktop.Secret.";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
    private static readonly Dictionary<string, string> Marks = new() { ["application"] = "com.pocketmusic", ["purpose"] = "device-key" };

    /// <inheritdoc />
    public byte[]? Read() => Run(ReadAsync);

    /// <inheritdoc />
    public bool Write(byte[] key) => Try(bus => WriteAsync(bus, key));

    /// <inheritdoc />
    public void Delete() => Try(async bus =>
    {
        foreach (var item in (await SearchAsync(bus).ConfigureAwait(false)).Unlocked)
            await bus.CallMethodAsync(Message(bus, item, "Item", "Delete", null, (ref MessageWriter _) => { })).ConfigureAwait(false);
        return true;
    });

    private static async Task<byte[]?> ReadAsync(DBusConnection bus)
    {
        var (unlocked, locked) = await SearchAsync(bus).ConfigureAwait(false);
        if (unlocked.Count == 0)
        {
            // The key is there: another one must not take its place, or the saved secrets are lost.
            return locked ? throw new CryptographicException("The keyring is locked.") : null;
        }

        var session = await OpenAsync(bus).ConfigureAwait(false);
        var text = await bus.CallMethodAsync(Message(bus, unlocked[0], "Item", "GetSecret", "o", (ref MessageWriter writer) => writer.WriteObjectPath(session)),
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                reader.AlignStruct();
                _ = reader.ReadObjectPathAsString();
                _ = reader.ReadArrayOfByte();
                return reader.ReadArrayOfByte();
            }).ConfigureAwait(false);
        return Convert.FromBase64String(Encoding.ASCII.GetString(text));
    }

    private async Task<bool> WriteAsync(DBusConnection bus, byte[] key)
    {
        var session = await OpenAsync(bus).ConfigureAwait(false);
        var prompt = await bus.CallMethodAsync(Message(bus, Collection, "Collection", "CreateItem", "a{sv}(oayays)b", (ref MessageWriter writer) =>
        {
            var properties = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString(Prefix + "Item.Label");
            writer.WriteVariantString(label);
            writer.WriteDictionaryEntryStart();
            writer.WriteString(Prefix + "Item.Attributes");
            writer.WriteSignature("a{ss}");
            WriteMarks(ref writer);
            writer.WriteDictionaryEnd(properties);
            writer.WriteStructureStart();
            writer.WriteObjectPath(session);
            writer.WriteArray(Array.Empty<byte>());
            writer.WriteArray(Encoding.ASCII.GetBytes(Convert.ToBase64String(key)));
            writer.WriteString("text/plain");
            writer.WriteBool(true);
        }), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            _ = reader.ReadObjectPathAsString();
            return reader.ReadObjectPathAsString();
        }).ConfigureAwait(false);
        // A locked keyring answers with a question for the owner instead of an item.
        return prompt == "/" && await ReadAsync(bus).ConfigureAwait(false) is { } kept && CryptographicOperations.FixedTimeEquals(kept, key);
    }

    private static Task<(IReadOnlyList<string> Unlocked, bool Locked)> SearchAsync(DBusConnection bus) =>
        bus.CallMethodAsync(Message(bus, Root, "Service", "SearchItems", "a{ss}", WriteMarks), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            IReadOnlyList<string> unlocked = [.. reader.ReadArrayOfObjectPath().Select(path => path.ToString())];
            return (unlocked, reader.ReadArrayOfObjectPath().Length > 0);
        });

    // The secret goes over the socket of the owner's own session, which other accounts cannot read.
    private static Task<string> OpenAsync(DBusConnection bus) =>
        bus.CallMethodAsync(Message(bus, Root, "Service", "OpenSession", "sv", (ref MessageWriter writer) =>
        {
            writer.WriteString("plain");
            writer.WriteVariantString("");
        }), static (Message message, object? _) =>
        {
            var reader = message.GetBodyReader();
            _ = reader.ReadVariantValue();
            return reader.ReadObjectPathAsString();
        });

    private static void WriteMarks(ref MessageWriter writer)
    {
        var start = writer.WriteDictionaryStart();
        foreach (var (name, value) in Marks)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString(name);
            writer.WriteString(value);
        }

        writer.WriteDictionaryEnd(start);
    }

    private delegate void Body(ref MessageWriter writer);

    private static MessageBuffer Message(DBusConnection bus, string path, string type, string member, string? signature, Body body)
    {
        var writer = bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination: Service, path: path, @interface: Prefix + type, member: member, signature: signature);
            body(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private bool Try(Func<DBusConnection, Task<bool>> work)
    {
        try
        {
            return Run(work);
        }
        catch (CryptographicException exception)
        {
            logger.LogInformation($"The keyring of the desktop is not available ({(exception.InnerException ?? exception).GetType().Name}).");
            return false;
        }
    }

    private static T Run<T>(Func<DBusConnection, Task<T>> work)
    {
        if (DBusAddress.Session is not { Length: > 0 } address)
            throw new NoKeyPlaceException();
        try
        {
            // The callers are not asynchronous, and the thread of the window must not be waited for.
            return Task.Run(async () =>
            {
                using var bus = new DBusConnection(address);
                return await TalkAsync(bus).WaitAsync(Limit).ConfigureAwait(false);
            }).GetAwaiter().GetResult();
        }
        catch (DBusErrorReplyException exception) when (exception.ErrorName is "org.freedesktop.DBus.Error.ServiceUnknown" or "org.freedesktop.DBus.Error.NameHasNoOwner")
        {
            throw new NoKeyPlaceException();
        }
        catch (Exception exception) when (exception is DBusExceptionBase or TimeoutException or FormatException or IOException or ObjectDisposedException)
        {
            // It may keep a key: like a locked one, it is not given another.
            throw new CryptographicException("The keyring does not answer.", exception);
        }

        async Task<T> TalkAsync(DBusConnection bus)
        {
            await bus.ConnectAsync().ConfigureAwait(false);
            return await work(bus).ConfigureAwait(false);
        }
    }
}
