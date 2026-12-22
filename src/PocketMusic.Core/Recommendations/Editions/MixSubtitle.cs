using System.Text.Json;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Resources;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Recommendations.Editions;

internal sealed record MixSubtitle(string? Style, string[] Artists)
{
    /// <summary>
    /// The family of the mix (<see cref="GenreFamilies.Code"/>), named in the language of the moment when no style of it is known.
    /// </summary>
    public string? Family { get; init; }

    internal string Save() => "mix:" + JsonSerializer.Serialize(this, RecommendationJson.Default.MixSubtitle);

    private static bool IsSaved(string saved) => saved.StartsWith("mix:{", StringComparison.Ordinal);

    /// <summary>
    /// Reads what <see cref="Save"/> wrote.
    /// </summary>
    /// <param name="saved">
    /// The subtitle of a mix.
    /// </param>
    /// <returns>
    /// The subtitle, or <see langword="null"/> for one of an older edition and for a damaged one.
    /// </returns>
    internal static MixSubtitle? Read(string? saved)
    {
        if (saved is null || !IsSaved(saved))
            return null;
        try
        {
            return JsonSerializer.Deserialize(saved.AsSpan(4), RecommendationJson.Default.MixSubtitle);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? Display(string? saved)
    {
        if (saved is null)
            return null;
        if (IsSaved(saved))
            return Read(saved)?.Format() ?? saved;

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

    private static string? Named(GenreFamily? family) => family switch
    {
        GenreFamily.HipHop => CoreStrings.Editions_Family_HipHop,
        GenreFamily.Electronic => CoreStrings.Editions_Family_Electronic,
        GenreFamily.Rock => CoreStrings.Editions_Family_Rock,
        GenreFamily.Pop => CoreStrings.Editions_Family_Pop,
        GenreFamily.Classical => CoreStrings.Editions_Family_Classical,
        GenreFamily.Jazz => CoreStrings.Editions_Family_Jazz,
        GenreFamily.Folk => CoreStrings.Editions_Family_Folk,
        _ => null,
    };

    private string Format()
    {
        var list = Artists.Length < 2 ? Artists.FirstOrDefault() ?? ""
            : CoreText.Format(CoreStrings.Editions_ArtistsAnd, string.Join(", ", Artists[..^1]), Artists[^1]);
        return string.Join(" · ", new[] { Style ?? Named(GenreFamilies.Parse(Family)), list }.Where(part => !string.IsNullOrEmpty(part)));
    }
}
