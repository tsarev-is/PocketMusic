using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.AcoustId;

/// <summary>
/// Non-secret account state used to present AcoustID credential controls.
/// </summary>
public sealed record AcoustIdKeyStatus(string? Reference, string? Block)
{
    /// <summary>
    /// Whether this device holds a reference to an owner credential.
    /// </summary>
    public bool HasKey => Reference is not null and not "needs-login";
}

/// <summary>
/// Keeps user credentials in the secret store and tracks service responses about keys.
/// </summary>
public sealed class AcoustIdAccount(LibraryDbWriter writer, ISecretStore secrets, AcoustIdConfiguration configuration)
{
    /// <summary>
    /// Raised when the owner key or its acceptance status changes.
    /// </summary>
    public event Action? Changed;
    internal bool HasClient => !string.IsNullOrWhiteSpace(configuration.ClientKey);

    internal AcoustIdKeyStatus Read(SqliteConnection c) => new(
        c.Scalar<string>("SELECT secret_ref FROM source_account WHERE source='AcoustID'"),
        !HasClient ? ApplicationBlock : c.Scalar<string>("SELECT value FROM app_state WHERE key='acoustid.key-status'") switch
        {
            "application" when c.Scalar<string>("SELECT value FROM app_state WHERE key='acoustid.client-id'") != ClientId => null,
            var block => block,
        });

    internal const string ApplicationBlock = "application";
    internal string ClientId => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(configuration.ClientKey ?? "")));

    /// <summary>
    /// Returns the effective application and owner credential status.
    /// </summary>
    public Task<AcoustIdKeyStatus> StatusAsync() => writer.Database.ReadAsync(Read);

    internal string? GetSecret(AcoustIdKeyStatus status) => status.HasKey ? secrets.Read(status.Reference!) : null;

    /// <summary>
    /// Replaces the encrypted owner credential and releases requests blocked on that key.
    /// </summary>
    public async Task SaveAsync(string key)
    {
        key = key.Trim();
        if (key.Length == 0 || key.Any(ch => ch <= ' ' || ch >= 127)) throw new ArgumentException("Invalid key.");
        var reference = secrets.Save(key);
        string? previous;
        try
        {
            previous = await writer.ExecuteAsync(c =>
            {
                var old = Read(c).Reference;
                c.Execute("""
                    INSERT INTO source_account(source,secret_ref) VALUES ('AcoustID',@ref)
                    ON CONFLICT(source) DO UPDATE SET secret_ref=excluded.secret_ref;
                    DELETE FROM app_state WHERE key IN ('acoustid.key-status','acoustid.retry');
                    UPDATE file_analysis SET acoustid_state='none',retry_at=0,attempts=0 WHERE acoustid_state='key_required';
                    """, ("@ref", reference));
                return old;
            }).ConfigureAwait(false);
        }
        catch { secrets.Remove(reference); throw; }
        if (previous != null) secrets.Remove(previous);
        Changed?.Invoke();
    }

    internal void NotifyChanged() => Changed?.Invoke();
}
