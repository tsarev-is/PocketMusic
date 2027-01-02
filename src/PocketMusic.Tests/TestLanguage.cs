using System.Globalization;
using PocketMusic.Core.Text;

[assembly: SetUICulture("ru-RU")]

namespace PocketMusic.Tests;

/// <summary>
/// The interface language of the tests: Russian unless a test asks for English.
/// </summary>
/// <remarks>
/// Non-UI tests switch with <c>[SetUICulture("en-US")]</c>, which holds for their own thread and async flow and is safe beside
/// parallel fixtures. Headless UI tests run on the one UI thread of their process, beside no other fixture, and switch the whole
/// process with <see cref="Use" />.
/// </remarks>
internal static class TestLanguage
{
    /// <summary>
    /// The Russian culture of the interface.
    /// </summary>
    public static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>
    /// The English culture of the interface.
    /// </summary>
    public static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    /// <summary>
    /// Makes a language the interface language of the process until the result is disposed.
    /// </summary>
    /// <param name="language">
    /// <c>en</c> or <c>ru</c>.
    /// </param>
    /// <returns>
    /// Restores the previous language.
    /// </returns>
    public static IDisposable Use(string language)
    {
        var culture = UiLanguage.Culture(language);
        var previousDefault = CultureInfo.DefaultThreadCurrentUICulture;
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
        return new Restore(() =>
        {
            CultureInfo.DefaultThreadCurrentUICulture = previousDefault;
            CultureInfo.CurrentUICulture = previous;
        });
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
