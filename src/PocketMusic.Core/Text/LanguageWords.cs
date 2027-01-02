namespace PocketMusic.Core.Text;

/// <summary>
/// The words and the patterns of a language for <see cref="LanguageFormatter" />.
/// </summary>
public sealed record LanguageWords
{
    /// <summary>
    /// The culture of the formats, such as <c>de-DE</c>.
    /// </summary>
    public required string Culture { get; init; }

    /// <summary>
    /// What stands between the thousands; the decimal separator is a comma.
    /// </summary>
    public required string Thousands { get; init; }

    /// <summary>
    /// The pattern of a share, {0} the number.
    /// </summary>
    public required string Percent { get; init; }

    /// <summary>
    /// The nouns in the order of <see cref="Noun" />.
    /// </summary>
    public required PluralForms[] Nouns { get; init; }

    /// <summary>
    /// For a language with two plurals: whether a number other than one takes <see cref="PluralForms.Few" />, otherwise it takes
    /// <see cref="PluralForms.Many" />. <see langword="null" /> for a language with one plural.
    /// </summary>
    public Func<long, bool?>? Plural { get; init; }

    /// <summary>
    /// The hour, the minute and the second after «of», when they differ from the nouns.
    /// </summary>
    public PluralForms[]? TimeGenitive { get; init; }

    /// <summary>
    /// The short day, hour and minute of a length.
    /// </summary>
    public required (string Day, string Hour, string Minute) ShortUnits { get; init; }

    /// <summary>
    /// Today.
    /// </summary>
    public required string Today { get; init; }

    /// <summary>
    /// Yesterday.
    /// </summary>
    public required string Yesterday { get; init; }

    /// <summary>
    /// The pattern of two to six days ago, {0} the number.
    /// </summary>
    public required string DaysAgo { get; init; }

    /// <summary>
    /// The pattern of a date: {0} the day, {1} the month.
    /// </summary>
    public required string Date { get; init; }

    /// <summary>
    /// The pattern of a date with {2}, the year.
    /// </summary>
    public required string DateWithYear { get; init; }

    /// <summary>
    /// The months.
    /// </summary>
    public required string[] Months { get; init; }

    /// <summary>
    /// The months in a date, when they differ.
    /// </summary>
    public string[]? MonthsGenitive { get; init; }

    /// <summary>
    /// The short months of a date.
    /// </summary>
    public required string[] ShortMonths { get; init; }

    /// <summary>
    /// Spanish.
    /// </summary>
    public static LanguageWords Spanish { get; } = new()
    {
        Culture = "es-ES", Thousands = ".", Percent = "{0}\u00a0%",
        Nouns =
        [
            new("canción", "canciones"), new("álbum", "álbumes"), new("artista", "artistas"), new("playlist", "playlists"), new("archivo", "archivos"),
            new("copia", "copias"), new("día", "días"), new("hora", "horas"), new("minuto", "minutos"), new("segundo", "segundos"),
        ],
        ShortUnits = ("d", "h", "min"), Today = "hoy", Yesterday = "ayer", DaysAgo = "hace {0} días",
        Date = "{0} de {1}", DateWithYear = "{0} de {1} de {2}",
        Months = ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"],
        ShortMonths = ["ene.", "feb.", "mar.", "abr.", "may.", "jun.", "jul.", "ago.", "sept.", "oct.", "nov.", "dic."],
    };

    /// <summary>
    /// Portuguese as in Brazil.
    /// </summary>
    public static LanguageWords Portuguese { get; } = new()
    {
        Culture = "pt-BR", Thousands = ".", Percent = "{0}%",
        Nouns =
        [
            new("música", "músicas"), new("álbum", "álbuns"), new("artista", "artistas"), new("playlist", "playlists"), new("arquivo", "arquivos"),
            new("cópia", "cópias"), new("dia", "dias"), new("hora", "horas"), new("minuto", "minutos"), new("segundo", "segundos"),
        ],
        ShortUnits = ("d", "h", "min"), Today = "hoje", Yesterday = "ontem", DaysAgo = "há {0} dias",
        Date = "{0} de {1}", DateWithYear = "{0} de {1} de {2}",
        Months = ["janeiro", "fevereiro", "março", "abril", "maio", "junho", "julho", "agosto", "setembro", "outubro", "novembro", "dezembro"],
        ShortMonths = ["jan.", "fev.", "mar.", "abr.", "mai.", "jun.", "jul.", "ago.", "set.", "out.", "nov.", "dez."],
    };

