using Android.Content;
using PocketMusic.Core.Text;
using PocketMusic.Settings;

namespace PocketMusic.Android.Shell;

/// <summary>
/// The language of Pocket Music in «App languages» of the system settings.
/// </summary>
/// <param name="context">
/// The application.
/// </param>
internal sealed class AndroidAppLanguage(Context context) : IAppLanguage
{
    /// <inheritdoc />
    public string? Chosen => AndroidLanguage.AppLocales(context) is [var first, ..] ? UiLanguage.Of(first) ?? UiLanguage.English : null;

    /// <inheritdoc />
    public string Current => AndroidLanguage.Applied
        ?? UiLanguage.Resolve(AndroidLanguage.AppLocales(context), AndroidLanguage.SystemLocales(context));

    /// <inheritdoc />
    public void OpenSystemSettings()
    {
        using var intent = AndroidLanguage.SettingsIntent(context.PackageName!);
        context.StartActivity(intent);
    }
}
