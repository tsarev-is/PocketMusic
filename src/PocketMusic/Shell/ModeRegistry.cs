namespace PocketMusic.Shell;

/// <summary>
/// Temporary modes of a screen (selection, editing, search in a list) that «назад» leaves before the screen itself.
/// </summary>
public sealed class ModeRegistry
{
    private readonly List<Mode> _modes = [];

    /// <summary>
    /// Gets whether a mode is active.
    /// </summary>
    public bool HasActive => _modes.Count > 0;

    /// <summary>
    /// Enters a mode.
    /// </summary>
    /// <param name="exit">
    /// Leaves the mode (for a selection: clears it); called by «назад».
    /// </param>
    /// <returns>
    /// Disposing ends the registration when the screen leaves the mode by itself.
    /// </returns>
    public IDisposable Enter(Action exit)
    {
        var mode = new Mode(this, exit);
        _modes.Add(mode);
        return mode;
    }

    /// <summary>
    /// Leaves the latest mode.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when no mode is active.
    /// </returns>
    public bool ExitTop()
    {
        if (_modes.Count == 0)
        {
            return false;
        }

        var mode = _modes[^1];
        _modes.RemoveAt(_modes.Count - 1);
        mode.Exit();
        return true;
    }

    private sealed class Mode(ModeRegistry owner, Action exit) : IDisposable
    {
        public void Exit()
        {
            exit();
        }

        public void Dispose()
        {
            owner._modes.Remove(this);
        }
    }
}
