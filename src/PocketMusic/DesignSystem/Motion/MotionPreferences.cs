using PocketMusic.Core.Platform;

namespace PocketMusic.DesignSystem.Motion;

/// <summary>
/// Combines the application's reduced-motion setting with the platform animation preference.
/// </summary>
public sealed class MotionPreferences(IMotionPreferences? system) : IMotionPreferences
{
    private bool reduced;

    /// <summary>
    /// Indicates whether both system and application preferences allow animation.
    /// </summary>
    public bool AnimationsEnabled => !reduced && (system?.AnimationsEnabled ?? true);
    private event Action? PreviewChanged;

    /// <summary>
    /// Raised when the effective motion preference needs reevaluation.
    /// </summary>
    public event Action? Changed
    {
        add { PreviewChanged += value; if (system != null) system.Changed += value; }
        remove { PreviewChanged -= value; if (system != null) system.Changed -= value; }
    }

    internal void Reduce(bool value) { reduced = value; PreviewChanged?.Invoke(); }
}
