namespace PocketMusic.Core.Search.Text;

/// <summary>
/// Jaro–Winkler similarity for typo-tolerant name matching.
/// </summary>
public static class JaroWinkler
{
    /// <summary>
    /// Computes the similarity of two strings.
    /// </summary>
    /// <param name="a">
    /// First string.
    /// </param>
    /// <param name="b">
    /// Second string.
    /// </param>
    /// <returns>
    /// A value from 0 (nothing in common) to 1 (equal).
    /// </returns>
    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
        {
            return a.Length == b.Length ? 1 : 0;
        }

        if (a == b)
        {
            return 1;
        }

        var window = Math.Max(Math.Max(a.Length, b.Length) / 2 - 1, 0);
        Span<bool> matchedA = a.Length <= 128 ? stackalloc bool[a.Length] : new bool[a.Length];
        Span<bool> matchedB = b.Length <= 128 ? stackalloc bool[b.Length] : new bool[b.Length];
        var matches = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var start = Math.Max(0, i - window);
            var end = Math.Min(b.Length - 1, i + window);
            for (var j = start; j <= end; j++)
            {
                if (matchedB[j] || a[i] != b[j])
                {
                    continue;
                }

                matchedA[i] = true;
                matchedB[j] = true;
                matches++;
                break;
            }
        }

        if (matches == 0)
        {
            return 0;
        }

        var transpositions = 0;
        var k = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if (!matchedA[i])
            {
                continue;
            }

            while (!matchedB[k])
            {
                k++;
            }

            if (a[i] != b[k])
            {
                transpositions++;
            }

            k++;
        }

        double m = matches;
        var jaro = (m / a.Length + m / b.Length + (m - transpositions / 2.0) / m) / 3;
        var prefix = 0;
        while (prefix < Math.Min(4, Math.Min(a.Length, b.Length)) && a[prefix] == b[prefix])
        {
            prefix++;
        }

        return jaro < 0.7 ? jaro : jaro + prefix * 0.1 * (1 - jaro);
    }
}
