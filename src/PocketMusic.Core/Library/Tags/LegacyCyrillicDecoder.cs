using System.Text;

namespace PocketMusic.Core.Library.Tags;

/// <summary>
/// Recovers Cyrillic text that old taggers wrote as cp1251 bytes into single-byte tag fields (ID3v1, ID3v2 frames in
/// ISO-8859-1), which a Latin-1 reader shows as «Êèíî» instead of «Кино». The file is never changed; only the indexed text is.
/// </summary>
public static class LegacyCyrillicDecoder
{
    private static readonly Encoding Cp1251;

    static LegacyCyrillicDecoder()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp1251 = Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    /// <summary>
    /// Whether a field read as Latin-1 is cp1251 mojibake: at least half of its letters are in U+00C0-U+00FF, and decoding
    /// its bytes as cp1251 turns every such letter into Cyrillic without undefined characters.
    /// «Café del Mar» and «Motörhead» (one high letter among many) are not.
    /// </summary>
    /// <param name="value">
    /// The field as the tag reader decoded it (ISO-8859-1).
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the field should be decoded as cp1251.
    /// </returns>
    public static bool LooksLikeMojibake(string value)
    {
        var letters = 0;
        var high = 0;
        foreach (var c in value)
        {
            if (c > 'ÿ')
            {
                return false;
            }

            if (char.IsLetter(c))
            {
                letters++;
                if (c >= 'À')
                {
                    high++;
                }
            }
        }

        if (high == 0 || high * 2 < letters)
        {
            return false;
        }

        if (TryDecode(value) is not { } decoded)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] >= 'À' && value[i] <= 'ÿ' && char.IsLetter(value[i]) && !IsCyrillic(decoded[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Decodes a Latin-1 field as cp1251: «Êèíî» -> «Кино».
    /// </summary>
    /// <param name="value">
    /// The field as the tag reader decoded it.
    /// </param>
    /// <returns>
    /// The decoded text, or <see langword="null"/> when the field holds characters outside Latin-1 or bytes undefined in cp1251.
    /// </returns>
    public static string? TryDecode(string value)
    {
        foreach (var c in value)
        {
            if (c > 'ÿ')
            {
                return null;
            }
        }

        try
        {
            // 0x98 is undefined in cp1251; .NET passes it through as U+0098 instead of failing.
            var decoded = Cp1251.GetString(Encoding.Latin1.GetBytes(value));
            return decoded.Contains('\u0098') ? null : decoded;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Applies the rule to the single-byte fields of one file: if any field is mojibake, the other single-byte fields
    /// with high characters are decoded the same way when they read like cp1251 too (short fields like «Ё», or a run of
    /// two or more high letters as in «Êèíî feat. X»); a field that reads like genuine Latin-1 (single accented letters
    /// inside Latin words: «Café del Mar», «Motörhead») is kept. Otherwise nothing changes.
    /// </summary>
    /// <param name="fields">
    /// Single-byte fields of the file, as the tag reader decoded them.
    /// </param>
    /// <returns>
    /// The fields to store, keyed as given.
    /// </returns>
    public static IReadOnlyDictionary<TKey, string> DecodeFile<TKey>(IReadOnlyDictionary<TKey, string> fields)
        where TKey : notnull
    {
        if (!fields.Values.Any(LooksLikeMojibake))
        {
            return fields;
        }

        var result = new Dictionary<TKey, string>();
        foreach (var (key, value) in fields)
        {
            result[key] = value.Any(c => c >= '\u0080') && (LooksLikeMojibake(value) || ReadsAsCp1251(value)) && TryDecode(value) is { } decoded
                ? decoded
                : value;
        }

        return result;
    }

    private static bool ReadsAsCp1251(string value)
    {
        if (!value.Any(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z'))
        {
            return true;
        }

        for (var i = 1; i < value.Length; i++)
        {
            if (IsHighLetter(value[i - 1]) && IsHighLetter(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHighLetter(char c)
    {
        return c is >= 'À' and <= 'ÿ' && char.IsLetter(c);
    }

    private static bool IsCyrillic(char c)
    {
        return c is >= 'Ѐ' and <= 'ӿ';
    }
}
