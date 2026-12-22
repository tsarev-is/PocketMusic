using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace PocketMusic.Views;

/// <summary>
/// The window a system file picker is opened from. Android gives the answer only to the activity that asked: when that one is gone, the
/// choice ends empty, or the command that waits for it would stay busy for good.
/// </summary>
internal sealed class PickerWindow
{
    private TaskCompletionSource _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Gets the top level that opens the system window.
    /// </summary>
    internal TopLevel? Top { get; private set; }

    /// <summary>
    /// Takes the top level of the screen that is shown.
    /// </summary>
    /// <param name="top">
    /// The top level, or <see langword="null"/> when there is none.
    /// </param>
    internal void Attach(TopLevel? top)
    {
        if (ReferenceEquals(Top, top))
        {
            return;
        }

        Top = top;
        _gone.TrySetResult();
        _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Forgets the top level that goes, unless the next one has taken its place already.
    /// </summary>
    /// <param name="top">
    /// The top level that goes.
    /// </param>
    internal void Detach(TopLevel top)
    {
        if (ReferenceEquals(Top, top))
        {
            Attach(null);
        }
    }

    /// <summary>
    /// Opens the system picker.
    /// </summary>
    /// <param name="options">
    /// What may be chosen.
    /// </param>
    /// <returns>
    /// The files, none when nothing was chosen or the window is gone.
    /// </returns>
    internal Task<IReadOnlyList<IStorageFile>> OpenAsync(FilePickerOpenOptions options) =>
        Top?.StorageProvider is { CanOpen: true } storage
            ? WaitAsync(storage.OpenFilePickerAsync(options))
            : Task.FromResult<IReadOnlyList<IStorageFile>>([]);

    /// <summary>
    /// Waits for a choice as long as the window is there.
    /// </summary>
    /// <param name="choice">
    /// The choice the system window was opened for.
    /// </param>
    /// <returns>
    /// The files, none when the window went first.
    /// </returns>
    internal async Task<IReadOnlyList<IStorageFile>> WaitAsync(Task<IReadOnlyList<IStorageFile>> choice) =>
        await Task.WhenAny(choice, _gone.Task).ConfigureAwait(true) == choice ? await choice.ConfigureAwait(true) : [];
}
