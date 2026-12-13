using PocketMusic.DesignSystem;

namespace PocketMusic;

/// <summary>
/// Connects theme, system bar and long-press settings to the activity hosting the UI.
/// </summary>
public sealed record HostAppearance(Action<Appearance> ApplyTheme, Action<bool> ApplyBars, Func<string?> Screen,
    Func<TimeSpan> LongPressTimeout);
