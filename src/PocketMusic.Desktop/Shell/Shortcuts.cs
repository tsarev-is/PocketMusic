using Avalonia.Input;

namespace PocketMusic.Desktop.Shell;

/// <summary>
/// What a key of the keyboard does.
/// </summary>
internal enum Shortcut
{
    /// <summary>
    /// Plays or pauses.
    /// </summary>
    PlayPause,

    /// <summary>
    /// Goes a few seconds on.
    /// </summary>
    Forward,

    /// <summary>
    /// Goes a few seconds back.
    /// </summary>
    Backward,

    /// <summary>
    /// The next track.
    /// </summary>
    Next,

    /// <summary>
    /// The previous track.
    /// </summary>
    Previous,

    /// <summary>
    /// A step louder.
    /// </summary>
    Louder,

    /// <summary>
    /// A step quieter.
    /// </summary>
    Quieter,

    /// <summary>
    /// Opens the search and puts the cursor into its field.
    /// </summary>
    Search,

    /// <summary>
    /// Closes the top layer or page.
    /// </summary>
    Back,

    /// <summary>
    /// Opens the home page.
    /// </summary>
    Home,

    /// <summary>
    /// Opens the library.
    /// </summary>
    Library,
}

/// <summary>
/// The keyboard of the window.
/// </summary>
internal static class Shortcuts
{
    /// <summary>
    /// How far an arrow seeks.
    /// </summary>
    public const long StepMs = 5000;

    /// <summary>
    /// How much a key changes the volume.
    /// </summary>
    public const double VolumeStep = 0.05;

    /// <summary>
    /// Finds what a key does.
    /// </summary>
    /// <param name="key">
    /// The key.
    /// </param>
    /// <param name="modifiers">
    /// The keys held with it.
    /// </param>
    /// <param name="writing">
    /// Whether a text field has the focus: the letters, the space and the arrows belong to it.
    /// </param>
    /// <param name="onSlider">
    /// Whether a slider has the focus: the arrows move it.
    /// </param>
    /// <returns>
    /// The action, or <c>null</c> when the key is not one of the app.
    /// </returns>
    public static Shortcut? Of(Key key, KeyModifiers modifiers, bool writing, bool onSlider) => (key, modifiers) switch
    {
        (Key.MediaPlayPause, _) => Shortcut.PlayPause,
        (Key.MediaNextTrack, _) => Shortcut.Next,
        (Key.MediaPreviousTrack, _) => Shortcut.Previous,
        (Key.F, KeyModifiers.Control) or (Key.K, KeyModifiers.Control) => Shortcut.Search,
        (Key.Escape, KeyModifiers.None) => Shortcut.Back,
        (Key.Left, KeyModifiers.Alt) or (Key.BrowserBack, _) => Shortcut.Back,
        (Key.D1, KeyModifiers.Control) => Shortcut.Home,
        (Key.D2, KeyModifiers.Control) => Shortcut.Search,
        (Key.D3, KeyModifiers.Control) => Shortcut.Library,
        (Key.Up, KeyModifiers.Control) => Shortcut.Louder,
        (Key.Down, KeyModifiers.Control) => Shortcut.Quieter,
        // In a field these are its own: a word to the side, a character.
        _ when writing => null,
        (Key.Space, KeyModifiers.None) => Shortcut.PlayPause,
        (Key.Oem2 or Key.Divide, KeyModifiers.None) => Shortcut.Search,
        (Key.Right, KeyModifiers.Control) => Shortcut.Next,
        (Key.Left, KeyModifiers.Control) => Shortcut.Previous,
        _ when onSlider => null,
        (Key.Right, KeyModifiers.None) => Shortcut.Forward,
        (Key.Left, KeyModifiers.None) => Shortcut.Backward,
        _ => null,
    };
}
