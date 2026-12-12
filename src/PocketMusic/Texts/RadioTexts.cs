using System.Globalization;
using PocketMusic.Core.Playback;
using PocketMusic.Core.InternetRadio;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Интернет-радио»: the section «Радио» of the library, the sheet «Что уходит наружу», the row of «Внешние сервисы», the
/// states of a station in the player and the rows of the journal.
/// </summary>
public static class RadioTexts
{
    public static string Section => Strings.Radio_Section;
    public static string Favorites => Strings.Radio_Favorites;
    public static string Recent => Strings.Radio_Recent;
    public static string Search => Strings.Radio_Search;
    public static string AddByLink => Strings.Radio_AddByLink;
    public static string Operation => Strings.Radio_Operation;
    public static string ServiceHint => Strings.Radio_ServiceHint;
    public static string Explanation => Strings.Radio_Explanation;
    public static string TurnOnRadio => Strings.Radio_TurnOnRadio;
    public static string SheetTitle => Strings.Radio_SheetTitle;
    public static string SheetCatalog => Strings.Radio_SheetCatalog;
    public static string SheetStream => Strings.Radio_SheetStream;
    public static string SheetNever => Strings.Radio_SheetNever;
    public static string TurnOn => Strings.Radio_TurnOn;
    public static string NotNow => Strings.Radio_NotNow;
    public static string WifiOnly => Strings.Radio_WifiOnly;
    public static string WifiOnlyHint => Strings.Radio_WifiOnlyHint;
    public static string OnAir => Strings.Radio_OnAir;
    public static string Connecting => Strings.Radio_Connecting;
    public static string Reconnecting => Strings.Radio_Reconnecting;
    public static string Unavailable => Strings.Radio_Unavailable;
    public static string Retry => Strings.Radio_Retry;
    public static string NoNetwork => Strings.Radio_NoNetwork;
    public static string Change => Strings.Radio_Change;
    public static string Paused => Strings.Radio_Paused;
    public static string CatalogUnavailable => Strings.Radio_CatalogUnavailable;
    public static string Searching => Strings.Radio_Searching;
    public static string NoFavoritesTitle => Strings.Radio_NoFavoritesTitle;
    public static string NoFavoritesText => Strings.Radio_NoFavoritesText;
    public static string NoRecentTitle => Strings.Radio_NoRecentTitle;
    public static string NoRecentText => Strings.Radio_NoRecentText;
    public static string NothingFoundTitle => Strings.Radio_NothingFoundTitle;
    public static string NothingFoundText => Strings.Radio_NothingFoundText;
    public static string ToFavorites => Strings.Radio_ToFavorites;
    public static string RemoveFavorite => Strings.Radio_RemoveFavorite;
    public static string OpenSite => Strings.Radio_OpenSite;
    public static string ToWishlist => Strings.Radio_ToWishlist;
    public static string AddedToWishlist => Strings.Radio_AddedToWishlist;
    public static string AlreadyInWishlist => Strings.Radio_AlreadyInWishlist;
    public static string WishlistOrigin => Strings.Radio_WishlistOrigin;
    public static string LinkField => Strings.Radio_LinkField;
    public static string NameField => Strings.Radio_NameField;
    public static string Add => Strings.Radio_Add;
    public static string Checking => Strings.Radio_Checking;
    public static string NoStream => Strings.Radio_NoStream;
    public static string NotAddress => Strings.Radio_NotAddress;
    public static string Unreachable => Strings.Radio_Unreachable;
    public static string LinkWifiOnly => Strings.Radio_LinkWifiOnly;
    public static string Added => Strings.Radio_Added;
    public static string Country => Strings.Radio_Country;
    public static string AnyCountry => Strings.Radio_AnyCountry;
    public static string AnyGenre => Strings.Radio_AnyGenre;
    public static string More => Strings.Radio_More;
    public static string CatalogOperation => Strings.Radio_CatalogOperation;
    public static string StreamOperation => Strings.Radio_StreamOperation;
    public static string StationServer => Strings.Radio_StationServer;
    public static string ConsentRequired => Strings.Radio_ConsentRequired;
    public static string Logo => Strings.Radio_Logo;

