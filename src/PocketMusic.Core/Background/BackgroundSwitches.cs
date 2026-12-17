using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Background;

/// <summary>
/// The switches of «Фоновые процессы» for the work that has no consent or setting of its own. All are on until the owner decides otherwise.
/// </summary>
/// <param name="settings">
/// Where they are kept.
/// </param>
public sealed class BackgroundSwitches(IAppSettings settings)
{
    internal const string EditionsKey = "background.editions";
    internal const string AnalysisKey = "background.analysis";
    internal const string BatteryKey = "background.battery";
    internal const string TidyKey = "background.tidy";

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
    /// Whether the work goes on without a charger while the battery has enough charge (<see cref="BackgroundPower"/>).
    /// </summary>
    public bool OnBattery
    {
        get => Read(BatteryKey);
        set => Write(BatteryKey, value);
    }

    /// <summary>
    /// Whether untidy names and poor covers are fixed by themselves (by the fingerprint when it can, by the safe rules otherwise). Without it the
    /// report still offers them.
    /// </summary>
    public bool Tidy
    {
        get => Read(TidyKey);
        set => Write(TidyKey, value);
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
    public ConditionWatch Follow(Func<bool> isOn, CancellationToken token) => new(isOn, look => Changed += look, look => Changed -= look, token);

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
}
