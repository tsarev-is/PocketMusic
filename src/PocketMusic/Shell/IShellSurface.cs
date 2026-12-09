namespace PocketMusic.Shell;

/// <summary>
/// What the shell view knows and the view model needs for «назад»: the keyboard and the modal sheets.
/// </summary>
public interface IShellSurface
{
    /// <summary>
    /// Gets whether the on-screen keyboard is up.
    /// </summary>
    bool IsKeyboardOpen { get; }

    /// <summary>
    /// Gets whether a sheet or a menu is open.
    /// </summary>
    bool HasSheet { get; }

    /// <summary>
    /// Takes the focus from the text field and hides the keyboard.
    /// </summary>
    void HideKeyboard();

    /// <summary>
    /// Closes the top sheet or menu.
    /// </summary>
    void CloseTopSheet();

    /// <summary>
    /// Ends running page transitions at once: no action waits for an animation.
    /// </summary>
    void FinishTransitions();
}
