using System.Globalization;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;
using PocketMusic.Settings;

namespace PocketMusic.Desktop.Platform;

/// <summary>
/// The language of the interface: the one chosen in the settings of the app, or the one of the system.
/// </summary>
/// <param name="settings">
/// The settings of this computer.
/// </param>
/// <param name="system">
/// The language of the system, read before the app changed the culture.
/// </param>
internal sealed class DesktopLanguage(IAppSettings settings, string system) : IAppLanguage
{
    private const string Key = "desktop.language";

    /// <summary>
    /// Raised after the owner chose another language.
    /// </summary>
    public event Action? Changed;

    /// <inheritdoc />
    public string? Chosen => settings.Get(Key) is { Length: > 0 } language ? UiLanguage.Of(language) : null;

    /// <inheritdoc />
    public string Current => Chosen ?? OfSystem;

    /// <inheritdoc />
    public string OfSystem => UiLanguage.Of(system) ?? UiLanguage.English;

    /// <inheritdoc />
    public bool ChoosesInApp => true;

    /// <summary>
    /// Applies the language to the texts and the formats of the app.
    /// </summary>
    public void Apply() => UiLanguage.Apply(Current);

    /// <inheritdoc />
    public void Choose(string? language)
    {
        var before = Current;
        settings.Set(Key, language ?? "");
        if (Current == before)
            return;
        Apply();
        Changed?.Invoke();
    }

    /// <inheritdoc />
    public void OpenSystemSettings()
    {
        // The choice is made in the app.
    }

    /// <summary>
    /// The language of the system.
    /// </summary>
    /// <returns>
    /// Its tag.
    /// </returns>
    public static string ReadSystem() => CultureInfo.CurrentUICulture.Name;
}
