using System.Net.Sockets;

namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// What went wrong in a request to Telegram, in the terms the owner sees.
/// </summary>
public enum TelegramProblem
{
    /// <summary>
    /// Telegram refused <c>api_id</c> or <c>api_hash</c>.
    /// </summary>
    AppDataRejected,

    /// <summary>
    /// The phone number is wrong.
    /// </summary>
    PhoneInvalid,

    /// <summary>
    /// The code is wrong.
    /// </summary>
    CodeInvalid,

    /// <summary>
    /// The code expired: «Код устарел».
    /// </summary>
    CodeExpired,

    /// <summary>
    /// The cloud password is wrong.
    /// </summary>
    PasswordInvalid,

    /// <summary>
    /// Telegram asked to wait (FLOOD_WAIT): no request is sent until the term ends.
    /// </summary>
    FloodWait,

    /// <summary>
    /// The session was ended by another client or the account is gone: «Сессия завершена».
    /// </summary>
    SessionEnded,

    /// <summary>
    /// The servers of Telegram do not answer from the current network.
    /// </summary>
    Unreachable,

    /// <summary>
    /// The file reference expired; the message is read again.
    /// </summary>
    FileReferenceExpired,

    /// <summary>
    /// The message was deleted from the channel: «Удалено из канала».
    /// </summary>
    MessageMissing,

    /// <summary>
    /// Telegram does not allow the file to be downloaded (protected content, size limit).
    /// </summary>
    Forbidden,

    /// <summary>
    /// The channel was deleted or the account left it.
    /// </summary>
    ChannelUnavailable,

    /// <summary>
    /// The operation is not in the list of the allowed outbound operations, or the owner switched it off.
    /// </summary>
    NotAllowed,

    /// <summary>
    /// The account is not signed in.
    /// </summary>
    SignedOut,

    /// <summary>
    /// Any other refusal.
    /// </summary>
    Other,
}

/// <summary>
/// A request to Telegram failed.
/// </summary>
/// <param name="problem">
/// What went wrong.
/// </param>
/// <param name="code">
/// The technical name of the error, shown only in «Подробности».
/// </param>
/// <param name="wait">
/// The term of a FLOOD_WAIT.
/// </param>
/// <param name="inner">
/// The cause.
/// </param>
public sealed class TelegramException(TelegramProblem problem, string? code = null, TimeSpan? wait = null, Exception? inner = null)
    : IOException("Telegram: " + problem, inner)
{
    /// <summary>
    /// What went wrong.
    /// </summary>
    public TelegramProblem Problem { get; } = problem;

    /// <summary>
    /// The technical name of the error.
    /// </summary>
    public string Code { get; } = code ?? problem.ToString();

    /// <summary>
    /// The term Telegram asked to wait.
    /// </summary>
    public TimeSpan? Wait { get; } = wait;

    /// <summary>
    /// The password hint after a wrong cloud password.
    /// </summary>
    public string? PasswordHint { get; init; }
}

/// <summary>
/// The account after a sign-in.
/// </summary>
/// <param name="Id">
/// The user ID.
/// </param>
/// <param name="Name">
/// The name shown in «Вход выполнен».
/// </param>
/// <param name="Premium">
/// Whether the account has Telegram Premium.
/// </param>
public sealed record TelegramAccount(long Id, string Name, bool Premium);

/// <summary>
/// The step of a sign-in after a request.
/// </summary>
internal enum TelegramLoginNext
{
    Code,
    Password,
    Done,
}

/// <summary>
/// The answer of a step of the sign-in.
/// </summary>
internal sealed record TelegramLoginReply(TelegramLoginNext Next, string? PasswordHint = null, TelegramAccount? Account = null);

/// <summary>
/// Which messages a search in a chat returns.
/// </summary>
internal enum TelegramFilter
{
    /// <summary>
    /// Audio messages (<c>inputMessagesFilterMusic</c>).
    /// </summary>
    Music,

    /// <summary>
    /// Documents (<c>inputMessagesFilterDocument</c>); the app keeps those with an audio type or extension.
    /// </summary>
    Document,
}

/// <summary>
/// One page of the global search.
/// </summary>
/// <param name="Items">
/// The messages.
/// </param>
/// <param name="Next">
/// The offset of the next page, or <see langword="null"/> when there is none.
/// </param>
/// <param name="PaidContinuation">
/// Whether Telegram offers to go on only for Stars; the app never pays.
/// </param>
internal sealed record TelegramGlobalPage(IReadOnlyList<TelegramAudio> Items, TelegramGlobalOffset? Next, bool PaidContinuation = false);

/// <summary>
/// The position of the next page of the global search.
/// </summary>
internal sealed record TelegramGlobalOffset(int Rate, TelegramPeer? Peer, int MessageId);

/// <summary>
/// The data of the app the owner registered.
/// </summary>
internal sealed record TelegramAppData(int ApiId, string ApiHash);

/// <summary>
/// A connection to Telegram under the owner's account. Only read requests and the sign-in: the account never joins, forwards or sends.
/// </summary>
internal interface ITelegramWire : IDisposable
{
    /// <summary>
    /// The full session after every change; the owner of the wire stores it in the secret store.
    /// </summary>
    event EventHandler<byte[]>? SessionChanged;

