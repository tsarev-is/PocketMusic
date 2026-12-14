namespace PocketMusic.Core.Background;

/// <summary>
/// Marks work the owner has asked to run right now. It does not wait for the night, the charger or the moment the app leaves the screen. Everything
/// else stays as it is: the consents, the free network, the silence of the player, the heat of the phone and the limits of the sources.
/// </summary>
public static class OwnerRun
{
    private static readonly AsyncLocal<Scope?> Asked = new();

    /// <summary>
    /// Whether the current flow belongs to such work. What it has left running after its end does not any more.
    /// </summary>
    public static bool IsAsked => Asked.Value is { HasEnded: false };

    /// <summary>
    /// Marks the current flow.
    /// </summary>
    /// <returns>
    /// Ends the mark.
    /// </returns>
    public static IDisposable Begin()
    {
        var scope = new Scope(Asked.Value);
        Asked.Value = scope;
        return scope;
    }

    private sealed class Scope(Scope? before) : IDisposable
    {
        private volatile bool _ended;

        internal bool HasEnded => _ended;

        public void Dispose()
        {
            _ended = true;
            Asked.Value = before;
        }
    }
}
