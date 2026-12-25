namespace PocketMusic.DesignSystem.Controls;

/// <summary>
/// How a sheet looks over the wide window of a computer.
/// </summary>
internal enum SheetKind
{
    /// <summary>
    /// A window in the middle, with the page behind it dimmed.
    /// </summary>
    Dialog,

    /// <summary>
    /// A menu at the pointer.
    /// </summary>
    Menu,

    /// <summary>
    /// A column at the right side, as high as the window.
    /// </summary>
    Panel,
}
