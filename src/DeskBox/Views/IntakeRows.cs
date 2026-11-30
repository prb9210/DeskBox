using System;
using DeskBox.Models;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeskBox.Views;

/// <summary>
/// 队列里一行的「界面版本」：把模型里的 hex 颜色串转成 Brush。
///
/// 为什么不直接把 Brush 放进 DeskBox.Models：模型层一旦带 WinUI 类型就会被
/// ModuleBoundaryContractTests 拦下。也不在 DataTemplate 里用 Converter ——
/// Converter 放在 Grid.Resources 时 XAML 编译器会把窗口自身当成绑定根，
/// 生成 CS1503（Window 不是 FrameworkElement）。包装一层最省事。
/// </summary>
public sealed class IntakeFileRow
{
    public IntakeFileRow(IntakeItem item)
    {
        Item = item;
        BadgeBrush = HexToBrush(item.BadgeColor);
        BadgeForeground = HexToBrush(item.BadgeForegroundColor);
    }

    public IntakeItem Item { get; }

    public string Name => Item.Name;

    public string MetaText => Item.MetaText;

    public string Badge => Item.Badge;

    public Brush BadgeBrush { get; }

    public Brush BadgeForeground { get; }

    internal static SolidColorBrush HexToBrush(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return Fallback;
        }

        string text = hex.Trim().TrimStart('#');
        if (text.Length == 6)
        {
            text = "FF" + text;
        }

        if (text.Length != 8 ||
            !byte.TryParse(text.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out byte a) ||
            !byte.TryParse(text.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, null, out byte r) ||
            !byte.TryParse(text.AsSpan(4, 2), System.Globalization.NumberStyles.HexNumber, null, out byte g) ||
            !byte.TryParse(text.AsSpan(6, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return Fallback;
        }

        return new SolidColorBrush(Color.FromArgb(a, r, g, b));
    }

    private static readonly SolidColorBrush Fallback = new(Color.FromArgb(0xFF, 0xF2, 0xF2, 0xF2));
}

/// <summary>目录格子的界面版本。</summary>
public sealed class IntakeFolderRow
{
    public IntakeFolderRow(IntakeFolderNode node)
    {
        Node = node;
        IconBrush = IntakeFileRow.HexToBrush(node.IconColor);
        IconForeground = IntakeFileRow.HexToBrush(node.IconForegroundColor);
    }

    public IntakeFolderNode Node { get; }

    public string Name => Node.Name;

    public string Rel => Node.Rel;

    public string CountText => Node.CountText;

    public string ArrowText => Node.ArrowText;

    public Brush IconBrush { get; }

    public Brush IconForeground { get; }
}
