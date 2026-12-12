using System.Globalization;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Text;
using PocketMusic.Stats;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Итоги».
/// </summary>
internal static class RecapTexts
{
    internal const string Shelf = "Итоги",
        SectionHint = "Месяцы и год: топы и карточки",
        Back = "Назад",
        Next = "Далее",
        BackName = "Назад, предыдущая карточка",
        NextName = "Далее, следующая карточка",
        Share = "Поделиться картинкой",
        ShareHint = "На картинке ваши прослушивания; она уйдёт туда, куда вы её отправите",
        ShareFailed = "Не удалось поделиться. Попробуйте ещё раз",
        Playlist = "Плейлист",
        Delayed = "Обновление задержалось",
        Few = "Мало прослушиваний в этом месяце",
        Minutes = "Время с музыкой",
        Days = "Дни с музыкой",
        Streak = "Самая длинная серия",
        Artists = "Исполнители",
        Albums = "Альбомы",
        Tracks = "Треки",
        NewArtists = "Впервые услышал",
        NewArtistsOfYear = "Новые исполнители года",
        BestDay = "Самый музыкальный день",
        Genres = "Главные жанры",
        Months = "Месяцы",
        Gone = "Этих итогов больше нет",
        Failed = "Не удалось открыть итоги",
        EmptyTitle = "Итогов пока нет",
        EmptyText = "Итоги месяца появляются первого числа, „Мой год“ в декабре";

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly RuPlural Plays = new("прослушивание", "прослушивания", "прослушиваний");
    private static readonly string[] MonthNames =
        ["Январь", "Февраль", "Март", "Апрель", "Май", "Июнь", "Июль", "Август", "Сентябрь", "Октябрь", "Ноябрь", "Декабрь"];

    /// <summary>
    /// The name of a recap among others: a month of long ago has its year.
    /// </summary>
    internal static string Title(RecapPeriod period, DateOnly today) => RecapNames.Title(period) +
        (period.Kind == RecapKind.Month && period.End < today.AddMonths(-11) ? " " + period.Start.Year.ToString(CultureInfo.InvariantCulture) : string.Empty);

    internal static string? Through(RecapPeriod period) =>
        period.Kind == RecapKind.Year && period.End < new DateOnly(period.Start.Year, 12, 31)
            ? "по " + period.End.ToString("d MMMM", Russian)
            : null;

    /// <summary>
    /// «1 240 минут · 87 прослушиваний».
    /// </summary>
    internal static string Totals(RecapSummary recap) => MinutesOf(recap.PlayedMs) + " · " + Plays.Count(recap.Plays);

    /// <summary>
    /// «Показать ещё: 23».
    /// </summary>
    internal static string ShowMore(int count) => "Показать ещё: " + RuNumber.Format(count);

    /// <summary>
    /// «Карточка 2 из 10».
    /// </summary>
    internal static string Position(int index, int count) => FormattableString.Invariant($"Карточка {index + 1} из {count}");

    /// <summary>
    /// The reason of a track in the playlist.
    /// </summary>
    internal static string Top(string? plays) => long.TryParse(plays, CultureInfo.InvariantCulture, out var count) ? "Топ: " + Plays.Count(count) : "Топ ваших прослушиваний";

    /// <summary>
    /// The cards of a recap in their order. A card without anything to tell is left out.
    /// </summary>
    internal static IReadOnlyList<RecapCard> Cards(Recap recap)
    {
        var data = recap.Data;
        var year = recap.Period.Kind == RecapKind.Year;
        if (data.Few && !year)
        {
            return [Number(Few, data.PlayedMs / TimeSpan.MillisecondsPerMinute, RuPlural.Minute, null)];
        }

        var cards = new List<RecapCard>
        {
            Number(Minutes, data.PlayedMs / TimeSpan.MillisecondsPerMinute, RuPlural.Minute, Plays.Count(data.Plays) + (year ? string.Empty : ", " + RuPlural.Day.Count(data.Days) + " с музыкой")),
        };
        if (year)
        {
            cards.Add(Number(Days, data.Days, RuPlural.Day, null));
            if (data.Streak > 0)
            {
                cards.Add(Number(Streak, data.Streak, RuPlural.Day, data.Streak == 1 ? null : "с музыкой подряд"));
            }
        }

        Rows(Artists, Ranked(recap.Artists, RecapRowKind.Artist, item => Plays.Count(item.Plays) + (year ? " · " + MinutesOf(item.PlayedMs) : string.Empty)));
        Rows(Albums, Ranked(recap.Albums, RecapRowKind.Album, item => WithArtist(item)));
        Rows(Tracks, Ranked(recap.Tracks.Take(RecapBuilder.TopSize), RecapRowKind.Track, item => WithArtist(item)));
        if (recap.NewArtists.Count > 0)
        {
            cards.Add(Number(year ? NewArtistsOfYear : NewArtists, recap.NewArtists.Count, RuPlural.Artist, null) with
            {
                Rows = recap.NewArtists.Select(a => new RecapRow(RecapRowKind.Artist, null, a.Name, null, a.Id)).ToArray(),
                Shown = RecapBuilder.TopSize,
            });
        }

        if (year)
        {
            if (data.BestDay is { } best && data.BestDayMs > 0)
            {
                cards.Add(new RecapCard(BestDay, best.ToString("d MMMM", Russian), null, MinutesOf(data.BestDayMs), []));
            }

            Rows(Genres, data.Genres.Select((g, i) => new RecapRow(RecapRowKind.Plain, i + 1, g.Genre, MinutesOf(g.PlayedMs))));
            var most = data.Months.DefaultIfEmpty(0).Max();
            if (most > 0)
            {
                cards.Add(new RecapCard(Months, null, null, null, data.Months.Take(recap.Period.End.Month)
                    .Select((time, i) => new RecapRow(RecapRowKind.Plain, null, MonthNames[i], MinutesOf(time), Share: (double)time / most)).ToArray()));
            }
        }

        return cards;

        void Rows(string title, IEnumerable<RecapRow> rows)
        {
            if (rows.ToArray() is { Length: > 0 } made)
            {
                cards.Add(new RecapCard(title, null, null, null, made));
            }
        }
    }

    private static IEnumerable<RecapRow> Ranked(IEnumerable<RecapItem> items, RecapRowKind kind, Func<RecapItem, string> detail) =>
        items.Select((item, i) => new RecapRow(kind, i + 1, item.Name, detail(item), item.Id));

    private static string WithArtist(RecapItem item) => (string.IsNullOrWhiteSpace(item.Artist) ? string.Empty : item.Artist + " · ") + Plays.Count(item.Plays);

    private static RecapCard Number(string title, long number, RuPlural unit, string? note) => new(title, RuNumber.Format(number), unit.Form(number), note, []);

    private static string MinutesOf(long milliseconds) => RuPlural.Minute.Count(milliseconds / TimeSpan.MillisecondsPerMinute);
}
