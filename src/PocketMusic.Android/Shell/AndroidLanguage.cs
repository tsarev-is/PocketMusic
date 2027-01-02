using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.OS;
using Java.Util;
using PocketMusic.Core.Text;

namespace PocketMusic.Android.Shell;

/// <summary>
/// Picks the interface language from the language chosen for the app in the system settings («App languages») and the system
/// languages, applies it to the .NET texts and pins the Android resources to it when the system would choose another one.
/// </summary>
internal static class AndroidLanguage
{
    private static readonly Lock Gate = new();
    private static string? s_applied;

    /// <summary>
    /// Raised after <see cref="Apply" /> switched to another language; services that outlive the activity update their texts.
    /// </summary>
    public static event EventHandler? Changed;

    /// <summary>
    /// The interface language applied last, <see langword="null"/> before the first <see cref="Apply" />.
    /// </summary>
    public static string? Applied
    {
        get
        {
            lock (Gate)
                return s_applied;
        }
    }

    /// <summary>
    /// The language chosen for the app, empty when it follows the system.
    /// </summary>
    /// <param name="context">
    /// Any context of the app.
    /// </param>
    /// <returns>
    /// Language tags in their order.
    /// </returns>
    public static IReadOnlyList<string> AppLocales(Context context) =>
        Tags(Manager(context)?.ApplicationLocales);

    /// <summary>
    /// The languages of the system, whatever the app chose.
    /// </summary>
    /// <param name="context">
    /// Any context of the app.
    /// </param>
    /// <returns>
    /// Language tags in their order.
    /// </returns>
    public static IReadOnlyList<string> SystemLocales(Context context) =>
        Manager(context)?.SystemLocales is { } system ? Tags(system) : Tags(LocaleList.Default);

    /// <summary>
    /// Applies the interface language to the .NET texts and formats of the process.
    /// </summary>
    /// <param name="context">
    /// Any context of the app.
    /// </param>
    /// <returns>
    /// <see langword="true" /> when the language differs from the one applied before.
    /// </returns>
    public static bool Apply(Context context)
    {
        var language = UiLanguage.Resolve(AppLocales(context), SystemLocales(context));
        bool changed;
        lock (Gate)
        {
            if (s_applied == language)
                return false;
            changed = s_applied is not null;
            s_applied = language;
            UiLanguage.Apply(language);
        }

        if (changed)
            Changed?.Invoke(null, EventArgs.Empty);
        return changed;
    }

    /// <summary>
    /// Gives an existing notification channel its name in the interface language; the owner's settings of the channel stay.
    /// </summary>
    /// <param name="context">
    /// Any context of the app.
    /// </param>
    /// <param name="id">
    /// The channel.
    /// </param>
    /// <param name="name">
    /// Its name in the interface language.
    /// </param>
    /// <param name="description">
    /// Its description, or <see langword="null"/> for none.
    /// </param>
    public static void RenameChannel(Context context, string id, string name, string? description = null)
    {
        if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager ||
            manager.GetNotificationChannel(id) is not { } existing)
            return;
        using (existing)
        using (var channel = new NotificationChannel(id, name, existing.Importance))
        {
            if (description is not null)
                channel.Description = description;
            manager.CreateNotificationChannel(channel);
        }
    }

    /// <summary>
    /// A context whose Android resources (widget, notifications, Android Auto texts in <c>values*/strings.xml</c>) use the interface
    /// language: when the app follows a system whose first language the interface does not have, Android would otherwise take
    /// another one from further down the list while the interface is English.
    /// </summary>
    /// <param name="context">
    /// The base context given to <c>AttachBaseContext</c>.
    /// </param>
    /// <returns>
    /// The same context, or one with only its locales pinned to the interface language.
    /// </returns>
    public static Context? Wrap(Context? context)
    {
        if (context is null)
            return null;
        try
        {
            var app = AppLocales(context);
            var system = SystemLocales(context);
            return UiLanguage.PinsAndroidResources(app, system) ? Pinned(context, UiLanguage.Resolve(app, system)) : context;
        }
        catch (Java.Lang.Exception)
        {
            return context;
        }
    }

    /// <summary>
    /// A context that reads Android resources in the interface language of this moment, for texts drawn by long-lived services
    /// (the widget, notifications): their own context may have been made for an earlier language.
    /// </summary>
    /// <param name="context">
    /// Any context of the app.
    /// </param>
    /// <returns>
    /// A context with only its locales set to the interface language.
    /// </returns>
    public static Context Texts(Context context)
    {
        try
        {
            var language = Applied ?? UiLanguage.Resolve(AppLocales(context), SystemLocales(context));
            return Pinned(context, language);
        }
        catch (Java.Lang.Exception)
        {
            return context;
        }
    }

    // Only the locales are overridden; the font scale, night mode and the rest keep following the system.
    private static Context Pinned(Context context, string language)
    {
        using var configuration = new Configuration();
        using var locale = Locale.ForLanguageTag(language)!;
        using var locales = new LocaleList(locale);
        configuration.Locales = locales;
        return context.CreateConfigurationContext(configuration) ?? context;
    }

    /// <summary>
    /// The system screen that chooses the language of Pocket Music.
    /// </summary>
    /// <param name="packageName">
    /// The package of the app.
    /// </param>
    /// <returns>
    /// The intent of «App languages» for the package.
    /// </returns>
    public static Intent SettingsIntent(string packageName) =>
        new Intent(global::Android.Provider.Settings.ActionAppLocaleSettings)
            .SetData(global::Android.Net.Uri.FromParts("package", packageName, null))
            .AddFlags(ActivityFlags.NewTask);

    private static LocaleManager? Manager(Context context) =>
        context.GetSystemService(Java.Lang.Class.FromType(typeof(LocaleManager))) as LocaleManager;

    private static List<string> Tags(LocaleList? list)
    {
        var tags = new List<string>();
        if (list is null)
            return tags;
        for (var i = 0; i < list.Size(); i++)
        {
            if (list.Get(i)?.ToLanguageTag() is { Length: > 0 } tag)
                tags.Add(tag);
        }

        return tags;
    }
}