    /// <summary>
    /// German.
    /// </summary>
    public static LanguageWords German { get; } = new()
    {
        Culture = "de-DE", Thousands = ".", Percent = "{0}\u00a0%",
        Nouns =
        [
            new("Titel", "Titel"), new("Album", "Alben"), new("Künstler", "Künstler"), new("Playlist", "Playlists"), new("Datei", "Dateien"),
            new("Kopie", "Kopien"), new("Tag", "Tage"), new("Stunde", "Stunden"), new("Minute", "Minuten"), new("Sekunde", "Sekunden"),
        ],
        ShortUnits = ("Tg.", "Std.", "Min."), Today = "heute", Yesterday = "gestern", DaysAgo = "vor {0} Tagen",
        Date = "{0}. {1}", DateWithYear = "{0}. {1} {2}",
        Months = ["Januar", "Februar", "März", "April", "Mai", "Juni", "Juli", "August", "September", "Oktober", "November", "Dezember"],
        ShortMonths = ["Jan.", "Feb.", "März", "Apr.", "Mai", "Juni", "Juli", "Aug.", "Sept.", "Okt.", "Nov.", "Dez."],
    };

    /// <summary>
    /// Turkish. A noun after a number stays in the singular.
    /// </summary>
    public static LanguageWords Turkish { get; } = new()
    {
        Culture = "tr-TR", Thousands = ".", Percent = "%{0}",
        Nouns =
        [
            new("parça", "parça"), new("albüm", "albüm"), new("sanatçı", "sanatçı"), new("çalma listesi", "çalma listesi"), new("dosya", "dosya"),
            new("kopya", "kopya"), new("gün", "gün"), new("saat", "saat"), new("dakika", "dakika"), new("saniye", "saniye"),
        ],
        ShortUnits = ("g", "sa", "dk"), Today = "bugün", Yesterday = "dün", DaysAgo = "{0} gün önce",
        Date = "{0} {1}", DateWithYear = "{0} {1} {2}",
        Months = ["Ocak", "Şubat", "Mart", "Nisan", "Mayıs", "Haziran", "Temmuz", "Ağustos", "Eylül", "Ekim", "Kasım", "Aralık"],
        ShortMonths = ["Oca", "Şub", "Mar", "Nis", "May", "Haz", "Tem", "Ağu", "Eyl", "Eki", "Kas", "Ara"],
    };

    /// <summary>
    /// Polish: 2 to 4 take one plural, also in 22 to 24 and so on, and the rest the other one, 21 too.
    /// </summary>
    public static LanguageWords Polish { get; } = new()
    {
        Culture = "pl-PL", Thousands = "\u00a0", Percent = "{0}%",
        Plural = count => count % 10 is >= 2 and <= 4 && count % 100 is not (>= 12 and <= 14),
        Nouns =
        [
            Three("utwór", "utwory", "utworów"), Three("album", "albumy", "albumów"), Three("wykonawca", "wykonawcy", "wykonawców"),
            Three("playlista", "playlisty", "playlist"), Three("plik", "pliki", "plików"), Three("kopia", "kopie", "kopii"), Three("dzień", "dni", "dni"),
            Three("godzina", "godziny", "godzin"), Three("minuta", "minuty", "minut"), Three("sekunda", "sekundy", "sekund"),
        ],
        TimeGenitive = [Three("godziny", "godzin", "godzin"), Three("minuty", "minut", "minut"), Three("sekundy", "sekund", "sekund")],
        ShortUnits = ("d", "godz.", "min"), Today = "dzisiaj", Yesterday = "wczoraj", DaysAgo = "{0} dni temu",
        Date = "{0} {1}", DateWithYear = "{0} {1} {2}",
        Months = ["styczeń", "luty", "marzec", "kwiecień", "maj", "czerwiec", "lipiec", "sierpień", "wrzesień", "październik", "listopad", "grudzień"],
        MonthsGenitive = ["stycznia", "lutego", "marca", "kwietnia", "maja", "czerwca", "lipca", "sierpnia", "września", "października", "listopada", "grudnia"],
        ShortMonths = ["sty", "lut", "mar", "kwi", "maj", "cze", "lip", "sie", "wrz", "paź", "lis", "gru"],
    };

    private static PluralForms Three(string one, string few, string many) => new(one, many, few, many);
}
