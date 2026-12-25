namespace PocketMusic.Desktop;

/// <summary>
/// What the command line and the environment ask for.
/// </summary>
/// <param name="MusicFolder">
/// The folder with the music, chosen without the dialog.
/// </param>
/// <param name="AudioOutput">
/// The audio output of libmpv, or <c>null</c> for its own choice.
/// </param>
/// <param name="Verbose">
/// Whether the log also goes to the console.
/// </param>
/// <param name="Hidden">
/// Whether the app starts in the tray, without its window.
/// </param>
/// <param name="Help">
/// Whether only the help was asked for.
/// </param>
/// <param name="Unknown">
/// The first argument the app does not know.
/// </param>
internal sealed record DesktopOptions(string? MusicFolder = null, string? AudioOutput = null, bool Verbose = false, bool Hidden = false, bool Help = false, string? Unknown = null,
    bool Version = false, int? After = null)
{
    /// <summary>
    /// The text of the help.
    /// </summary>
    public const string Usage = """
        pocket-music [options]
          --music-folder PATH   use this folder with music
          --audio-output NAME   the audio output of libmpv (pulse, pipewire, alsa, wasapi, null)
          --hidden              start in the tray, without a window
          --verbose             write the log to the console
          --version             show the version
          --help                show this help
        """;

    /// <summary>
    /// Reads the arguments.
    /// </summary>
    /// <param name="args">
    /// The arguments.
    /// </param>
    /// <returns>
    /// The options.
    /// </returns>
    public static DesktopOptions Read(IReadOnlyList<string> args)
    {
        var options = new DesktopOptions();
        for (var i = 0; i < args.Count; i++)
        {
            var next = i + 1 < args.Count ? args[i + 1] : null;
            switch (args[i])
            {
                case "--music-folder" when next is not null:
                    options = options with { MusicFolder = Path.GetFullPath(next) };
                    i++;
                    break;
                case "--audio-output" when next is not null:
                    options = options with { AudioOutput = next };
                    i++;
                    break;
                case "--hidden":
                    options = options with { Hidden = true };
                    break;
                case "--verbose":
                    options = options with { Verbose = true };
                    break;
                case "--version":
                    options = options with { Version = true };
                    break;
                // Not in the help: the version before this one passes its own number when it installs an update.
                case "--after" when int.TryParse(next, out var process):
                    options = options with { After = process };
                    i++;
                    break;
                case "--help" or "-h":
                    options = options with { Help = true };
                    break;
                default:
                    return options with { Unknown = args[i] };
            }
        }

        return options;
    }
}
