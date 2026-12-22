namespace PocketMusic.Core.Library.Data;

/// <summary>
/// Internal key-value state of the app in the <c>app_state</c> table (not the owner's settings).
/// </summary>
public sealed class AppStateStore
{
    /// <summary>
    /// Set once "All files access" has been granted: the access step of the first run is passed.
    /// </summary>
    public const string AccessStepDone = "first_run.access_done";

    /// <summary>
    /// Set once the first-run step «Ваша музыка» has been shown; later launches without access show «Дайте доступ».
    /// </summary>
    public const string AccessStepShown = "first_run.access_shown";

    /// <summary>
    /// Key of the first-run step «Восстановить?»: set when the owner restored a snapshot or chose «Начать заново».
    /// </summary>
    public const string RestoreStepDone = "first_run.restore_done";

    /// <summary>
    /// Key set when the first-run step «Где музыка» was answered.
    /// </summary>
    public const string FoldersStepDone = "first_run.folders_done";

    /// <summary>
    /// The version of the rules by which the scan left files out; those of an earlier version are looked at once more.
    /// </summary>
    public const string RejectionRules = "scan.rejection_rules";

    /// <summary>
    /// Prefix of the key set for a cover, by its SHA-256, that does not decode: a file read again does not bring it back.
    /// </summary>
    public const string RejectedCover = "cover_rejected:";

    private readonly LibraryDbWriter _writer;

    public AppStateStore(LibraryDbWriter writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// Reads a value; waits until the schema is ready.
    /// </summary>
    /// <param name="key">
    /// Key of the value.
    /// </param>
    /// <returns>
    /// The value, or <see langword="null"/> when it is not set.
    /// </returns>
    public async Task<string?> GetAsync(string key)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Scalar<string>("SELECT value FROM app_state WHERE key = @k", ("@k", key))).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a value; waits until the schema is ready.
    /// </summary>
    /// <param name="key">
    /// Key of the value.
    /// </param>
    /// <param name="value">
    /// The value.
    /// </param>
    /// <returns>
    /// A task that completes after the commit.
    /// </returns>
    public async Task SetAsync(string key, string value)
    {
        await _writer.Ready.ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO app_state (key, value) VALUES (@k, @v) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
            ("@k", key), ("@v", value))).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a flag is set to <c>1</c>.
    /// </summary>
    /// <param name="key">
    /// Key of the flag.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the flag is set.
    /// </returns>
    public async Task<bool> IsSetAsync(string key)
    {
        return await GetAsync(key).ConfigureAwait(false) == "1";
    }
}
