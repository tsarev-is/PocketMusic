using System.Text.Json;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Resources;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Recommendations.Editions;

internal sealed record MixSubtitle(string? Style, string[] Artists)
{
    internal string Save() => "mix:" + JsonSerializer.Serialize(this, RecommendationJson.Default.MixSubtitle);

    internal static string? Display(string? saved)
    {
        if (saved is null)
            return null;
        if (saved.StartsWith("mix:{", StringComparison.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize(saved.AsSpan(4), RecommendationJson.Default.MixSubtitle) is { } mix)
                    return mix.Format();
            }
            catch (JsonException)
            {
                return saved;
            }
        }

        // Older editions stored the final conjunction in the language that generated the mix.
        var separator = saved.IndexOf(" · ", StringComparison.Ordinal);
        var artists = separator < 0 ? saved : saved[(separator + 3)..];
        var english = artists.LastIndexOf(" and ", StringComparison.Ordinal);
        // The Russian conjunction of editions saved before 0.7.0: data to recognise, not interface text (hence the escape).
        var russian = artists.LastIndexOf(" \u0438 ", StringComparison.Ordinal);
        var end = Math.Max(english, russian);
        return end < 0 ? saved : saved[..(saved.Length - artists.Length)]
            + CoreText.Format(CoreStrings.Editions_ArtistsAnd, artists[..end], artists[(end + (end == english ? 5 : 3))..]);
    }

    internal static MixSubtitle? Recover(string saved, string[] artists)
    {
        if (artists.Length == 0)
            return null;

        var prefix = string.Join(", ", artists[..^1]);
        foreach (var language in new[] { UiLanguage.English, UiLanguage.Russian })
        {
            var culture = UiLanguage.Culture(language);
            var format = CoreStrings.ResourceManager.GetString("Editions.ArtistsAnd", culture)!;
            var list = artists.Length == 1 ? artists[0] : string.Format(culture, format, prefix, artists[^1]);
            if (saved == list)
                return new MixSubtitle(null, artists);
            if (saved.EndsWith(" · " + list, StringComparison.Ordinal))
                return new MixSubtitle(saved[..^(list.Length + 3)], artists);
        }
        return null;
    }

    private string Format()
    {
        var list = Artists.Length < 2 ? Artists.FirstOrDefault() ?? ""
            : CoreText.Format(CoreStrings.Editions_ArtistsAnd, string.Join(", ", Artists[..^1]), Artists[^1]);
        return string.Join(" · ", new[] { Style, list }.Where(part => !string.IsNullOrEmpty(part)));
    }
}
