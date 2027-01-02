using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Stats;

internal static class StatsText
{
    internal static string Title => Strings.Stats_Title;
    internal static PluralForms Plays => Loc.Plural("Stats.Plays");
    private static PluralForms Impressions => Loc.Plural("Stats.Impressions");
    private static PluralForms Percent => Loc.Plural("Stats.Percent");
    private static string[] Buckets =>
    [
        Strings.Stats_BucketObscure, Strings.Stats_BucketBelowAverage, Strings.Stats_BucketAverage,
        Strings.Stats_BucketAboveAverage, Strings.Stats_BucketVeryPopular, Strings.Stats_BucketNoData,
    ];

    internal static Readout Totals(ListeningReport report)
    {
        var time = TimeSpan.FromMilliseconds(report.PlayedMs);
        var plays = Plays.Count(report.Plays);
        var artists = Nouns.Artist.Count(report.Artists);
        var duration = time.Days == 0 ? TextFormat.TotalTime(time)
            : Loc.Format(Strings.Stats_HoursMinutes, TextFormat.Number((long)time.TotalHours), time.Minutes);
        return new(duration, $"{plays} · {artists}", $"{TextFormat.SpokenTime(time)}, {plays}, {artists}", Summary: true);
    }

    internal static List<StatsRow> Recommendations(RecommendationReport report, TimeProvider clock)
    {
        List<StatsRow> rows = [.. report.Surfaces.Select(Metrics)];
        rows.Add(new SectionHeading(Strings.Stats_WeeklyComparison));
        if (report.Comparison is { } comparison)
        {
            var date = new RelativeDate(clock, clock.LocalTimeZone).Format(comparison.CalculatedAt);
            string Rates(bool speech) => Loc.Format(Strings.Stats_RecommendationsGuessed, Percentage(100 * comparison.RankingRate, speech))
                + Separator(speech) + Loc.Format(Strings.Stats_Baseline, Percentage(100 * comparison.BaselineRate, speech));
            var explanation = $"{Strings.Stats_ComparisonExplanation} {Loc.Format(Strings.Stats_CalculatedAt, date)}";
            rows.Add(new Readout(Rates(false), explanation, $"{Rates(true)}. {explanation}"));
        }
        else rows.Add(Message(Strings.Stats_NeedMoreHistory));

        rows.Add(new SectionHeading(Strings.Stats_Popularity));
        if (report.Popularity is { } popularity)
        {
            rows.Add(Distribution(Strings.Stats_Recommended, popularity.Shown));
            rows.Add(Distribution(Strings.Stats_Saved, popularity.Saved));
        }
        else rows.Add(Message(Strings.Stats_NoExternalRecommendations));
        rows.Add(Message(Strings.Stats_PopularityNotRanked));
        return rows;
    }

    private static Readout Message(string text) => new("", text, text);

    private static Readout Metrics(SurfaceMetrics metrics)
    {
        var name = metrics.Surface switch
        {
            RecommendationSurface.MyRadio => Strings.Stats_SurfaceMyRadio,
            RecommendationSurface.SeedRadio => Strings.Stats_SurfaceSeedRadio,
            RecommendationSurface.Mixes => Strings.Stats_SurfaceMixes,
            RecommendationSurface.OnRepeat => Strings.Stats_SurfaceOnRepeat,
            RecommendationSurface.FavoritesMix => Strings.Stats_SurfaceFavoritesMix,
            RecommendationSurface.ForgottenFavorites => Strings.Stats_SurfaceForgottenFavorites,
            RecommendationSurface.WeeklyMood => Strings.Stats_SurfaceWeeklyMood,
            RecommendationSurface.RightNow => Strings.Stats_SurfaceRightNow,
            RecommendationSurface.DiscoverWeekly => Strings.Stats_SurfaceDiscoverWeekly,
            RecommendationSurface.ReleaseRadar => Strings.Stats_SurfaceReleaseRadar,
            RecommendationSurface.Autoplay => Strings.Stats_SurfaceAutoplay,
            RecommendationSurface.SmartShuffle => Strings.Stats_SurfaceSmartShuffle,
            _ => throw new ArgumentOutOfRangeException(nameof(metrics)),
        };
        string Values(bool speech)
        {
            if (metrics.Impressions == 0) return Strings.Stats_NoImpressions;
            var values = new List<string>
            {
                Impressions.Count(metrics.Impressions),
                Loc.Format(Strings.Stats_EarlySkips, Percentage(metrics.EarlySkipPercent, speech)),
                Loc.Format(Strings.Stats_Completed, Percentage(metrics.CompletionPercent, speech)),
                Loc.Format(Strings.Stats_SavedPerHundred, PerHundred(metrics.Saves)),
                Loc.Format(Strings.Stats_RejectedPerHundred, PerHundred(metrics.Rejections)),
                Loc.Format(Strings.Stats_NewArtists, TextFormat.Number(metrics.NewArtists)),
            };
            if (metrics.LowSample) values.Add(Strings.Stats_LowSample);
            return string.Join(Separator(speech), values);
        }
        string PerHundred(long count) => TextFormat.Number(Math.Round(metrics.PerHundred(count), 1, MidpointRounding.AwayFromZero));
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
        var rounded = (int)Math.Round(rate, MidpointRounding.AwayFromZero);

        // Turkish says the word before the number, and its voice reads the sign so.
        return speech && Percent.One != "%" ? Percent.Count(rounded) : TextFormat.Percent(rounded);
    }

    private static string Separator(bool speech) => speech ? ", " : " · ";
}
