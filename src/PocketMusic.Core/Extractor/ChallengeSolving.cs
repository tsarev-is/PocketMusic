namespace PocketMusic.Core.Extractor;

/// <summary>
/// How the JavaScript challenges of the extractions a resolution awaits are solved, and whether V8 solved them. A resolution sets it for the
/// flow of its extractions: whether the results of V8 were right is decided by the address that came of them. When it stays refused, the
/// resolution asks once more without V8, so that QuickJS solves the challenges, and charges the refusal to V8.
/// </summary>
internal sealed class ChallengeSolving
{
    private static readonly AsyncLocal<ChallengeSolving?> current = new();
    private readonly Lock _lock = new();
    private (Action Accept, Action Reject)? _verdict;
    private bool _took;
    private bool _charged;

    /// <summary>
    /// The one of the current flow, or <see langword="null"/> outside a resolution.
    /// </summary>
    internal static ChallengeSolving? Current
    {
        get => current.Value;
        set => current.Value = value;
    }

    /// <summary>
    /// Whether the extractions are solved again after an address that came of the results of V8 stayed refused: V8 is left out, so that
    /// QuickJS solves the challenges, and what yt-dlp kept of them in its cache is not used.
    /// </summary>
    public bool WithoutV8 { get; init; }

    /// <summary>
    /// Whether nobody waits for the extractions: V8 gets <see cref="SandboxScriptEngine.PatientBudget"/> for a program.
    /// </summary>
    public bool Patient { get; init; }

    /// <summary>
    /// Whether yt-dlp took a result of V8 for an extraction.
    /// </summary>
    public bool SolvedByV8
    {
        get
        {
            lock (_lock)
                return _took;
        }
    }

    /// <summary>
    /// V8 solved a batch of challenges and yt-dlp took every result: whether they were right waits for the address, unless V8 has been
    /// charged in this flow already.
    /// </summary>
    /// <param name="accept">
    /// Counts the results as a success of V8.
    /// </param>
    /// <param name="reject">
    /// Counts the results as a failure of V8.
    /// </param>
    public void TookFromV8(Action accept, Action reject)
    {
        lock (_lock)
        {
            _took = true;
            if (!_charged)
                _verdict = (accept, reject);
        }
    }

    /// <summary>
    /// V8 failed in a batch of challenges, or yt-dlp rejected a result of it, and the engine has had its verdict on that batch: the address
    /// no longer decides for V8.
    /// </summary>
    /// <param name="took">
    /// Whether yt-dlp took other results of the batch: an address that stays refused is then still solved again with QuickJS.
    /// </param>
    public void MissedByV8(bool took)
    {
        lock (_lock)
        {
            _took |= took;
            _charged = true;
            _verdict = null;
        }
    }

    /// <summary>
    /// The address that came of the results of V8 answered: they count as a success of V8, once.
    /// </summary>
    public void AcceptV8() => Take()?.Accept();

    /// <summary>
    /// The address that came of the results of V8 stayed refused: they count as a failure of V8, once.
    /// </summary>
    public void RejectV8() => Take()?.Reject();

    private (Action Accept, Action Reject)? Take()
    {
        lock (_lock)
        {
            var verdict = _verdict;
            _verdict = null;
            return verdict;
        }
    }
}
