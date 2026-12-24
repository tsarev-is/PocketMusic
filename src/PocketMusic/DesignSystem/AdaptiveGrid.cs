namespace PocketMusic.DesignSystem;

/// <summary>
/// Calculates card columns from the viewport width and font scale.
/// </summary>
public static class AdaptiveGrid
{
    /// <summary>
    /// Returns the number of card columns for the available width in device-independent pixels.
    /// </summary>
    public static int Columns(double width, double fontScale) => fontScale >= 1.5 ? 1 :
        Math.Max(2, (int)((width - 32 + 12) / (Card(width) + 12)));

    // A wide page of a computer has room for covers one can make out.
    private static double Card(double width) => WideLayout.IsPage(width) ? 168 : 144;
}
