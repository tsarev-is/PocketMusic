using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Shell;

/// <summary>
/// Shows a sheet over the shell from a service that has no view of its own (the actions of «Здоровье библиотеки» and «О треке»).
/// </summary>
public sealed class SheetPresenter
{
    /// <summary>
    /// The sheets of the shell, once it is shown.
    /// </summary>
    public SheetHost? Host { get; private set; }

    /// <summary>
    /// Shows a sheet; nothing happens before the shell is shown.
    /// </summary>
    /// <param name="sheet">
    /// The sheet.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the sheet is shown.
    /// </returns>
    public bool Show(BottomSheet sheet)
    {
        if (Host is not { } host)
        {
            return false;
        }

        host.Show(sheet);
        return true;
    }

    /// <summary>
    /// Takes the sheets of the shell.
    /// </summary>
    /// <param name="host">
    /// The sheets.
    /// </param>
    internal void Attach(SheetHost host) => Host = host;

    /// <summary>
    /// Forgets the sheets of a shell that goes, unless the next shell has given its own already.
    /// </summary>
    /// <param name="host">
    /// The sheets.
    /// </param>
    internal void Detach(SheetHost host)
    {
        if (ReferenceEquals(Host, host)) Host = null;
    }
}
