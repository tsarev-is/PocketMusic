using System.Globalization;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Radio;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Интернет-радио»: the section «Радио» of the library, the sheet «Что уходит наружу», the row of «Внешние сервисы», the
/// states of a station in the player and the rows of the journal.
/// </summary>
public static class RadioTexts
{
    public const string Section = "Радио",
        Favorites = "Избранные",
        Recent = "Недавние",
        Search = "Найти станцию",
        AddByLink = "Добавить по ссылке",
        Operation = "Интернет-радио",
        ServiceHint = "Поиск станций в каталоге Radio Browser и потоки станций с их серверов, только пока станция играет",
        Explanation = "Станции играют с серверов их владельцев, а найти их помогает общественный каталог Radio Browser. Пока интернет-радио выключено, приложение никуда не обращается.",
        TurnOnRadio = "Включить интернет-радио",
        SheetTitle = "Что уходит наружу",
        SheetCatalog = "Текст поиска, выбранный жанр и страна уходят в общественный каталог Radio Browser. Логотипы станций загружаются с их адресов.",
        SheetStream = "Поток идёт с сервера станции, только пока она играет. Сервер видит адрес телефона и время прослушивания.",
        SheetNever = "Каталог не узнаёт, какую станцию вы слушаете. История прослушиваний, отметки ♥ и коллекция не отправляются никогда.",
        TurnOn = "Включить",
        NotNow = "Не сейчас",
        WifiOnly = "Радио только по Wi-Fi",
        WifiOnlyHint = "В мобильной сети станции не запускаются",
        OnAir = "В эфире",
        Connecting = "Подключение",
        Reconnecting = "Переподключение",
        Unavailable = "Станция недоступна",
        Retry = "Повторить",
        NoNetwork = "Нет сети",
        Change = "Изменить",
        Paused = "На паузе",
        CatalogUnavailable = "Каталог станций недоступен",
        Searching = "Ищем станции",
        NoFavoritesTitle = "Пока нет избранных станций",
        NoFavoritesText = "Найдите станцию или добавьте её по ссылке",
        NoRecentTitle = "Пока пусто",
        NoRecentText = "Здесь появятся станции, которые вы слушали",
        NothingFoundTitle = "Ничего не найдено",
        NothingFoundText = "Попробуйте другое название, жанр или страну",
        ToFavorites = "В избранное",
        RemoveFavorite = "Убрать из избранного",
        OpenSite = "Открыть сайт станции",
        ToWishlist = "В желаемое",
        AddedToWishlist = "Добавлено в желаемое",
        AlreadyInWishlist = "Уже в желаемом",
        WishlistOrigin = "из радио",
        LinkField = "Адрес потока или плейлиста",
        NameField = "Название",
        Add = "Добавить",
        Checking = "Проверяем ссылку",
        NoStream = "По этой ссылке нет радиопотока",
        NotAddress = "Нужен адрес, который начинается с http:// или https://",
        Unreachable = "Сервер станции не отвечает. Проверьте ссылку или попробуйте позже.",
        LinkWifiOnly = "Включено «Радио только по Wi-Fi», а телефон сейчас в мобильной сети",
        Added = "Станция в избранном",
        Country = "Страна",
        AnyCountry = "Любая страна",
        AnyGenre = "Все жанры",
        More = "Ещё",
        CatalogOperation = "Каталог радиостанций",
        StreamOperation = "Поток радиостанции",
        StationServer = "Сервер станции",
        ConsentRequired = "Интернет-радио выключено. Включите его во внешних сервисах.",
        Logo = "Логотип станции";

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
        return "Станция „" + station.Name + "“" + (details.Length > 0 ? ", " + details : "") + (playing ? ", играет сейчас" : "");
    }

    /// <summary>
    /// The name of a country in Russian, or the name the catalog gives.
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
        Countries.TryGetValue(code.ToUpperInvariant(), out var name) ? name : fallback ?? code.ToUpperInvariant();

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

    private static readonly Dictionary<string, string> Countries = new(StringComparer.Ordinal)
    {
        ["RU"] = "Россия", ["BY"] = "Беларусь", ["UA"] = "Украина", ["KZ"] = "Казахстан", ["UZ"] = "Узбекистан", ["KG"] = "Киргизия",
        ["AM"] = "Армения", ["GE"] = "Грузия", ["AZ"] = "Азербайджан", ["MD"] = "Молдова", ["LV"] = "Латвия", ["LT"] = "Литва",
        ["EE"] = "Эстония", ["FI"] = "Финляндия", ["SE"] = "Швеция", ["NO"] = "Норвегия", ["DK"] = "Дания", ["DE"] = "Германия",
        ["AT"] = "Австрия", ["CH"] = "Швейцария", ["FR"] = "Франция", ["BE"] = "Бельгия", ["NL"] = "Нидерланды", ["LU"] = "Люксембург",
        ["GB"] = "Великобритания", ["IE"] = "Ирландия", ["ES"] = "Испания", ["PT"] = "Португалия", ["IT"] = "Италия", ["GR"] = "Греция",
        ["PL"] = "Польша", ["CZ"] = "Чехия", ["SK"] = "Словакия", ["HU"] = "Венгрия", ["RO"] = "Румыния", ["BG"] = "Болгария",
        ["RS"] = "Сербия", ["HR"] = "Хорватия", ["SI"] = "Словения", ["TR"] = "Турция", ["IL"] = "Израиль", ["US"] = "США",
        ["CA"] = "Канада", ["MX"] = "Мексика", ["BR"] = "Бразилия", ["AR"] = "Аргентина", ["CL"] = "Чили", ["CO"] = "Колумбия",
        ["JP"] = "Япония", ["CN"] = "Китай", ["KR"] = "Южная Корея", ["IN"] = "Индия", ["TH"] = "Таиланд", ["VN"] = "Вьетнам",
        ["ID"] = "Индонезия", ["AU"] = "Австралия", ["NZ"] = "Новая Зеландия", ["ZA"] = "ЮАР", ["EG"] = "Египет", ["AE"] = "ОАЭ",
    };
}
