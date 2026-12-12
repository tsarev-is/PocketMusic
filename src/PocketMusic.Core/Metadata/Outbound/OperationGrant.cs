using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Settings;

namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The owner's consent to one operation that runs without a press: a numbered
/// permission in the database. Every change writes the next number first and only then cancels the work; work keeps the number it started
/// with and goes on only while it is the stored one.
/// </summary>
public sealed class OperationGrant : IStreamingConsent
{
    private readonly LibraryDbWriter? _writer;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private CancellationTokenSource _lifetime = new();
    private volatile bool _enabled;
    private long _epoch;

    internal OperationGrant? Parent { get; set; }
    internal OperationGrant[] Dependents { get; init; } = [];

    internal OperationGrant(OutboundOperation operation, LibraryDbWriter? writer, string? name = null)
    {
        Operation = operation;
        _name = name;
        _writer = writer;
        Ready = writer is null ? Task.CompletedTask : LoadAsync(writer);
    }

    /// <summary>
    /// Raised after a change of the consent is committed and the work under the previous number is cancelled.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The operation.
    /// </summary>
    public OutboundOperation Operation { get; }

    /// <summary>
    /// Whether the owner allows the operation now; off until the consent is read from the database.
    /// </summary>
    public bool Enabled => _enabled;

    /// <summary>
    /// Completes when the stored consent is read.
    /// </summary>
    public Task Ready { get; }

    /// <summary>
    /// The name of the operation in the database and in the replacement journal.
    /// </summary>
    internal string Name => _name ?? Operation.ToString();

    private readonly string? _name;

    /// <summary>
    /// Saves the consent or its withdrawal under the next number, then cancels the requests and processes of the previous one.
    /// </summary>
    /// <param name="enabled">
    /// Whether the owner allows the operation.
    /// </param>
    /// <returns>
    /// A task that completes once the change is committed and the work is told.
    /// </returns>
    public async Task SetAsync(bool enabled)
    {
        if (_writer is null)
            throw new InvalidOperationException("Operation grants require the library database.");
        await Ready.ConfigureAwait(false);
        await _changes.WaitAsync().ConfigureAwait(false);
        try
        {
            var (changed, stored) = await _writer.ExecuteAsync(c =>
            {
                if (enabled && Parent is { } parent && !parent.Read(c).Enabled)
                    throw new OutboundServiceDisabledException();
                if (!enabled)
                    foreach (var child in Dependents)
                        c.Execute("UPDATE operation_grant SET enabled=0, grant_epoch=grant_epoch+1 WHERE operation=@op AND enabled=1", ("@op", child.Name));
                return (c.Execute(
                """
                INSERT INTO operation_grant (operation, grant_epoch, enabled) VALUES (@op, 1, @enabled)
                ON CONFLICT (operation) DO UPDATE SET enabled = excluded.enabled, grant_epoch = operation_grant.grant_epoch + 1
                WHERE operation_grant.enabled <> excluded.enabled
                """, ("@op", Name), ("@enabled", enabled)), Read(c));
            }).ConfigureAwait(false);
            if (changed == 0 && _enabled == enabled)
                return;
            // The number first, then the switch: a start that sees the switch on takes this number or a later one.
            Volatile.Write(ref _epoch, stored.Epoch);
            _enabled = enabled;
            if (!enabled)
            {
                var old = _lifetime;
                _lifetime = new CancellationTokenSource();
                await old.CancelAsync().ConfigureAwait(false);
                old.Dispose();
                foreach (var child in Dependents)
                    await child.SetAsync(false).ConfigureAwait(false);
            }
        }
        finally
        {
            _changes.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Starts work under the permission that is stored now.
    /// </summary>
    /// <param name="wifiOnly">
    /// Whether the requests may use Wi-Fi only.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <param name="tariffFree">
    /// Whether the requests need a network without a tariff.
    /// </param>
    /// <param name="run">
    /// The entry of the journal the requests belong to, for work that goes on after a stop; a new one when it is <see langword="null"/>.
    /// </param>
    /// <param name="operation">
    /// The operation the requests are labelled with, when the consent covers more than one; <see cref="Operation"/> otherwise.
    /// </param>
    /// <returns>
    /// The label of the requests, cancelled by a withdrawal; <see langword="null"/> without the consent.
    /// </returns>
    internal async Task<OutboundIntent?> StartAsync(bool wifiOnly, CancellationToken token, bool tariffFree = false, Guid? run = null,
        OutboundOperation? operation = null)
    {
        if (_writer is null)
            return null;
        await Ready.WaitAsync(token).ConfigureAwait(false);
        await _changes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var grant = await _writer.Database.ReadAsync(Read, token).ConfigureAwait(false);
            return grant.Enabled ? new OutboundIntent(operation ?? Operation, wifiOnly)
            {
                GrantEpoch = grant.Epoch, OwnerCancellation = _lifetime.Token, TariffFreeOnly = tariffFree, RunId = run ?? Guid.NewGuid(),
            } : null;
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>
    /// Starts work under the permission known in memory, without a wait or a read of the database: the player opens a stream on the main
    /// thread. A number that is no longer the stored one is refused by <see cref="IsCurrent(OutboundIntent)"/> before every request.
    /// </summary>
    /// <param name="operation">
    /// The operation the requests are labelled with.
    /// </param>
    /// <returns>
    /// The label of the requests, cancelled by a withdrawal; <see langword="null"/> without the consent or before it is read.
    /// </returns>
    internal OutboundIntent? Start(OutboundOperation operation)
    {
        if (!Ready.IsCompletedSuccessfully || !_enabled)
            return null;
        var token = _lifetime.Token;
        var epoch = Volatile.Read(ref _epoch);
        return _enabled ? new OutboundIntent(operation) { GrantEpoch = epoch, OwnerCancellation = token } : null;
    }

    /// <summary>
    /// Tells whether the permission a request was started with is still the stored one.
    /// </summary>
    internal bool IsCurrent(OutboundIntent intent) => _writer?.Ready.IsCompletedSuccessfully == true
        && _writer.Database.Read(c => IsCurrent(c, intent.GrantEpoch));

    /// <summary>
    /// Tells whether a permission number is the stored one and allowed, in the caller's transaction.
    /// </summary>
    internal bool IsCurrent(SqliteConnection c, long? epoch)
    {
        var grant = Read(c);
        return grant.Enabled && grant.Epoch == epoch;
    }

    private async Task LoadAsync(LibraryDbWriter writer)
    {
        await writer.Ready.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var stored = await writer.Database.ReadAsync(Read).ConfigureAwait(false);
        Volatile.Write(ref _epoch, stored.Epoch);
        _enabled = stored.Enabled;
        if (_enabled)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private (long Epoch, bool Enabled) Read(SqliteConnection c) =>
        c.Query("SELECT grant_epoch, enabled FROM operation_grant WHERE operation = @op", r => (r.GetInt64(0), r.GetBoolean(1)), ("@op", Name))
            .SingleOrDefault();
}
