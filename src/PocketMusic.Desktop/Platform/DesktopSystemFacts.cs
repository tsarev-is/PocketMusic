using System.Runtime.InteropServices;
using Microsoft.Win32;
using PocketMusic.Core.Platform;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// The system and the processor, on Linux also the desktop, its window system and whether this is the AppImage.
/// </summary>
internal sealed class DesktopSystemFacts : ISystemFacts
{
    /// <inheritdoc />
    public string Describe()
    {
        var lines = new List<string> { $"{SystemName()}, {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}" };
        if (OperatingSystem.IsLinux())
        {
            // The window is drawn through X11, also in a session of Wayland.
            var window = Set("WAYLAND_DISPLAY") is not null ? "X11 (XWayland)" : "X11";
            lines.Add(Set("XDG_CURRENT_DESKTOP") is { } desktop ? $"{desktop}, {window}" : window);
            if (Set("APPIMAGE") is not null)
                lines.Add("AppImage");
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// The name of a Linux system.
    /// </summary>
    /// <param name="release">
    /// The text of <c>os-release</c>.
    /// </param>
    /// <returns>
    /// Its <c>PRETTY_NAME</c>, or <c>NAME</c> when it has none.
    /// </returns>
    internal static string? LinuxName(string release)
    {
        return Value("PRETTY_NAME=") ?? Value("NAME=");

        string? Value(string key) => release.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith(key, StringComparison.Ordinal))
            .Select(line => line[key.Length..].Trim().Trim('"', '\'')).FirstOrDefault(value => value.Length > 0);
    }

    /// <summary>
    /// The name of a Windows system: Windows 11 still calls itself Windows 10, only the number of the build tells them apart.
    /// </summary>
    /// <param name="build">
    /// The number of the build.
    /// </param>
    /// <param name="release">
    /// The release, as «24H2», when it is known.
    /// </param>
    /// <returns>
    /// «Windows 11 24H2 (26100)».
    /// </returns>
    internal static string WindowsName(int build, string? release) =>
        $"Windows {(build >= 22000 ? "11" : "10")}{(string.IsNullOrEmpty(release) ? "" : " " + release)} ({build})";

    private static string SystemName()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return WindowsName(Environment.OSVersion.Version.Build,
                    Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion", null) as string);
            foreach (var path in new[] { "/etc/os-release", "/usr/lib/os-release" })
            {
                if (File.Exists(path) && LinuxName(File.ReadAllText(path)) is { } name)
                    return name;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The report goes on without the exact name.
        }

        return OperatingSystem.IsWindows() ? "Windows" : "Linux";
    }

    private static string? Set(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
