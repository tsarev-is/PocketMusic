using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// Stores content-free outbound attempts in the local library database.
/// </summary>
public sealed class OutboundJournal(LibraryDbWriter writer, TimeProvider clock)
{
    private long Cutoff => clock.GetUtcNow().AddDays(-30).ToUnixTimeMilliseconds();

    /// <summary>
    /// Reads retained entries from newest to oldest.
    /// </summary>
    public async Task<IReadOnlyList<OutboundEntry>> ReadAsync(CancellationToken token = default)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            "SELECT operation, provider, at, ok, blocked, cancelled>0 AND unsuccessful=0 AND blocked=0 FROM outbound_log WHERE at >= @cutoff ORDER BY at DESC, rowid DESC",
            r =>
            {
                var key = r.GetString(0);
                var service = r.GetString(1);
                string? host = null, detail = null;
                if (service.StartsWith(StationPrefix, StringComparison.Ordinal))
                {
                    host = service[StationPrefix.Length..];
                    service = nameof(OutboundProvider.RadioStation);
                }
                if (service.StartsWith("PodcastHost:", StringComparison.Ordinal))
                {
                    host = service["PodcastHost:".Length..];
                    service = nameof(OutboundProvider.PodcastHost);
                }
                if (service.StartsWith(SubjectPrefix, StringComparison.Ordinal))
                {
                    detail = service[SubjectPrefix.Length..];
                    service = nameof(OutboundProvider.YouTubeMusic);
                }
                if (service == nameof(OutboundProvider.ITunes))
                    host = "itunes.apple.com";
                var operation = ReadOperation(key);
                var provider = Parse<OutboundProvider>(service);
                return new OutboundEntry(operation, provider, DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)),
                    r.GetBoolean(3), r.GetBoolean(4), r.GetBoolean(5),
                    operation is null && key != "Unknown" ? key : null,
                    (operation is null || provider is null) && service != "Unknown" ? service : null, host) { Detail = detail };
            }, ("@cutoff", Cutoff)), token)
            .ConfigureAwait(false);
    }

    // «Поток радиостанции · <хост>»: the row of a station stream keeps the name of its server.
    private const string StationPrefix = "RadioStation:";

    // «Поток трека из сети · YouTube Music» keeps the ID of the track, «Кандидаты "Открытий" · YouTube Music» the name of the artist.
    private const string SubjectPrefix = "YouTubeMusic:";

    private static string ProviderName(OutboundIntent? intent, OutboundProvider? provider) =>
        intent is { Operation: OutboundOperation.NetworkTrackStream or OutboundOperation.DiscoveryCandidates, Subject: { Length: > 0 } subject } &&
            provider is OutboundProvider.YouTubeMusic or OutboundProvider.YouTube ? SubjectPrefix + subject
        : provider == OutboundProvider.PodcastHost && intent?.StreamHost is { } server ? "PodcastHost:" + server
        : provider == OutboundProvider.RadioStation && intent?.StreamHost is { Length: > 0 } host ? StationPrefix + host
        : provider is { } p && Enum.IsDefined(p) ? p.ToString() : "Unknown";

    private static T? Parse<T>(string text) where T : struct, Enum =>
        Enum.TryParse<T>(text, out var value) && Enum.IsDefined(value) ? value : null;

    private static OutboundOperation? ReadOperation(string operation) => operation switch
    {
        "soulseek.login" => OutboundOperation.SoulseekLogin,
        "soulseek.search" => OutboundOperation.SoulseekSearch,
        "soulseek.download" => OutboundOperation.SoulseekDownload,
        "soulseek.share" => OutboundOperation.SoulseekShare,
        "soulseek.wishlist" => OutboundOperation.SoulseekWishlist,
        "wishlist.recheck" => OutboundOperation.WishlistRecheck,
        _ => Parse<OutboundOperation>(operation),
    };

    private static string OperationName(OutboundOperation? operation) => operation switch
    {
        OutboundOperation.SoulseekLogin => "soulseek.login",
        OutboundOperation.SoulseekSearch => "soulseek.search",
        OutboundOperation.SoulseekDownload => "soulseek.download",
        OutboundOperation.SoulseekShare => "soulseek.share",
        OutboundOperation.SoulseekWishlist => "soulseek.wishlist",
        OutboundOperation.WishlistRecheck => "wishlist.recheck",
        { } op when Enum.IsDefined(op) => op.ToString(),
        _ => "Unknown",
    };

    internal async Task<string> BeginAsync(OutboundIntent? intent, OutboundProvider? provider, bool blocked, CancellationToken token, bool optional = false)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        // An in-flight completion must not match an unrelated row after a database restore.
        return await writer.ExecuteAsync(c => c.Scalar<string>(
            """
            INSERT INTO outbound_log(id,run_id,operation,provider,at,ok,blocked,attempts,unsuccessful)
            VALUES (@id,@run,@op,@provider,@at,0,@blocked,1,@essential)
            ON CONFLICT(run_id,provider) DO UPDATE SET ok=CASE WHEN @essential=0 THEN ok ELSE 0 END,
                blocked=max(blocked,excluded.blocked), attempts=attempts+1, unsuccessful=unsuccessful+@essential
            RETURNING id
            """,
            ("@id", Guid.NewGuid()), ("@run", intent?.RunId ?? Guid.NewGuid()),
            ("@op", OperationName(intent?.Operation)),
            ("@provider", ProviderName(intent, provider)),
            ("@at", clock.GetUtcNow().ToUnixTimeMilliseconds()), ("@blocked", blocked), ("@essential", optional ? 0 : 1))!, token).ConfigureAwait(false);
    }

    internal Task DiscardAsync(string id, bool optional = false) => writer.ExecuteAsync(c =>
    {
        c.Execute("DELETE FROM outbound_log WHERE id=@id AND attempts=1", ("@id", id));
        c.Execute("""
            UPDATE outbound_log SET attempts=attempts-1, unsuccessful=unsuccessful-@essential,
                ok=CASE WHEN @essential=0 THEN ok ELSE (unsuccessful=1 AND blocked=0 AND cancelled=0) END WHERE id=@id
            """, ("@id", id), ("@essential", optional ? 0 : 1));
    });

    internal Task SucceedAsync(string id, bool completesRun = false) => writer.ExecuteAsync(c => c.Execute("""
        UPDATE outbound_log SET unsuccessful=CASE WHEN @complete THEN 0 ELSE unsuccessful-1 END,
            ok=((@complete OR unsuccessful=1) AND blocked=0 AND cancelled=0) WHERE id=@id
        """, ("@id", id), ("@complete", completesRun)));

    // Tentative attempts whose result proved usable: the line is a success unless an essential attempt of it failed.
    internal Task ConfirmAsync(OutboundIntent intent, OutboundProvider provider) => writer.ExecuteAsync(c => c.Execute("""
        UPDATE outbound_log SET ok=(unsuccessful=0 AND blocked=0 AND cancelled=0) WHERE run_id=@run AND provider=@provider
        """, ("@run", intent.RunId), ("@provider", ProviderName(intent, provider))));

    // Tentative attempts that brought nothing usable: the line fails as an essential attempt that failed would make it.
    internal Task FailAsync(OutboundIntent intent, OutboundProvider provider) => writer.ExecuteAsync(c => c.Execute("""
        UPDATE outbound_log SET ok=0, unsuccessful=unsuccessful+1 WHERE run_id=@run AND provider=@provider
        """, ("@run", intent.RunId), ("@provider", ProviderName(intent, provider))));

    internal Task CancelAsync(string id) => writer.ExecuteAsync(c => c.Execute("""
        UPDATE outbound_log SET unsuccessful=unsuccessful-1, cancelled=cancelled+1, ok=0 WHERE id=@id
        """, ("@id", id)));

    internal Task BlockAsync(string id) => writer.ExecuteAsync(c => c.Execute(
        "UPDATE outbound_log SET blocked=1, ok=0 WHERE id=@id", ("@id", id)));

    /// <summary>
    /// Removes attempts older than thirty days.
    /// </summary>
    public Task PurgeAsync() => writer.ExecuteAsync(c => c.Execute("DELETE FROM outbound_log WHERE at < @cutoff", ("@cutoff", Cutoff)));
}
