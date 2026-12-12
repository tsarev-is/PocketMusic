namespace PocketMusic.Core.Text;

/// <summary>
/// Splits a byte count into a rounded value and a decimal (SI) unit; the formatters name the units.
/// </summary>
internal static class SiSize
{
    /// <summary>
    /// The value and the unit index of a size: 0 bytes, 1 kilobytes, 2 megabytes, 3 gigabytes.
    /// </summary>
    /// <param name="bytes">
    /// The size in bytes, not negative.
    /// </param>
    /// <param name="preciseGigabytes">
    /// Keep one decimal for gigabytes of ten and more.
    /// </param>
    /// <param name="units">
    /// The number of units.
    /// </param>
    /// <returns>
    /// One decimal under ten, whole numbers above.
    /// </returns>
    public static (decimal Value, int Unit) Split(long bytes, bool preciseGigabytes, int units)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        decimal value = bytes;
        int unit = 0;
        while (value >= 1000 && unit < units - 1)
        {
            value /= 1000;
            unit++;
        }

        value = Math.Round(value, value < 10 || (preciseGigabytes && unit == 3) ? 1 : 0, MidpointRounding.AwayFromZero);
        if (value == 1000 && unit < units - 1)
        {
            unit++;
            value = 1;
        }

        return (value, unit);
    }
}
