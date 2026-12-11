using Microsoft.Extensions.Logging;
using TL;
using WTelegram;

namespace PocketMusic.Core.Sources.Telegram;

/// <summary>
/// The connection of WTelegramClient (MTProto) under the owner's account. The session lives in memory and is handed to the owner of the
/// wire after every change. Every request, also inside a call of several requests, passes <see cref="Gate"/> first (the rate limit and
/// the FLOOD_WAIT term); the library never waits out a FLOOD_WAIT on its own, on the main data center or on another one.
/// </summary>
internal sealed class TelegramClientWire : ITelegramWire
{
    /// <summary>
    /// The size of one part of a download: 512 KB, a multiple the API requires.
    /// </summary>
    internal const int ChunkSize = 512 * 1024;

    private const int DialogPages = 50;
    private const int DialogPageSize = 100;
    private static int _logInstalled;
    private readonly Client _client;
    private readonly TelegramAppData _app;
    private readonly Lock _dcLock = new();
    private readonly Dictionary<long, int> _fileDc = [];
    private string? _phone;
    private string? _codeHash;

    internal TelegramClientWire(TelegramAppData app, byte[]? session, string appVersion, ILogger logger, string? serverAddress = null)
    {
        _app = app;
        InstallLog(logger);
        var store = new SessionStream(session);
        store.Saved += bytes => SessionChanged?.Invoke(this, bytes);
        _client = new Client(what => what switch
        {
            "api_id" => app.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "api_hash" => app.ApiHash,
            "device_model" => "PocketMusic",
            "system_version" => "Android",
            "app_version" => appVersion,
            "system_lang_code" or "lang_code" => "ru",
            "server_address" => serverAddress,
            _ => null,
        }, store);
        Careful(_client);
    }

    public event EventHandler<byte[]>? SessionChanged;

    public event EventHandler<TelegramException>? LateFailure;

    public Func<CancellationToken, Task>? Gate { get; set; }

    // Careful mode on every client, the one of another data center too: a FLOOD_WAIT is never waited out inside the library.
    private static void Careful(Client client)
    {
        client.FloodRetryThreshold = 0;
        client.MaxAutoReconnects = 1;
        client.FilePartSize = ChunkSize;
    }

    // The library logs through a static callback: requests and answers never reach the diagnostic log, only levels and error names.
    private static void InstallLog(ILogger logger)
    {
        if (Interlocked.Exchange(ref _logInstalled, 1) == 1)
            return;
        Helpers.Log = (level, _) =>
        {
            if (level >= 4)
                logger.LogInformation("Telegram library reported a problem (level {Level}).", level);
        };
    }

    private async Task<T> SendAsync<T>(Func<Task<T>> request, CancellationToken token)
    {
        if (Gate is { } gate)
            await gate(token).ConfigureAwait(false);
        return await TelegramCalls.RunAsync(request, token, late => LateFailure?.Invoke(this, late)).ConfigureAwait(false);
    }

