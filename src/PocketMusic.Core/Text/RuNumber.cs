using System.Globalization;

namespace PocketMusic.Core.Text;

/// <summary>
/// Formats numbers using Russian decimal punctuation and nonbreaking digit groups.
/// </summary>
public static class RuNumber
{
    private static readonly NumberFormatInfo FormatInfo = new()
    {
        NumberGroupSeparator = "\u00A0",
        NumberDecimalSeparator = ","
    };

    /// <summary>
    /// Formats the amount with a decimal comma and nonbreaking thousands separators.
    /// </summary>
    public static string Format(decimal number) => number.ToString("#,0.############################", FormatInfo);
}
