using System;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeskBox.Views;

/// <summary>
/// "#AARRGGBB" / "#RRGGBB" → Brush。
///
/// 模型层（DeskBox.Models）不许出现 WinUI 类型，所以颜色在那边只存字符串，
/// 到界面这一层再转。解析失败给中灰，不抛 —— 一个配色不该让整窗白屏。
/// </summary>
public sealed partial class HexBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Fallback = new(Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF2));

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text))
        {
            return Fallback;
        }

        string hex = text.Trim().TrimStart('#');
        if (hex.Length == 6)
        {
            hex = "FF" + hex;
        }

        if (hex.Length != 8)
        {
            return Fallback;
        }

        if (!byte.TryParse(hex.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out byte a) ||
            !byte.TryParse(hex.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, null, out byte r) ||
            !byte.TryParse(hex.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, null, out byte g) ||
            !byte.TryParse(hex.AsSpan(6, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return Fallback;
        }

        return new SolidColorBrush(Color.FromArgb(a, r, g, b));
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
