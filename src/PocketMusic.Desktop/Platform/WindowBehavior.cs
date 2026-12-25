using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using PocketMusic.Core.Platform;
using PocketMusic.Settings;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// Keeps what the window does on closing, and the entry the system starts the app by.
/// </summary>
/// <param name="settings">
/// The settings of this computer.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
/// <param name="autostart">
/// The folder of the entries on Linux, or <c>null</c> for the usual one.
/// </param>
/// <param name="program">
/// The program to start, or <c>null</c> for the running one.
/// </param>
internal sealed class WindowBehavior(IAppSettings settings, ILogger<WindowBehavior> logger, string? autostart = null, string? program = null) : IWindowBehavior
{
    private const string TrayKey = "desktop.tray", IconKey = "desktop.tray.icon", RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "PocketMusic";

    private readonly string _entry = Path.Combine(autostart ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "autostart"), "pocket-music.desktop");

    private readonly string? _program = program ?? Environment.ProcessPath;

    /// <inheritdoc />
    public bool StaysInTray
    {
        get => settings.Get(TrayKey) != "0";
        set => settings.Set(TrayKey, value ? "1" : "0");
    }

    /// <summary>
    /// Raised when the owner has chosen another icon for the tray.
    /// </summary>
    public event Action? TrayIconChanged;

    /// <inheritdoc />
    public bool HasPlainTrayIcon
    {
        get => settings.Get(IconKey) != "color";
        set
        {
            settings.Set(IconKey, value ? "plain" : "color");
            TrayIconChanged?.Invoke();
        }
    }

    /// <inheritdoc />
    public bool StartsWithSystem
    {
        get
        {
            try
            {
                return OperatingSystem.IsWindows() ? ReadRun() : File.Exists(_entry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public bool StartWithSystem(bool starts)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                WriteRun(starts);
            else if (!starts)
                File.Delete(_entry);
            else
                WriteEntry();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            logger.LogWarning($"The start with the system could not be changed ({exception.GetType().Name}).");
            return false;
        }
    }

    private void WriteEntry()
    {
        var path = _program ?? throw new InvalidOperationException("The program has no path.");
        Directory.CreateDirectory(Path.GetDirectoryName(_entry)!);
        File.WriteAllText(_entry, $"""
            [Desktop Entry]
            Type=Application
            Name=Pocket Music
            Exec={Quote(path)} --hidden
            Terminal=false

            """);
    }

    // The specification of the entries: inside quotes these four are escaped, and a percent sign is doubled.
    internal static string Quote(string path)
    {
        var text = new System.Text.StringBuilder("\"");
        foreach (var sign in path)
        {
            // The backslash itself is read twice: as a string of the file, then as an argument.
            text.Append(sign switch { '\\' => @"\\\\", '"' => "\\\\\"", '`' => @"\\`", '$' => @"\\$", '%' => "%%", _ => sign.ToString() });
        }

        return text.Append('"').ToString();
    }

    [SupportedOSPlatform("windows")]
    private static bool ReadRun()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunName) is not null;
    }

    [SupportedOSPlatform("windows")]
    private void WriteRun(bool starts)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (starts)
            key.SetValue(RunName, $"\"{_program ?? throw new InvalidOperationException("The program has no path.")}\" --hidden");
        else
            key.DeleteValue(RunName, throwOnMissingValue: false);
    }
}
