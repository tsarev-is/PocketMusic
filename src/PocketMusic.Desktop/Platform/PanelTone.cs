using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Whether the panel with the icons of the apps is dark, which decides the color of a monochrome icon.
/// </summary>
internal static class PanelTone
{
    /// <summary>
    /// Asks this desktop.
    /// </summary>
    /// <param name="darkApps">
    /// Whether the system asks the apps to be dark.
    /// </param>
    /// <returns>
    /// Whether the panel is dark.
    /// </returns>
    public static bool IsDark(bool darkApps)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return IsTaskbarDark();
            var config = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            var theme = Path.Combine(config, "plasmarc");
            return IsDark(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"), File.Exists(theme) ? File.ReadAllLines(theme) : [], darkApps);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return darkApps;
        }
    }

    /// <summary>
    /// Tells it from what a Linux desktop says.
    /// </summary>
    /// <param name="desktop">
    /// The name of the desktop.
    /// </param>
    /// <param name="plasma">
    /// The settings of the Plasma theme.
    /// </param>
    /// <param name="darkApps">
    /// Whether the system asks the apps to be dark.
    /// </param>
    /// <returns>
    /// Whether the panel is dark.
    /// </returns>
    internal static bool IsDark(string? desktop, IEnumerable<string> plasma, bool darkApps)
    {
        // The bar of GNOME is dark whatever the apps are.
        if (desktop?.Contains("GNOME", StringComparison.OrdinalIgnoreCase) == true)
            return true;
        if (desktop?.Contains("KDE", StringComparison.OrdinalIgnoreCase) != true)
            return darkApps;

        // A theme of the panel with a tone of its own, as in Breeze Twilight; the usual one follows the colors of the system.
        var name = plasma.SkipWhile(line => line.Trim() != "[Theme]").Skip(1).TakeWhile(line => !line.StartsWith('['))
            .FirstOrDefault(line => line.StartsWith("name=", StringComparison.Ordinal)) ?? "";
        return name.Contains("dark", StringComparison.OrdinalIgnoreCase) || (!name.Contains("light", StringComparison.OrdinalIgnoreCase) && darkApps);
    }

    // The taskbar has a tone apart from that of the apps.
    [SupportedOSPlatform("windows")]
    private static bool IsTaskbarDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is not 1;
    }
}
