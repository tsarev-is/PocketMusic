using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Core.Text;

namespace PocketMusic.Stats;

internal static class StatsText
{
    internal const string Title = "Статистика";
    internal static readonly RuPlural Plays = new("прослушивание", "прослушивания", "прослушиваний");
    private static readonly RuPlural Impressions = new("показ", "показа", "показов");
    private static readonly RuPlural Percent = new("процент", "процента", "процентов");
    private static readonly string[] Buckets =
        ["малоизвестное", "ниже среднего", "средняя популярность", "выше среднего", "очень популярное", "нет данных"];

    internal static Readout Totals(ListeningReport report)
    {
        var time = TimeSpan.FromMilliseconds(report.PlayedMs);
        var plays = Plays.Count(report.Plays);
        var artists = RuPlural.Artist.Count(report.Artists);
        var duration = time.Days == 0 ? RuDuration.Total(time)
            : $"{RuNumber.Format((long)time.TotalHours)} ч {time.Minutes} мин";
        return new(duration, $"{plays} · {artists}", $"{RuDuration.Spoken(time)}, {plays}, {artists}", Summary: true);
    }

    internal static List<StatsRow> Recommendations(RecommendationReport report, TimeProvider clock)
    {
        List<StatsRow> rows = [.. report.Surfaces.Select(Metrics)];
        rows.Add(new SectionHeading("Сравнение за неделю"));
        if (report.Comparison is { } comparison)
        {
            var date = new RuRelativeDate(clock, clock.LocalTimeZone).Format(comparison.CalculatedAt);
            string Rates(bool speech) => $"Рекомендации угадали {Percentage(100 * comparison.RankingRate, speech)}"
                + Separator(speech) + $"базовая линия {Percentage(100 * comparison.BaselineRate, speech)}";
            const string explanation = "Сравниваем, как часто рекомендации и частота исполнителя предсказывают следующий дослушанный трек.";
            rows.Add(new Readout(Rates(false), $"{explanation} Расчёт: {date}", $"{Rates(true)}. {explanation} Расчёт: {date}"));
        }
        else rows.Add(Message("Нужно больше истории: минимум 4 недели"));

        rows.Add(new SectionHeading("Популярность"));
        if (report.Popularity is { } popularity)
        {
            rows.Add(Distribution("Рекомендовано", popularity.Shown));
            rows.Add(Distribution("Сохранено", popularity.Saved));
        }
        else rows.Add(Message("Внешних рекомендаций пока не было"));
        rows.Add(Message("Популярность не участвует в ранжировании."));
        return rows;
    }

    private static Readout Message(string text) => new("", text, text);

    private static Readout Metrics(SurfaceMetrics metrics)
    {
        var name = metrics.Surface switch
        {
            RecommendationSurface.MyRadio => "Моё радио",
            RecommendationSurface.SeedRadio => "Радио по треку или исполнителю",
            RecommendationSurface.Mixes => "Миксы",
            RecommendationSurface.OnRepeat => "На повторе",
            RecommendationSurface.FavoritesMix => "Любимое, микс",
            RecommendationSurface.ForgottenFavorites => "Забытое любимое",
            RecommendationSurface.WeeklyMood => "Настроение недели",
            RecommendationSurface.RightNow => "Сейчас подходит",
            RecommendationSurface.DiscoverWeekly => "Открытия недели",
            RecommendationSurface.ReleaseRadar => "Радар релизов",
            RecommendationSurface.Autoplay => "Автопродолжение",
            RecommendationSurface.SmartShuffle => "Умный шаффл",
            _ => throw new ArgumentOutOfRangeException(nameof(metrics)),
        };
        string Values(bool speech)
        {
            if (metrics.Impressions == 0) return "Нет показов";
            var values = new List<string>
            {
                Impressions.Count(metrics.Impressions),
                $"ранние скипы {Percentage(metrics.EarlySkipPercent, speech)}",
                $"дослушано {Percentage(metrics.CompletionPercent, speech)}",
                $"сохранено {PerHundred(metrics.Saves)} на 100",
                $"отклонено {PerHundred(metrics.Rejections)} на 100",
                $"новых исполнителей {RuNumber.Format(metrics.NewArtists)}",
            };
            if (metrics.LowSample) values.Add("мало данных, выводы рано");
            return string.Join(Separator(speech), values);
        }
        string PerHundred(long count) => RuNumber.Format(Math.Round(metrics.PerHundred(count), 1, MidpointRounding.AwayFromZero));
        return new(name, Values(false), $"{name}: {Values(true)}");
    }

    private static Readout Distribution(string title, IReadOnlyList<long> counts)
    {
        var total = counts.Sum();
        string Values(bool speech) => string.Join(Separator(speech), Buckets.Select((label, index) =>
            $"{label} {Percentage(total == 0 ? 0 : counts[index] * 100m / total, speech)}"));
        return new(title, Values(false), $"{title}: {Values(true)}");
    }

    private static string Percentage(decimal rate, bool speech)
    {
        var rounded = (long)Math.Round(rate, MidpointRounding.AwayFromZero);
        return speech ? Percent.Count(rounded) : RuNumber.Format(rounded) + "\u00a0%";
    }

    private static string Separator(bool speech) => speech ? ", " : " · ";
}
