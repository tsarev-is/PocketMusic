namespace PocketMusic.Settings;

/// <summary>
/// The version name and numeric code of the installed app, and the short hash of the commit it was built from: with a plus when the
/// build had changes outside it, empty when it was built without git.
/// </summary>
public sealed record InstalledVersion(string Name, long Code, string? Commit = null)
{
    /// <summary>
    /// Formats the name and the commit for the About section.
    /// </summary>
    public string Display => string.IsNullOrEmpty(Commit) ? Name : $"{Name} ({Commit})";
}

/// <summary>
/// Opens the shared restore flow from Settings.
/// </summary>
public interface ISettingsRestore
{
    /// <summary>
    /// Raised after a snapshot replaces the library.
    /// </summary>
    event EventHandler? Restored;
    /// <summary>
    /// Shows the snapshot preview and returns whether any snapshots were found.
    /// </summary>
    Task<bool> OpenLatestAsync();
}

/// <summary>
/// Offers the local diagnostic archive through the platform share sheet.
/// </summary>
public interface ISettingsDiagnostics
{
    /// <summary>
    /// Exports the log and metadata, applying the privacy choice and including a database report when supplied.
    /// </summary>
    Task ExportAsync(bool scrub, string? databaseReport = null);

    /// <summary>
    /// Earlier ends of the app process as the phone recorded them, newest first.
    /// </summary>
    IReadOnlyList<Core.Diagnostics.ProcessExit> RecentExits() => [];

    /// <summary>
    /// Raised when new exits have been recorded after the screen read them.
    /// </summary>
    event Action? ExitsChanged
    {
        add { }
        remove { }
    }
}

/// <summary>
/// The language of Pocket Music chosen in the system settings («App languages»).
/// </summary>
public interface IAppLanguage
{
    /// <summary>
    /// Gets the language chosen for the app (<c>en</c> or <c>ru</c>), or <see langword="null"/> when it follows the system.
    /// </summary>
    string? Chosen { get; }

    /// <summary>
    /// Gets the interface language in use, <c>en</c> or <c>ru</c>.
    /// </summary>
    string Current { get; }

    /// <summary>
    /// Opens the system screen that chooses the language of Pocket Music.
    /// </summary>
    void OpenSystemSettings();

    /// <summary>
    /// Whether the language is chosen in the app itself, because the system has no such setting for one app.
    /// </summary>
    bool ChoosesInApp => false;

    /// <summary>
    /// The language that follows the system.
    /// </summary>
    string OfSystem => Current;

    /// <summary>
    /// Takes the language chosen in the app; nothing where the system keeps the choice.
    /// </summary>
    /// <param name="language">
    /// The language, or <c>null</c> to follow the system.
    /// </param>
    void Choose(string? language)
    {
    }
}
