using System.Globalization;

namespace PocketMusic.Desktop.Shell;

/// <summary>
/// The size of the window between two starts.
/// </summary>
/// <param name="Width">
/// The width of the window that is not maximized.
/// </param>
/// <param name="Height">
/// Its height.
/// </param>
/// <param name="Maximized">
/// Whether it was maximized.
/// </param>
internal sealed record WindowPlace(double Width, double Height, bool Maximized)
{
    /// <summary>
    /// Reads the saved form.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// The size, or <c>null</c> when the text is not one.
    /// </returns>
    public static WindowPlace? Read(string? text)
    {
        var parts = text?.Split(' ') ?? [];
        return parts.Length == 3 && double.TryParse(parts[0], CultureInfo.InvariantCulture, out var width) && double.TryParse(parts[1], CultureInfo.InvariantCulture, out var height)
            && width is >= 200 and <= 20000 && height is >= 200 and <= 20000
                ? new(width, height, parts[2] == "max")
                : null;
    }

    /// <inheritdoc />
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Width:0} {Height:0} {(Maximized ? "max" : "normal")}");
}
