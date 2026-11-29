using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI;

namespace DeskBox.Screenshot;

internal enum ScreenshotTool
{
    None,
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Text,
    Mosaic
}

/// <summary>One committed annotation. Coordinates are DIP relative to the selection's top-left.</summary>
internal sealed class AnnotationItem
{
    public ScreenshotTool Tool { get; init; }

    public List<Point> Points { get; } = new();

    public string Text { get; set; } = string.Empty;

    public string Color { get; set; } = ScreenshotPalette.DefaultColor;

    /// <summary>Stroke width in DIP (converted from the pixel value the toolbar shows).</summary>
    public double StrokeWidth { get; set; } = 2;

    public double FontSize { get; set; } = 18;

    public Rect Rect { get; set; }

    /// <summary>Block-averaged copy of the source pixels, used by the mosaic tool.</summary>
    public SoftwareBitmapSource? MosaicSource { get; set; }
}

internal static class ScreenshotPalette
{
    public const string DefaultColor = "#E5484D";

    public static readonly string[] Colors =
    [
        "#E5484D",
        "#F2994A",
        "#F2C94C",
        "#27AE60",
        "#35B6C9",
        "#2F80ED",
        "#9B51E0",
        "#1A1F24"
    ];

    public static Color Parse(string? hex)
    {
        string value = (hex ?? DefaultColor).Trim().TrimStart('#');
        try
        {
            if (value.Length == 8)
            {
                return Color.FromArgb(
                    byte.Parse(value[..2], System.Globalization.NumberStyles.HexNumber),
                    byte.Parse(value[2..4], System.Globalization.NumberStyles.HexNumber),
                    byte.Parse(value[4..6], System.Globalization.NumberStyles.HexNumber),
                    byte.Parse(value[6..8], System.Globalization.NumberStyles.HexNumber));
            }

            if (value.Length == 6)
            {
                return Color.FromArgb(
                    255,
                    byte.Parse(value[..2], System.Globalization.NumberStyles.HexNumber),
                    byte.Parse(value[2..4], System.Globalization.NumberStyles.HexNumber),
                    byte.Parse(value[4..6], System.Globalization.NumberStyles.HexNumber));
            }
        }
        catch
        {
            // fall through to the default
        }

        return Color.FromArgb(255, 0xE5, 0x48, 0x4D);
    }

    public static SolidColorBrush Brush(string? hex) => new(Parse(hex));
}

/// <summary>
/// 24×24 stroke icons, drawn as geometry instead of a glyph font so the toolbar
/// never depends on a code point that Segoe Fluent may or may not ship.
/// </summary>
internal static class ScreenshotIcons
{
    public const double Box = 24;

    public static readonly IReadOnlyDictionary<string, string> Paths = new Dictionary<string, string>
    {
        ["rect"] = "M4,6 L20,6 L20,18 L4,18 Z",
        ["ellipse"] = "M12,5.5 C16.4,5.5 20,8.4 20,12 C20,15.6 16.4,18.5 12,18.5 C7.6,18.5 4,15.6 4,12 C4,8.4 7.6,5.5 12,5.5 Z",
        ["arrow"] = "M5,19 L19,5 M19,5 L13,5 M19,5 L19,11",
        ["pen"] = "M4.5,19.5 C7.5,19.5 8.5,17.5 9.5,15.5 L16.5,6.5 L19,9 L12,18 C11,19.5 9,21 6,21 Z",
        ["text"] = "M5,6 L19,6 M12,6 L12,19 M9,19 L15,19",
        ["mosaic"] = "M4,4 L9,4 L9,9 L4,9 Z M15,4 L20,4 L20,9 L15,9 Z M9.5,9.5 L14.5,9.5 L14.5,14.5 L9.5,14.5 Z M4,15 L9,15 L9,20 L4,20 Z M15,15 L20,15 L20,20 L15,20 Z",
        ["undo"] = "M9,7 L4,12 L9,17 M4,12 L13,12 C16.3,12 19,14.7 19,18",
        ["redo"] = "M15,7 L20,12 L15,17 M20,12 L11,12 C7.7,12 5,14.7 5,18",
        ["copy"] = "M8,8 L19,8 L19,20 L8,20 Z M5,16 L5,5 L16,5",
        ["save"] = "M6,4 L16,4 L19,7 L19,20 L6,20 Z M9,4 L9,9 L15,9 L15,4 M9,20 L9,14 L15,14 L15,20",
        ["pin"] = "M9,3.5 L15,3.5 L14,9.5 L17,13 L7,13 L10,9.5 Z M12,13 L12,20.5",
        ["close"] = "M6,6 L18,18 M18,6 L6,18",
        ["check"] = "M5,12.5 L9.5,17 L19,7.5",
        ["ocr"] = "M4,8 L4,5 L7,5 M20,8 L20,5 L17,5 M4,16 L4,19 L7,19 M20,16 L20,19 L17,19 M8,9 L16,9 M12,9 L12,16 M9.5,16 L14.5,16"
    };
}