    /// <summary>
    /// The line under the name of a station in the player: its track, or its state.
    /// </summary>
    /// <param name="radio">
    /// The station of the player.
    /// </param>
    /// <returns>
    /// «Кино - Группа крови», «В эфире», «Станция недоступна».
    /// </returns>
    public static string Line(RadioInfo radio) => radio.Status == RadioStatus.OnAir && radio.NowPlaying is { } track ? track.Display : Status(radio.Status);

    /// <summary>
    /// The state of a station.
    /// </summary>
    /// <param name="status">
    /// The state.
    /// </param>
    /// <returns>
    /// Its text.
    /// </returns>
    public static string Status(RadioStatus status) => status switch
    {
        RadioStatus.OnAir => OnAir,
        RadioStatus.Connecting => Connecting,
        RadioStatus.Reconnecting => Reconnecting,
        RadioStatus.Unavailable => Unavailable,
        RadioStatus.NoNetwork => NoNetwork,
        RadioStatus.WifiOnly => WifiOnly,
        _ => Paused,
    };

    /// <summary>
    /// The action that a state of a station offers: «Повторить», «Изменить».
    /// </summary>
    /// <param name="status">
    /// The state.
    /// </param>
    /// <returns>
    /// The text of the button, or <see langword="null"/>.
    /// </returns>
    public static string? Action(RadioStatus status) => status switch
    {
        RadioStatus.Unavailable => Retry,
        RadioStatus.WifiOnly => Change,
        _ => null,
    };

    /// <summary>
    /// The second line of a row of a station: its genres and the format of its stream.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <returns>
    /// «jazz, smooth jazz · MP3 128».
    /// </returns>
    public static string Details(RadioStation station) =>
        string.Join(" · ", new[] { string.Join(", ", station.TagList()), station.Format }.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>
    /// What TalkBack reads for a row of a station: one phrase.
    /// </summary>
    /// <param name="station">
    /// The station.
    /// </param>
    /// <param name="playing">
    /// Whether it plays now.
    /// </param>
    /// <returns>
    /// «Станция „Radio Jazz“, jazz, MP3 128, играет сейчас».
    /// </returns>
    public static string Speech(RadioStation station, bool playing)
    {
        var details = Details(station).Replace(" · ", ", ", StringComparison.Ordinal);
        return Loc.Format(Strings.Radio_StationSpeech, station.Name) + (details.Length > 0 ? ", " + details : "") + (playing ? ", " + Strings.Radio_PlayingNow : "");
    }

    /// <summary>
    /// The name of a country in the interface language, or the name the catalog gives.
    /// </summary>
    /// <param name="code">
    /// The ISO 3166-1 code.
    /// </param>
    /// <param name="fallback">
    /// The name of the catalog.
    /// </param>
    /// <returns>
    /// «Россия».
    /// </returns>
    public static string CountryName(string code, string? fallback = null) =>
        Countries.Contains(code.ToUpperInvariant()) && Strings.ResourceManager.GetString("Radio.Country" + code.ToUpperInvariant(), Strings.Culture) is { } name
            ? name
            : fallback ?? code.ToUpperInvariant();

    /// <summary>
    /// The country of the phone, the default of the search.
    /// </summary>
    /// <returns>
    /// The ISO 3166-1 code, or <see langword="null"/> when the phone does not tell it.
    /// </returns>
    public static string? PhoneCountry()
    {
        try
        {
            var code = RegionInfo.CurrentRegion.TwoLetterISORegionName;
            return code.Length == 2 && code.All(char.IsAsciiLetter) && code != "IV" ? code.ToUpperInvariant() : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // The countries whose names the resources hold (keys Radio.Country<code>).
    private static readonly HashSet<string> Countries = new(StringComparer.Ordinal)
    {
        "RU", "BY", "UA", "KZ", "UZ", "KG", "AM", "GE", "AZ", "MD", "LV", "LT", "EE", "FI", "SE",
        "NO", "DK", "DE", "AT", "CH", "FR", "BE", "NL", "LU", "GB", "IE", "ES", "PT", "IT", "GR",
        "PL", "CZ", "SK", "HU", "RO", "BG", "RS", "HR", "SI", "TR", "IL", "US", "CA", "MX", "BR",
        "AR", "CL", "CO", "JP", "CN", "KR", "IN", "TH", "VN", "ID", "AU", "NZ", "ZA", "EG", "AE",
    };
}
