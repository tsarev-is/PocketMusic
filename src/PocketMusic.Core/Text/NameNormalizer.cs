using System.Text;

namespace PocketMusic.Core.Text;

/// <summary>
/// Normal form of names for matching (album assembly, search): NFKC, lower case, «ё» -> «е», one dash, one kind of quotes,
/// single spaces.
/// </summary>
public static class NameNormalizer
{
    /// <summary>
    /// Normalises a name.
    /// </summary>
    /// <param name="value">
    /// The name as written in the tags.
    /// </param>
    /// <returns>
    /// The normal form; empty for <see langword="null"/> or blank input.
    /// </returns>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var text = value.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var raw in text)
        {
            if (char.IsWhiteSpace(raw) || char.IsControl(raw))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(Map(raw));
        }

        return builder.ToString();
    }

    private static char Map(char c)
    {
        return c switch
        {
            'ё' => 'е',
            '‐' or '‑' or '‒' or '–' or '—' or '―' or '⁃' or '−' or '﹘' or '﹣' or '－' => '-',
            '«' or '»' or '„' or '“' or '”' or '‟' or '″' or '〝' or '〞' or '＂' => '"',
            '‘' or '’' or '‚' or '‛' or '′' or '`' or '´' => '\'',
            _ => c,
        };
    }
}
