namespace PocketMusic.Core.Text;

/// <summary>
/// Formats a byte count using Russian decimal storage units.
/// </summary>
public static class RuSize
{
    private static readonly string[] Units = ["Б", "КБ", "МБ", "ГБ"];

    /// <summary>
    /// Formats a nonnegative byte count using powers of one thousand.
    /// </summary>
    public static string Format(long bytes) => Format(bytes, preciseGigabytes: false);

    public static string Format(long bytes, bool preciseGigabytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        decimal value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < Units.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        value = Math.Round(value, value < 10 || (preciseGigabytes && unit == 3) ? 1 : 0, MidpointRounding.AwayFromZero);
        if (value == 1000 && unit < Units.Length - 1) { unit++; value = 1; }
        return $"{RuNumber.Format(value)} {Units[unit]}";
    }
}
