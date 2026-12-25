using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace PocketMusic.Sync;

/// <summary>
/// Reads and makes QR codes.
/// </summary>
public static class QrCodes
{
    /// <summary>
    /// The squares of a code, <see langword="true"/> for a dark one.
    /// </summary>
    /// <param name="text">
    /// The text.
    /// </param>
    /// <returns>
    /// The rows of the code, without the empty border.
    /// </returns>
    public static bool[][] Make(string text)
    {
        var matrix = Encoder.encode(text, ErrorCorrectionLevel.M).Matrix;
        return [.. Enumerable.Range(0, matrix.Height).Select(y => Enumerable.Range(0, matrix.Width).Select(x => matrix[x, y] == 1).ToArray())];
    }

    /// <summary>
    /// Looks for a code in a picture.
    /// </summary>
    /// <param name="light">
    /// The brightness of the pixels, row after row.
    /// </param>
    /// <param name="stride">
    /// The length of a row in bytes.
    /// </param>
    /// <param name="width">
    /// The width in pixels.
    /// </param>
    /// <param name="height">
    /// The height in pixels.
    /// </param>
    /// <returns>
    /// The text, or <see langword="null"/> when there is none.
    /// </returns>
    public static string? Read(byte[] light, int stride, int width, int height)
    {
        var picture = new PlanarYUVLuminanceSource(light, stride, height, 0, 0, width, height, false);
        return new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(picture)),
            new Dictionary<DecodeHintType, object> { [DecodeHintType.TRY_HARDER] = true })?.Text;
    }
}

/// <summary>
/// A QR code: dark on white in every theme, or the camera would not read it.
/// </summary>
public sealed class QrPicture : Control
{
    // The empty border the standard asks for, in squares.
    private const int Quiet = 4;

    private readonly bool[][] _squares;

    /// <summary>
    /// Creates the picture.
    /// </summary>
    /// <param name="text">
    /// The text of the code.
    /// </param>
    /// <param name="name">
    /// What a screen reader says.
    /// </param>
    public QrPicture(string text, string name)
    {
        _squares = QrCodes.Make(text);
        Width = Height = 300;
        AutomationProperties.SetName(this, name);
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        // Whole pixels: edges between two of them would be grey.
        var count = _squares.Length + 2 * Quiet;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var size = Math.Max(1, Math.Floor(Math.Min(Bounds.Width, Bounds.Height) * scale / count)) / scale;
        var origin = Math.Round((Bounds.Width - size * count) / 2 * scale) / scale;
        context.DrawRectangle(Brushes.White, null, new RoundedRect(new Rect(Bounds.Size), 12));
        using var edges = context.PushRenderOptions(new RenderOptions { EdgeMode = EdgeMode.Aliased });
        for (var y = 0; y < _squares.Length; y++)
        {
            for (var x = 0; x < _squares.Length; x++)
            {
                if (_squares[y][x])
                    context.FillRectangle(Brushes.Black, new Rect(origin + (x + Quiet) * size, origin + (y + Quiet) * size, size, size));
            }
        }
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(QrPicture owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
    }
}
