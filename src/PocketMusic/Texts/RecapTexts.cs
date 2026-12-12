using System.Globalization;
using PocketMusic.Core.Recommendations.Recaps;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Stats;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Итоги».
/// </summary>
internal static class RecapTexts
{
    internal static string Shelf => Strings.Recaps_Shelf;

    internal static string SectionHint => Strings.Recaps_SectionHint;

    internal static string Back => Strings.Recaps_Back;

    internal static string Next => Strings.Recaps_Next;

    internal static string BackName => Strings.Recaps_BackName;

    internal static string NextName => Strings.Recaps_NextName;

    internal static string Share => Strings.Recaps_Share;

    internal static string ShareHint => Strings.Recaps_ShareHint;

    internal static string ShareFailed => Strings.Recaps_ShareFailed;

    internal static string Playlist => Strings.Recaps_Playlist;

    internal static string Delayed => Strings.Recaps_Delayed;

    internal static string Few => Strings.Recaps_FewPlays;

    internal static string Minutes => Strings.Recaps_Minutes;

    internal static string Days => Strings.Recaps_Days;

    internal static string Streak => Strings.Recaps_Streak;

    internal static string Artists => Strings.Recaps_Artists;

    internal static string Albums => Strings.Recaps_Albums;

    internal static string Tracks => Strings.Recaps_Tracks;

    internal static string NewArtists => Strings.Recaps_NewArtists;

    internal static string NewArtistsOfYear => Strings.Recaps_NewArtistsOfYear;

    internal static string BestDay => Strings.Recaps_BestDay;

    internal static string Genres => Strings.Recaps_Genres;

    internal static string Months => Strings.Recaps_Months;

    internal static string Gone => Strings.Recaps_Gone;

    internal static string Failed => Strings.Recaps_Failed;

    internal static string EmptyTitle => Strings.Recaps_EmptyTitle;

    internal static string EmptyText => Strings.Recaps_EmptyText;

    private static PluralForms Plays => Loc.Plural("Stats.Plays");

    /// <summary>
    /// The name of a recap among others: a month of long ago has its year.
    /// </summary>
    internal static string Title(RecapPeriod period, DateOnly today) => RecapNames.Title(period) +
        (period.Kind == RecapKind.Month && period.End < today.AddMonths(-11) ? " " + period.Start.Year.ToString(CultureInfo.InvariantCulture) : string.Empty);

    internal static string? Through(RecapPeriod period) =>
        period.Kind == RecapKind.Year && period.End < new DateOnly(period.Start.Year, 12, 31)
            ? Loc.Format(Strings.Recaps_Through, TextFormat.Current.Date(period.End.ToDateTime(TimeOnly.MinValue), withYear: false))
            : null;

    /// <summary>
    /// «1 240 минут · 87 прослушиваний».
    /// </summary>
    internal static string Totals(RecapSummary recap) => MinutesOf(recap.PlayedMs) + " · " + Plays.Count(recap.Plays);

    /// <summary>
    /// «Показать ещё: 23».
    /// </summary>
    internal static string ShowMore(int count) => Loc.Format(Strings.Recaps_ShowMore, TextFormat.Number(count));

    /// <summary>
    /// «Карточка 2 из 10».
    /// </summary>
    internal static string Position(int index, int count) => Loc.Format(Strings.Recaps_Position, index + 1, count);

    /// <summary>
    /// The reason of a track in the playlist.
    /// </summary>
    internal static string Top(string? plays) => long.TryParse(plays, CultureInfo.InvariantCulture, out var count) ? Loc.Format(Strings.Recaps_Top, Plays.Count(count)) : Strings.Recaps_TopOfYours;

    /// <summary>
    /// The cards of a recap in their order. A card without anything to tell is left out.
    /// </summary>
    internal static IReadOnlyList<RecapCard> Cards(Recap recap)
    {
        var data = recap.Data;
        var year = recap.Period.Kind == RecapKind.Year;
        if (data.Few && !year)
        {
            return [Number(Few, data.PlayedMs / TimeSpan.MillisecondsPerMinute, Nouns.Minute, null)];
        }

        var cards = new List<RecapCard>
        {
            Number(Minutes, data.PlayedMs / TimeSpan.MillisecondsPerMinute, Nouns.Minute, Plays.Count(data.Plays) + (year ? string.Empty : ", " + Loc.Format(Strings.Recaps_WithMusic, Nouns.Day.Count(data.Days)))),
        };
        if (year)
        {
            cards.Add(Number(Days, data.Days, Nouns.Day, null));
            if (data.Streak > 0)
            {
                cards.Add(Number(Streak, data.Streak, Nouns.Day, data.Streak == 1 ? null : Strings.Recaps_WithMusicInARow));
            }
        }

        Rows(Artists, Ranked(recap.Artists, RecapRowKind.Artist, item => Plays.Count(item.Plays) + (year ? " · " + MinutesOf(item.PlayedMs) : string.Empty)));
        Rows(Albums, Ranked(recap.Albums, RecapRowKind.Album, item => WithArtist(item)));
        Rows(Tracks, Ranked(recap.Tracks.Take(RecapBuilder.TopSize), RecapRowKind.Track, item => WithArtist(item)));
        if (recap.NewArtists.Count > 0)
        {
            cards.Add(Number(year ? NewArtistsOfYear : NewArtists, recap.NewArtists.Count, Nouns.Artist, null) with
            {
                Rows = recap.NewArtists.Select(a => new RecapRow(RecapRowKind.Artist, null, a.Name, null, a.Id)).ToArray(),
                Shown = RecapBuilder.TopSize,
            });
        }

        if (year)
        {
            if (data.BestDay is { } best && data.BestDayMs > 0)
            {
                cards.Add(new RecapCard(BestDay, TextFormat.Current.Date(best.ToDateTime(TimeOnly.MinValue), withYear: false), null, MinutesOf(data.BestDayMs), []));
            }

            Rows(Genres, data.Genres.Select((g, i) => new RecapRow(RecapRowKind.Plain, i + 1, g.Genre, MinutesOf(g.PlayedMs))));
            var most = data.Months.DefaultIfEmpty(0).Max();
            if (most > 0)
            {
                cards.Add(new RecapCard(Months, null, null, null, data.Months.Take(recap.Period.End.Month)
                    .Select((time, i) => new RecapRow(RecapRowKind.Plain, null, MonthName(i + 1), MinutesOf(time), Share: (double)time / most)).ToArray()));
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

    private static RecapCard Number(string title, long number, PluralForms unit, string? note) => new(title, TextFormat.Number(number), unit.Form(number), note, []);

    private static string MonthName(int month)
    {
        var name = TextFormat.Current.MonthName(month);
        return char.ToUpper(name[0], TextFormat.Current.Culture) + name[1..];
    }

    private static string MinutesOf(long milliseconds) => Nouns.Minute.Count(milliseconds / TimeSpan.MillisecondsPerMinute);
}