    public async Task<TelegramLoginReply> SendCodeAsync(string phone, CancellationToken token)
    {
        // The constructor does not connect: the first sign-in opens the connection before its first request.
        await SendAsync(async () =>
        {
            await _client.ConnectAsync().ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
        // The raw sign-in methods, not the library's login loop: the loop retries a wrong code itself and hides which error Telegram
        // gave, while the screen must tell a wrong code from an expired one.
#pragma warning disable CS0618
        var sent = await SendAsync(() => _client.Auth_SendCode(phone, _app.ApiId, _app.ApiHash, new CodeSettings()), token).ConfigureAwait(false);
#pragma warning restore CS0618
        if (sent is Auth_SentCodeSuccess success)
            return Done(success.authorization);
        if (sent is not Auth_SentCode code)
            throw new TelegramException(TelegramProblem.Other, "SENT_CODE_UNSUPPORTED");
        _phone = phone;
        _codeHash = code.phone_code_hash;
        return new TelegramLoginReply(TelegramLoginNext.Code);
    }

    public async Task<TelegramLoginReply> SignInAsync(string code, CancellationToken token)
    {
        if (_phone is null || _codeHash is null)
            throw new TelegramException(TelegramProblem.CodeExpired, "PHONE_CODE_EXPIRED");
        Auth_AuthorizationBase authorization;
        try
        {
#pragma warning disable CS0618
            authorization = await SendAsync(() => _client.Auth_SignIn(_phone, _codeHash, code), token).ConfigureAwait(false);
#pragma warning restore CS0618
        }
        catch (TelegramException e) when (e.Code == "SESSION_PASSWORD_NEEDED")
        {
            var password = await SendAsync(() => _client.Account_GetPassword(), token).ConfigureAwait(false);
            return new TelegramLoginReply(TelegramLoginNext.Password, password.hint);
        }
        if (authorization is Auth_AuthorizationSignUpRequired)
            throw new TelegramException(TelegramProblem.PhoneInvalid, "PHONE_NUMBER_UNOCCUPIED");
        return Done(authorization);
    }

    public async Task<TelegramLoginReply> CheckPasswordAsync(string password, CancellationToken token)
    {
        var settings = await SendAsync(() => _client.Account_GetPassword(), token).ConfigureAwait(false);
        var check = await PasswordCheckAsync(settings, password).ConfigureAwait(false);
        try
        {
            return Done(await SendAsync(() => _client.Auth_CheckPassword(check), token).ConfigureAwait(false));
        }
        catch (TelegramException e) when (e.Problem == TelegramProblem.PasswordInvalid)
        {
            throw new TelegramException(TelegramProblem.PasswordInvalid, e.Code, inner: e) { PasswordHint = settings.hint };
        }
    }

    /// <summary>
    /// The value that <c>auth.checkPassword</c> sends: the SRP proof of the password, never the password itself.
    /// </summary>
    internal static Task<InputCheckPasswordSRP> PasswordCheckAsync(Account_Password settings, string password) =>
        Client.InputCheckPassword(settings, password);

    private TelegramLoginReply Done(Auth_AuthorizationBase authorization)
    {
        var user = _client.LoginAlreadyDone(authorization);
        _phone = null;
        _codeHash = null;
        return new TelegramLoginReply(TelegramLoginNext.Done, Account: Account(user));
    }

    private static TelegramAccount Account(User user) =>
        new(user.id, string.Join(' ', new[] { user.first_name, user.last_name }.Where(part => !string.IsNullOrWhiteSpace(part))) is { Length: > 0 } name
            ? name : user.username ?? "Telegram", user.flags.HasFlag(User.Flags.premium));

    public async Task<TelegramAccount> ResumeAsync(CancellationToken token)
    {
        await SendAsync(async () =>
        {
            await _client.ConnectAsync().ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
        var users = await SendAsync(() => _client.Users_GetUsers(InputUser.Self), token).ConfigureAwait(false);
        return users.FirstOrDefault() is User self ? Account(self) : throw new TelegramException(TelegramProblem.SessionEnded, "USER_EMPTY");
    }

    public async Task LogOutAsync(CancellationToken token)
    {
        // «Выйти» may come when the connection is closed: the saved session is opened for the one request that ends it.
        await SendAsync(async () =>
        {
            await _client.ConnectAsync().ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
        await SendAsync(() => _client.Auth_LogOut(), token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TelegramChannel>> ChannelsAsync(CancellationToken token)
    {
        // The pages of the dialogs one by one, each one a request of its own through the gate (not the library's helper, whose pages
        // would pass the rate limit unseen).
        var chats = new Dictionary<long, ChatBase>();
        await TelegramCalls.CollectPagesAsync<DialogsOffset>(async (offset, stop) =>
        {
            var page = await SendAsync(() => _client.Messages_GetDialogs(offset?.Date ?? default, offset?.MessageId ?? 0,
                offset?.Peer, DialogPageSize), token).ConfigureAwait(false);
            if (page is not Messages_Dialogs dialogs)
                return null;
            foreach (var (id, chat) in dialogs.chats)
                chats[id] = chat;
            if (page is not Messages_DialogsSlice || dialogs.dialogs.Length < DialogPageSize)
                return null;
            var last = dialogs.dialogs[^1];
            var top = dialogs.messages.FirstOrDefault(message => message.Peer.ID == last.Peer.ID && message.ID == last.TopMessage);
            InputPeer? peer = last.Peer switch
            {
                PeerUser user when dialogs.users.TryGetValue(user.user_id, out var found) => found.ToInputPeer(),
                PeerChat or PeerChannel when dialogs.chats.TryGetValue(last.Peer.ID, out var found) => found.ToInputPeer(),
                _ => null,
            };
            return peer is null ? null : new DialogsOffset(top?.Date ?? default, last.TopMessage, peer);
        }, DialogPages, token).ConfigureAwait(false);
        return chats.Values.OfType<Channel>()
            .Where(channel => channel.IsChannel && !channel.flags.HasFlag(Channel.Flags.left))
            .Select(channel => new TelegramChannel(channel.id, channel.access_hash, channel.title, channel.MainUsername)
            {
                Protected = channel.flags.HasFlag(Channel.Flags.noforwards),
            })
            .ToList();
    }

    private sealed record DialogsOffset(DateTime Date, int MessageId, InputPeer Peer);

    public async Task<IReadOnlyList<TelegramAudio>> SearchAsync(TelegramChannel channel, string query, TelegramFilter filter, int minId,
        int offsetId, int limit, CancellationToken token)
    {
        var result = await SendAsync(() => _client.Messages_Search(new InputPeerChannel(channel.Id, channel.AccessHash), query,
            filter == TelegramFilter.Music ? new InputMessagesFilterMusic() : new InputMessagesFilterDocument(),
            offset_id: offsetId, limit: limit, min_id: minId), token).ConfigureAwait(false);
        return Read(result);
    }

    public async Task<TelegramGlobalPage> SearchGlobalAsync(string query, TelegramGlobalOffset? offset, int limit, CancellationToken token)
    {
        var result = await SendAsync(() => _client.Messages_SearchGlobal(query, new InputMessagesFilterMusic(), offset_rate: offset?.Rate ?? 0,
            offset_peer: offset?.Peer is { } peer ? Input(peer) : null, offset_id: offset?.MessageId ?? 0, limit: limit), token).ConfigureAwait(false);
        var items = Read(result);
        var paid = result is Messages_MessagesSlice { search_flood: { } flood } && !flood.flags.HasFlag(SearchPostsFlood.Flags.query_is_free);
        TelegramGlobalOffset? next = null;
        if (result is Messages_MessagesSlice slice && slice.flags.HasFlag(Messages_MessagesSlice.Flags.has_next_rate) && items.Count > 0)
            next = new TelegramGlobalOffset(slice.next_rate, items[^1].Peer, items[^1].MessageId);
        return new TelegramGlobalPage(items, next, paid);
    }

    public async Task<TelegramAudio?> MessageAsync(TelegramPeer peer, int messageId, CancellationToken token)
    {
        var result = await SendAsync(() => peer.Kind == TelegramPeerKind.Channel
            ? _client.Channels_GetMessages(new InputChannel(peer.Id, peer.AccessHash), new InputMessageID { id = messageId })
            : _client.Messages_GetMessages(new InputMessageID { id = messageId }), token).ConfigureAwait(false);
        return Read(result).FirstOrDefault(audio => audio.MessageId == messageId);
    }

    public Task<byte[]> ChunkAsync(TelegramFile file, long offset, int limit, CancellationToken token)
    {
        int dc;
        lock (_dcLock)
            dc = _fileDc.GetValueOrDefault(file.DocumentId, file.DcId);
        // A file kept on another data center is read through a media session there (the library exports the authorization); a
        // FILE_MIGRATE_X answer names the data center to ask, and the same part is asked there.
        return TelegramCalls.ChunkAsync(dc, async target =>
        {
            var client = target == 0 ? _client : await _client.GetClientForDC(-target, true).ConfigureAwait(false);
            Careful(client);
            var location = new InputDocumentFileLocation
            {
                id = file.DocumentId, access_hash = file.AccessHash, file_reference = file.FileReference, thumb_size = "",
            };
            var part = await SendAsync(() => client.Upload_GetFile(location, offset, limit), token).ConfigureAwait(false);
            lock (_dcLock)
                _fileDc[file.DocumentId] = target;
            return part is Upload_File data ? data.bytes : throw new TelegramException(TelegramProblem.Forbidden, "FILE_CDN_REDIRECT");
        });
    }

    private static InputPeer Input(TelegramPeer peer) => peer.Kind switch
    {
        TelegramPeerKind.Channel => new InputPeerChannel(peer.Id, peer.AccessHash),
        TelegramPeerKind.Chat => new InputPeerChat(peer.Id),
        _ => new InputPeerUser(peer.Id, peer.AccessHash),
    };

    private static List<TelegramAudio> Read(Messages_MessagesBase result)
    {
        var list = new List<TelegramAudio>();
        foreach (var message in result.Messages.OfType<Message>())
        {
            if (message.media is not MessageMediaDocument { document: Document document })
                continue;
            var chat = result.UserOrChat(message.peer_id);
            TelegramPeer peer;
            string title;
            string? username;
            var protectedChat = false;
            switch (chat)
            {
                case Channel channel:
                    peer = new(TelegramPeerKind.Channel, channel.id, channel.access_hash);
                    title = channel.title;
                    username = channel.MainUsername;
                    protectedChat = channel.flags.HasFlag(Channel.Flags.noforwards);
                    break;
                case Chat group:
                    peer = new(TelegramPeerKind.Chat, group.id, 0);
                    title = group.title;
                    username = null;
                    protectedChat = group.flags.HasFlag(Chat.Flags.noforwards);
                    break;
                case User user:
                    peer = new(TelegramPeerKind.User, user.id, user.access_hash);
                    title = Account(user).Name;
                    username = user.MainUsername;
                    break;
                default:
                    continue;
            }

            var audio = document.attributes.OfType<DocumentAttributeAudio>().FirstOrDefault();
            var name = document.attributes.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name;
            list.Add(new TelegramAudio(peer, title, username, message.id, new DateTimeOffset(DateTime.SpecifyKind(message.date, DateTimeKind.Utc)),
                new TelegramFile(document.id, document.access_hash, document.file_reference, document.dc_id, document.size, document.mime_type, name),
                audio?.performer, audio?.title, audio is { duration: > 0 } ? (int)Math.Round((double)audio.duration) : null)
            {
                HasAudioAttribute = audio is not null,
                Voice = audio?.flags.HasFlag(DocumentAttributeAudio.Flags.voice) == true,
                Protected = protectedChat || message.flags.HasFlag(Message.Flags.noforwards),
            });
        }
        return list;
    }

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// The store of the session the library reads once and writes after every change; nothing goes to a file.
    /// </summary>
    private sealed class SessionStream(byte[]? initial) : Stream
    {
        private byte[] _data = initial ?? [];
        private long _position;

        internal event Action<byte[]>? Saved;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => _data.Length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = (int)Math.Max(0, Math.Min(count, _data.Length - _position));
            Array.Copy(_data, _position, buffer, offset, available);
            _position += available;
            return available;
        }

        // Every write carries the whole session.
        public override void Write(byte[] buffer, int offset, int count)
        {
            _data = buffer.AsSpan(offset, count).ToArray();
            _position = count;
            Saved?.Invoke(_data);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => _data.Length + offset,
        };

        public override void SetLength(long value)
        {
        }
    }
}

/// <summary>
/// The parts of the adapter that do not need a server: the way a request ends, the move of a part to another data center, the pages.
/// </summary>
internal static class TelegramCalls
{
    /// <summary>
    /// Runs one request. The library takes no cancellation token: a caller that stops waiting leaves the request running, and its error
    /// (a FLOOD_WAIT that came late, the end of the session) is still reported through <paramref name="late"/>.
    /// </summary>
    internal static async Task<T> RunAsync<T>(Func<Task<T>> request, CancellationToken token, Action<TelegramException> late)
    {
        token.ThrowIfCancellationRequested();
        Task<T> running;
        try
        {
            running = request();
        }
        catch (Exception e) when (Map(e) is { } mapped)
        {
            throw mapped;
        }

        try
        {
            return await running.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !running.IsCompleted)
        {
            _ = running.ContinueWith(task =>
            {
                if (task.Exception?.InnerException is { } error && Map(error) is { Problem: TelegramProblem.FloodWait or TelegramProblem.SessionEnded } failure)
                    late(failure);
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            // The library cancels its own pending requests when the connection drops.
            throw new TelegramException(TelegramProblem.Unreachable, "CONNECTION_LOST", inner: e);
        }
        catch (Exception e) when (e is not OperationCanceledException && Map(e) is { } mapped)
        {
            throw mapped;
        }
    }

    /// <summary>
    /// The protocol error as the app knows it; <see langword="null"/> for an error that is not the protocol's or the network's.
    /// </summary>
    internal static TelegramException? Map(Exception error) => error switch
    {
        TelegramException known => known,
        RpcException rpc => TelegramErrors.Map(rpc.Message, rpc.Code, rpc.X, rpc),
        ObjectDisposedException => new TelegramException(TelegramProblem.Unreachable, "CONNECTION_CLOSED", inner: error),
        WTException => new TelegramException(TelegramProblem.Unreachable, "WT_EXCEPTION", inner: error),
        _ when TelegramErrors.IsNetwork(error) => new TelegramException(TelegramProblem.Unreachable, error.GetType().Name, inner: error),
        _ => null,
    };

    /// <summary>
    /// Reads a part from the data center that stores the file; <c>FILE_MIGRATE_X</c> moves the same part to data center X once.
    /// </summary>
    internal static async Task<byte[]> ChunkAsync(int dc, Func<int, Task<byte[]>> fetch)
    {
        try
        {
            return await fetch(dc).ConfigureAwait(false);
        }
        catch (TelegramException e) when (e.InnerException is RpcException { Code: 303 } migrate &&
            migrate.Message.StartsWith("FILE_MIGRATE_", StringComparison.Ordinal) && migrate.X != dc)
        {
            return await fetch(migrate.X).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Asks pages one by one until a page says there is no next one, or until <paramref name="limit"/> pages.
    /// </summary>
    internal static async Task<int> CollectPagesAsync<TOffset>(Func<TOffset?, CancellationToken, Task<TOffset?>> page, int limit,
        CancellationToken token) where TOffset : class
    {
        TOffset? offset = null;
        var pages = 0;
        do
        {
            token.ThrowIfCancellationRequested();
            offset = await page(offset, token).ConfigureAwait(false);
            pages++;
        }
        while (offset is not null && pages < limit);
        return pages;
    }
}
