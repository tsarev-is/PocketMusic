namespace PocketMusic.Settings;

/// <summary>
/// The version name and numeric code of the installed app.
/// </summary>
public sealed record InstalledVersion(string Name, long Code)
{
    /// <summary>
    /// Formats the name and code for the About section.
    /// </summary>
    public string Display => FormattableString.Invariant($"{Name} ({Code})");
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
