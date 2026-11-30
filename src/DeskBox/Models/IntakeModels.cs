using System;
using System.IO;

namespace DeskBox.Models;

/// <summary>
/// 待整理队列里的一项。
///
/// 只做数据与文案，不含任何判定逻辑：落点永远来自用户点的目录，
/// 这里存的 <see cref="Suggest"/> 只是界面上一条灰色提示。
///
/// 颜色只给 hex 字符串，不给 Brush —— DeskBox.Models 带 WinUI 类型会
/// 触发 ModuleBoundaryContractTests（新模型必须落在 UI 命名空间）。
/// 界面侧由 HexBrushConverter 转成 Brush。
/// </summary>
public sealed class IntakeItem
{
    public string Id { get; set; } = string.Empty;

    /// <summary>绝对路径（桌面文件）。</summary>
    public string Path { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>file | folder</summary>
    public string Kind { get; set; } = "file";

    public long Size { get; set; }

    public string DetectedAt { get; set; } = string.Empty;

    /// <summary>pending | done | skipped</summary>
    public string State { get; set; } = "pending";

    /// <summary>规则引擎算出来的落点，只用于提示，不自动执行。</summary>
    public string Suggest { get; set; } = string.Empty;

    public string SuggestReason { get; set; } = string.Empty;

    public bool IsFolder => string.Equals(Kind, "folder", StringComparison.OrdinalIgnoreCase);

    /// <summary>方块里的那个字母：按类型给 W / X / P / 图 / Z / T / 夹。</summary>
    public string Badge
    {
        get
        {
            if (IsFolder)
            {
                return "夹";
            }

            string ext = System.IO.Path.GetExtension(Name).TrimStart('.').ToLowerInvariant();
            return ext switch
            {
                "doc" or "docx" or "wps" or "rtf" => "W",
                "xls" or "xlsx" or "et" or "csv" => "X",
                "ppt" or "pptx" or "dps" => "P",
                "pdf" => "P",
                "jpg" or "jpeg" or "png" or "gif" or "bmp" or "heic" => "图",
                "zip" or "rar" or "7z" => "Z",
                "txt" or "md" => "T",
                _ => "·",
            };
        }
    }

    /// <summary>方块底色，"#AARRGGBB"。</summary>
    public string BadgeColor => Palette(Badge).Bg;

    /// <summary>方块里的字色。</summary>
    public string BadgeForegroundColor => Palette(Badge).Fg;

    private static (string Bg, string Fg) Palette(string badge) => badge switch
    {
        "W" => (Hex(0xED, 0xF3, 0xFB), Hex(0x2C, 0x6C, 0xB0)),
        "X" => (Hex(0xEA, 0xF6, 0xEE), Hex(0x1B, 0x7A, 0x43)),
        "P" => (Hex(0xFC, 0xEB, 0xEA), Hex(0xB3, 0x26, 0x1E)),
        "图" => (Hex(0xEF, 0xEE, 0xF9), Hex(0x4B, 0x45, 0xA0)),
        "夹" => (Hex(0xFD, 0xF1, 0xE7), Hex(0xB4, 0x61, 0x1A)),
        _ => (Hex(0xF2, 0xF2, 0xF2), Hex(0x5C, 0x5C, 0x5C)),
    };

    /// <summary>「2.4 MB · DOCX」这行副标题。</summary>
    public string MetaText
    {
        get
        {
            if (IsFolder)
            {
                return string.IsNullOrEmpty(SuggestReason) ? "文件夹" : SuggestReason;
            }

            string size = FormatSize(Size);
            string ext = System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
            return string.IsNullOrEmpty(ext) ? size : $"{size} · {ext}";
        }
    }

    public bool HasSuggest => !string.IsNullOrWhiteSpace(Suggest);

    /// <summary>建议条上的文案；没有建议时这一行整块隐藏。</summary>
    public string SuggestText => HasSuggest ? $"建议放到 {Suggest}" : string.Empty;

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 KB";
        }

        double kb = bytes / 1024.0;
        return kb < 1024
            ? $"{Math.Max(1, Math.Round(kb)):0} KB"
            : $"{kb / 1024.0:0.0} MB";
    }

    private static string Hex(byte r, byte g, byte b) => $"#FF{r:X2}{g:X2}{b:X2}";
}

/// <summary>资料库里的一层子目录（/api/library/tree 的 children[]）。</summary>
public sealed class IntakeFolderNode
{
    public string Name { get; set; } = string.Empty;

    /// <summary>相对库根，正斜杠分隔。</summary>
    public string Rel { get; set; } = string.Empty;

    public bool HasChildren { get; set; }

    public int FileCount { get; set; }

    public int DirCount { get; set; }

    /// <summary>「26 个文件」/「12 个文件夹」。</summary>
    public string CountText => FileCount > 0
        ? $"{FileCount} 个文件"
        : DirCount > 0 ? $"{DirCount} 个子目录" : "空";

    public string ArrowText => HasChildren ? "›" : string.Empty;

    /// <summary>按名字给一个稳定的色相，八个大类一眼能分。</summary>
    public string IconColor => Palette(Math.Abs(StableHash(Name)) % 8).Bg;

    public string IconForegroundColor => Palette(Math.Abs(StableHash(Name)) % 8).Fg;

    private static (string Bg, string Fg) Palette(int slot) => slot switch
    {
        0 => (Hex(0xED, 0xF3, 0xFB), Hex(0x2C, 0x6C, 0xB0)),
        1 => (Hex(0xEF, 0xEE, 0xF9), Hex(0x4B, 0x45, 0xA0)),
        2 => (Hex(0xFD, 0xF1, 0xE7), Hex(0xB4, 0x61, 0x1A)),
        3 => (Hex(0xEA, 0xF4, 0xF6), Hex(0x1B, 0x6C, 0x7A)),
        4 => (Hex(0xEA, 0xF6, 0xEE), Hex(0x1B, 0x7A, 0x43)),
        5 => (Hex(0xFC, 0xEB, 0xEA), Hex(0xB3, 0x26, 0x1E)),
        6 => (Hex(0xE9, 0xEE, 0xFA), Hex(0x2B, 0x4A, 0x8C)),
        _ => (Hex(0xF2, 0xF2, 0xF2), Hex(0x5C, 0x5C, 0x5C)),
    };

    private static int StableHash(string value)
    {
        int hash = 17;
        foreach (char ch in value)
        {
            hash = unchecked(hash * 31 + ch);
        }

        return hash;
    }

    private static string Hex(byte r, byte g, byte b) => $"#FF{r:X2}{g:X2}{b:X2}";
}
