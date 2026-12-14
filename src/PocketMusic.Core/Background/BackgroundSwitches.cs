using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Background;

/// <summary>
/// The switches of «Фоновые процессы» for the work that has no consent or setting of its own. Both are on until the owner decides otherwise.
/// </summary>
/// <param name="settings">
/// Where they are kept.
/// </param>
public sealed class BackgroundSwitches(IAppSettings settings)
{
    internal const string EditionsKey = "background.editions";
    internal const string AnalysisKey = "background.analysis";

    /// <summary>
    /// Raised when a switch has changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether the mixes are made by themselves. Without it the last ones stay.
    /// </summary>
    public bool Editions
    {
        get => Read(EditionsKey);
        set => Write(EditionsKey, value);
    }

    /// <summary>
    /// Whether the collection is analyzed. A track that has just arrived is measured in any case.
    /// </summary>
    public bool Analysis
    {
        get => Read(AnalysisKey);
        set => Write(AnalysisKey, value);
    }

    /// <summary>
    /// Follows a switch for one piece of work.
    /// </summary>
    /// <param name="isOn">
    /// Reads the switch.
    /// </param>
    /// <param name="token">
    /// Ends the work for another reason.
    /// </param>
    /// <returns>
    /// The watch; its token is cancelled as soon as the switch is off.
    /// </returns>
    public Watch Follow(Func<bool> isOn, CancellationToken token) => new(this, isOn, token);

    private bool Read(string key) => settings.Get(key) != "off";

    private void Write(string key, bool value)
    {
        if (Read(key) == value)
        {
            return;
        }

        settings.Set(key, value ? "on" : "off");
        Changed?.Invoke();
    }

    /// <summary>
    /// The switch during one piece of work.
    /// </summary>
    public sealed class Watch : IDisposable
    {
        private readonly BackgroundSwitches _switches;
        private readonly Func<bool> _isOn;
        private readonly CancellationTokenSource _stop;

        internal Watch(BackgroundSwitches switches, Func<bool> isOn, CancellationToken token)
        {
            (_switches, _isOn) = (switches, isOn);
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            switches.Changed += Look;
            Look();
        }

        /// <summary>
        /// Cancelled when the switch is off.
        /// </summary>
        public CancellationToken Token => _stop.Token;

        /// <inheritdoc />
        public void Dispose()
        {
            _switches.Changed -= Look;
            _stop.Dispose();
        }

        private void Look()
        {
            if (_isOn())
            {
                return;
            }

            try
            {
                // Away from the caller: it is the thread of the screen.
                _ = _stop.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The work has ended at the same moment.
            }
        }
    }
}
