using System.Globalization;
using PocketMusic.Core.Recommendations.Control;

namespace PocketMusic.Core.Recommendations.Ranking;

/// <summary>
/// Tells the language of a track: by the release when MusicBrainz knows its language, otherwise by the script of the names.
/// </summary>
internal static class LanguageOf
{
    // Letters of the Ukrainian, Belarusian, Serbian and Macedonian alphabets that Russian does not have.
    private const string NotRussian = "іїєґўјљњћђџѓќѕ";

    // Languages that are not written in Latin letters, ISO 639-3. A romanised release of one of them does not become «на латинице».
    private static readonly HashSet<string> NotLatin = new(StringComparer.OrdinalIgnoreCase)
    {
        "ukr", "bel", "bul", "mkd", "kaz", "kir", "tat", "bak", "tgk", "mon", "chv", "oss", "abk", "jpn", "zho", "cmn", "yue", "lzh", "kor", "ell", "grc",
        "heb", "yid", "ara", "fas", "pes", "urd", "pus", "ckb", "hin", "ben", "pan", "guj", "mar", "nep", "san", "tam", "tel", "kan", "mal", "sin", "tha", "lao",
        "mya", "khm", "bod", "hye", "kat", "amh", "tir", "uig",
    };

    /// <summary>
    /// The language MusicBrainz gives for a release: it knows «Группа крови» also when the tags are transliterated.
    /// </summary>
    /// <param name="language">
    /// ISO 639-3, or <see langword="null"/>.
    /// </param>
    /// <param name="script">
    /// ISO 15924, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The language, or <see langword="null"/> when the release says nothing certain: several languages, or no words at all.
    /// </returns>
    internal static TrackLanguage? Release(string? language, string? script) => language?.ToLowerInvariant() switch
    {
        null or "" or "mul" or "zxx" or "und" or "qaa" => null,
        "rus" => TrackLanguage.Russian,
        var code when NotLatin.Contains(code) => TrackLanguage.Other,

        "srp" => script == "Cyrl" ? TrackLanguage.Other : TrackLanguage.Latin,

        // Another language in other letters than Latin ones: the names decide.
        _ => script is null or "Latn" ? TrackLanguage.Latin : null,
    };

    /// <summary>
    /// The language of a title together with the names of its artists.
    /// </summary>
    /// <param name="names">
    /// The title and the artists.
    /// </param>
    /// <returns>
    /// The language; <see cref="TrackLanguage.Unknown"/> without letters.
    /// </returns>
    internal static TrackLanguage Names(params IEnumerable<string> names)
    {
        bool cyrillic = false, latin = false, other = false;
        foreach (var c in names.SelectMany(n => n))
        {
            if (!char.IsLetter(c))
            {
                continue;
            }

            if (c is >= 'Ѐ' and <= 'ԯ')
            {
                cyrillic = true;
                other |= NotRussian.Contains(char.ToLower(c, CultureInfo.InvariantCulture));
            }
            else if (c is <= 'ɏ' or >= 'Ḁ' and <= 'ỿ')
            {
                latin = true;
            }
            else
            {
                other = true;
            }
        }

        return other ? TrackLanguage.Other : cyrillic ? TrackLanguage.Russian : latin ? TrackLanguage.Latin : TrackLanguage.Unknown;
    }
}