    /// <summary>
    /// The error of a request whose caller had already stopped waiting (a cancelled download, the end of the 8 s of a search): a late
    /// FLOOD_WAIT or the end of the session still reaches the owner of the wire.
    /// </summary>
    event EventHandler<TelegramException>? LateFailure;

    /// <summary>
    /// Awaited before every request the wire sends, also inside a call that takes several requests (pages, the password check): the
    /// rate limit and the FLOOD_WAIT term of the owner; it throws when nothing may be sent.
    /// </summary>
    Func<CancellationToken, Task>? Gate { get; set; }

    /// <summary>
    /// Sends the code to the phone number.
    /// </summary>
    Task<TelegramLoginReply> SendCodeAsync(string phone, CancellationToken token);

    /// <summary>
    /// Checks the code.
    /// </summary>
    Task<TelegramLoginReply> SignInAsync(string code, CancellationToken token);

    /// <summary>
    /// Checks the cloud password through SRP; the password does not leave the phone as text.
    /// </summary>
    Task<TelegramLoginReply> CheckPasswordAsync(string password, CancellationToken token);

    /// <summary>
    /// Opens the saved session.
    /// </summary>
    Task<TelegramAccount> ResumeAsync(CancellationToken token);

    /// <summary>
    /// Ends the session on the side of Telegram.
    /// </summary>
    Task LogOutAsync(CancellationToken token);

    /// <summary>
    /// The channels the account is subscribed to.
    /// </summary>
    Task<IReadOnlyList<TelegramChannel>> ChannelsAsync(CancellationToken token);

    /// <summary>
    /// Searches one chat, newest first; an empty query lists its newest messages of the filter. Only messages newer than
    /// <paramref name="minId"/> and, when it is not zero, older than <paramref name="offsetId"/> come back.
    /// </summary>
    Task<IReadOnlyList<TelegramAudio>> SearchAsync(TelegramChannel channel, string query, TelegramFilter filter, int minId, int offsetId,
        int limit, CancellationToken token);

    /// <summary>
    /// Searches audio in all chats of the account.
    /// </summary>
    Task<TelegramGlobalPage> SearchGlobalAsync(string query, TelegramGlobalOffset? offset, int limit, CancellationToken token);

    /// <summary>
    /// Reads a message again (a fresh file reference); <see langword="null"/> when it was deleted.
    /// </summary>
    Task<TelegramAudio?> MessageAsync(TelegramPeer peer, int messageId, CancellationToken token);

    /// <summary>
    /// Reads a part of a file, from the data center that stores it.
    /// </summary>
    Task<byte[]> ChunkAsync(TelegramFile file, long offset, int limit, CancellationToken token);
}

/// <summary>
/// Maps the errors of the protocol to the problems the app knows.
/// </summary>
internal static class TelegramErrors
{
    internal static TelegramException Map(string message, int code, int wait, Exception? inner = null)
    {
        var name = message.ToUpperInvariant();
        if (code == 420 || name.StartsWith("FLOOD_", StringComparison.Ordinal) && name.Contains("WAIT", StringComparison.Ordinal))
            return new(TelegramProblem.FloodWait, name, TimeSpan.FromSeconds(Math.Max(1, wait)), inner);
        var problem = name switch
        {
            "API_ID_INVALID" or "API_ID_PUBLISHED_FLOOD" => TelegramProblem.AppDataRejected,
            "PHONE_NUMBER_INVALID" or "PHONE_NUMBER_BANNED" or "PHONE_NUMBER_UNOCCUPIED" => TelegramProblem.PhoneInvalid,
            "PHONE_CODE_INVALID" or "PHONE_CODE_EMPTY" => TelegramProblem.CodeInvalid,
            "PHONE_CODE_EXPIRED" => TelegramProblem.CodeExpired,
            "PASSWORD_HASH_INVALID" => TelegramProblem.PasswordInvalid,
            "SESSION_PASSWORD_NEEDED" => TelegramProblem.Other,
            "AUTH_KEY_UNREGISTERED" or "SESSION_REVOKED" or "USER_DEACTIVATED" or "USER_DEACTIVATED_BAN" or "SESSION_EXPIRED"
                or "AUTH_KEY_INVALID" or "AUTH_KEY_PERM_EMPTY" => TelegramProblem.SessionEnded,
            _ when name.StartsWith("FILE_REFERENCE_", StringComparison.Ordinal) => TelegramProblem.FileReferenceExpired,
            "MSG_ID_INVALID" or "MESSAGE_ID_INVALID" => TelegramProblem.MessageMissing,
            "CHANNEL_PRIVATE" or "CHANNEL_INVALID" or "CHAT_FORBIDDEN" or "CHANNEL_PUBLIC_GROUP_NA" or "PEER_ID_INVALID" =>
                TelegramProblem.ChannelUnavailable,
            "CHAT_FORWARDS_RESTRICTED" or "FILE_ID_INVALID" or "LIMIT_INVALID" or "OFFSET_INVALID" => TelegramProblem.Forbidden,
            _ when code == 401 => TelegramProblem.SessionEnded,
            _ => TelegramProblem.Other,
        };
        return new(problem, name, inner: inner);
    }

    internal static bool IsNetwork(Exception exception) =>
        exception is SocketException or TimeoutException or IOException and not TelegramException ||
        exception.InnerException is { } inner && inner is not TelegramException && IsNetwork(inner);
}
