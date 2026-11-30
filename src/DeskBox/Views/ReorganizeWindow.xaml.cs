using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace DeskBox.Views;

/// <summary>
/// 「重新整理」窗口：从悬浮球右键进来，一屏处理待归类。
///
/// 为什么单独开窗而不是再放一段进设置页：用户三次反馈「找不到入口」，设置页
/// 已经长到第四屏；待归类这件事是要动手的，不是调参数，给它一个自己的窗口。
///
/// 三条铁律（2026-11-30 用户反馈「建议的目录差得很多」后改的）：
///   1. 没有建议就**不许预选目录**。以前 SelectedIndex 兜底为 0，分类表第一项
///      恰好是「01 数学教学/01 教案与课件」，58 条无建议的行看起来像全被建议
///      去了教案课件——那不是建议，是默认值。
///   2. 没有建议的行不能直接点「移动到这里」，必须真的选过目录才可点。
///   3. 同一个文件夹/批次合成一组，选一次整组归位；逐条点 66 次没人受得了。
/// </summary>
public sealed partial class ReorganizeWindow : Window
{
    private const string NoSuggestion = "无建议：这个名字没有可识别的话题，请自己选一个目录";

    private readonly List<(string Id, string Dir)> _categories = new();
    private readonly List<(string Name, string SuggestId, bool Confident)> _rows = new();
    private bool _busy;

    private sealed class PendingBatchInfo
    {
        public PendingBatchInfo(string key, string label, string suggestId, string suggestDir, string reason, bool isDir)
        {
            Key = key;
            Label = label;
            SuggestId = suggestId;
            SuggestDir = suggestDir;
            Reason = reason;
            IsDir = isDir;
        }

        public string Key { get; }
        public string Label { get; }
        public string SuggestId { get; }
        public string SuggestDir { get; }
        public string Reason { get; }
        public bool IsDir { get; }
        public List<string> Names { get; } = new();

        public string Preview
        {
            get
            {
                var text = new StringBuilder();
                for (int i = 0; i < Names.Count && i < 3; i++)
                {
                    if (i > 0)
                    {
                        text.Append("、");
                    }

                    text.Append(Names[i]);
                }

                if (Names.Count > 3)
                {
                    text.Append(" 等");
                }

                return text.ToString();
            }
        }
    }

    private sealed class PendingRowInfo
    {
        public PendingRowInfo(string name, string suggestId, string suggestDir, string reason, bool isDir)
        {
            Name = name;
            SuggestId = suggestId;
            SuggestDir = suggestDir;
            Reason = reason;
            IsDir = isDir;
        }

        public string Name { get; }
        public string SuggestId { get; }
        public string SuggestDir { get; }
        public string Reason { get; }
        public bool IsDir { get; }
    }

    public ReorganizeWindow()
    {
        InitializeComponent();
        Title = "重新整理";

        try
        {
            IntPtr hWnd = WindowNative.GetWindowHandle(this);
            AppWindow appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hWnd));
            appWindow.Resize(new SizeInt32(1000, 720));
            AppBranding.ApplyWindowIcon(appWindow);
        }
        catch
        {
            // 窗口尺寸/图标失败不影响功能。
        }

        _ = LoadAsync();
    }

    public void ShowWindow()
    {
        Activate();
    }

    private async Task LoadAsync()
    {
        await LoadCategoriesAsync();
        await RefreshAsync();
    }

    private async Task LoadCategoriesAsync()
    {
        if (_categories.Count > 0)
        {
            return;
        }

        JsonDocument? document = await CompanionClient.GetJsonAsync("/api/paths");
        if (document is null)
        {
            return;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                string id = Str(item, "id");
                string dir = Str(item, "dir");
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(dir))
                {
                    _categories.Add((id, dir));
                }
            }
        }
    }

    private async Task RefreshAsync()
    {
        ItemList.Children.Clear();
        _rows.Clear();

        JsonDocument? document = await CompanionClient.GetJsonAsync("/api/pending?n=300");
        if (document is null)
        {
            SummaryText.Text = "连不上管家引擎，先看看它是不是在运行。";
            return;
        }

        int total = 0;
        int withSuggestion = 0;
        var batches = new List<PendingBatchInfo>();
        var batchIndex = new Dictionary<string, PendingBatchInfo>(StringComparer.Ordinal);
        var singles = new List<PendingRowInfo>();

        using (document)
        {
            if (!document.RootElement.TryGetProperty("items", out JsonElement items)
                || items.ValueKind != JsonValueKind.Array)
            {
                SummaryText.Text = "待归类里是空的，都整理好了。";
                return;
            }

            foreach (JsonElement item in items.EnumerateArray())
            {
                total++;
                string name = Str(item, "name");
                string suggestId = Str(item, "suggest_id");
                string suggestDir = Str(item, "suggest_dir");
                string reason = Str(item, "reason");
                string batchKey = Str(item, "batch");
                string batchLabel = Str(item, "batch_label");
                bool isDir = item.TryGetProperty("is_dir", out JsonElement dirFlag)
                    && dirFlag.ValueKind == JsonValueKind.True;

                // 「有把握」= 引擎自己给出的硬结论（证据一致、或整包内部投票
                // 过七成）。这类可以直接批量搬；剩下的要用户看一眼。
                bool confident = !string.IsNullOrEmpty(suggestId)
                    && (reason.Contains("综合依据一致", StringComparison.Ordinal)
                        || reason.Contains("整套归位", StringComparison.Ordinal));

                if (!string.IsNullOrEmpty(suggestId))
                {
                    withSuggestion++;
                }

                _rows.Add((name, suggestId, confident));

                if (!string.IsNullOrEmpty(batchKey))
                {
                    if (!batchIndex.TryGetValue(batchKey, out PendingBatchInfo? group))
                    {
                        group = new PendingBatchInfo(
                            batchKey,
                            string.IsNullOrEmpty(batchLabel) ? "这一组" : batchLabel,
                            suggestId,
                            suggestDir,
                            reason,
                            isDir);
                        batchIndex[batchKey] = group;
                        batches.Add(group);
                    }

                    group.Names.Add(name);
                    continue;
                }

                singles.Add(new PendingRowInfo(name, suggestId, suggestDir, reason, isDir));
            }
        }

        // 大批在前：一次点击能清掉的那批先出现。
        batches.Sort((a, b) => b.Names.Count.CompareTo(a.Names.Count));

        int groups = 0;
        foreach (PendingBatchInfo batch in batches)
        {
            if (batch.Names.Count < 2)
            {
                // 只有一项的「批」不值得一个表头，退回普通行。
                singles.Add(new PendingRowInfo(batch.Names[0], batch.SuggestId, batch.SuggestDir, batch.Reason, batch.IsDir));
                continue;
            }

            ItemList.Children.Add(BuildGroupRow(batch));
            groups++;
        }

        foreach (PendingRowInfo row in singles)
        {
            ItemList.Children.Add(BuildRow(row.Name, row.SuggestId, row.SuggestDir, row.Reason, row.IsDir));
            groups++;
        }

        SummaryText.Text = total == 0
            ? "待归类里是空的，都整理好了。"
            : "待归类 " + total + " 项，按文件夹/批次合并后 " + groups + " 组；其中 "
              + withSuggestion + " 项有建议。没建议的请自己选目录，选一次整组归位。";

        AcceptAllButton.IsEnabled = withSuggestion > 0;
        SafeOnlyButton.IsEnabled = _rows.Exists(r => r.Confident);
    }

    /// <summary>整组一行：整包文件夹、同一天的照片、同一个文件夹里的零散项。</summary>
    private UIElement BuildGroupRow(PendingBatchInfo group)
    {
        var card = new Border
        {
            Background = ResourceBrush("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = ResourceBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10)
        };

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(new TextBlock
        {
            Text = group.Label + " · " + group.Names.Count + " 项",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        left.Children.Add(new TextBlock
        {
            Text = group.SuggestDir.Length == 0
                ? NoSuggestion
                : "建议：" + group.SuggestDir,
            FontSize = 11,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        });
        left.Children.Add(new TextBlock
        {
            Text = "包含：" + group.Preview,
            FontSize = 10,
            Opacity = 0.55,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2
        });

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        ComboBox picker = BuildCategoryCombo(group.SuggestId);
        Grid.SetColumn(picker, 1);
        grid.Children.Add(picker);

        var move = new Button { Content = "整组归位", FontSize = 12, IsEnabled = picker.SelectedIndex > 0 };
        picker.SelectionChanged += (_, _) => move.IsEnabled = picker.SelectedIndex > 0;
        move.Click += async (_, _) =>
        {
            string? targetId = SelectedCategoryId(picker);
            if (targetId is null)
            {
                return;
            }

            await ApplyBatchAsync(group.Key, targetId, group.Names.Count);
        };
        Grid.SetColumn(move, 2);
        grid.Children.Add(move);

        card.Child = grid;
        return card;
    }

    private UIElement BuildRow(string name, string suggestId, string suggestDir, string reason, bool isDir)
    {
        var card = new Border
        {
            Background = ResourceBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ResourceBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10)
        };

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(new TextBlock
        {
            Text = (isDir ? "📁 " : string.Empty) + name,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        left.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(suggestDir) ? NoSuggestion : "建议：" + suggestDir,
            FontSize = 11,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrEmpty(reason))
        {
            left.Children.Add(new TextBlock
            {
                Text = reason,
                FontSize = 10,
                Opacity = 0.5,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2
            });
        }

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        ComboBox picker = BuildCategoryCombo(suggestId);
        Grid.SetColumn(picker, 1);
        grid.Children.Add(picker);

        // 没选目录就不能搬：没建议的行以前会带着「第一条分类」被点走，
        // 这就是用户看到「文档被整理到毫不相关目录」的直接原因。
        var move = new Button { Content = "移动到这里", FontSize = 12, IsEnabled = picker.SelectedIndex > 0 };
        picker.SelectionChanged += (_, _) => move.IsEnabled = picker.SelectedIndex > 0;
        move.Click += async (_, _) =>
        {
            string? targetId = SelectedCategoryId(picker);
            if (targetId is null)
            {
                return;
            }

            await ApplyAsync(new List<string> { name }, targetId);
        };
        Grid.SetColumn(move, 2);
        grid.Children.Add(move);

        card.Child = grid;
        return card;
    }

    /// <summary>目录下拉。第 0 项是「请选择」，有建议时才预选到对应目录。</summary>
    private ComboBox BuildCategoryCombo(string suggestId)
    {
        var picker = new ComboBox { MinWidth = 230, FontSize = 12 };
        picker.Items.Add("— 请选择目录 —");
        foreach ((string _, string dir) in _categories)
        {
            picker.Items.Add(dir);
        }

        int index = 0;
        if (!string.IsNullOrEmpty(suggestId))
        {
            int found = _categories.FindIndex(c => c.Id == suggestId);
            if (found >= 0)
            {
                index = found + 1;
            }
        }

        picker.SelectedIndex = index;
        return picker;
    }

    private string? SelectedCategoryId(ComboBox picker)
    {
        int selected = picker.SelectedIndex - 1;
        return selected >= 0 && selected < _categories.Count ? _categories[selected].Id : null;
    }

    private async void AcceptAllButton_Click(object sender, RoutedEventArgs e)
    {
        var names = new List<string>();
        foreach ((string name, string suggestId, bool _) in _rows)
        {
            if (!string.IsNullOrEmpty(suggestId))
            {
                names.Add(name);
            }
        }

        await ApplyBySuggestionAsync(names);
    }

    private async void SafeOnlyButton_Click(object sender, RoutedEventArgs e)
    {
        var names = new List<string>();
        foreach ((string name, string suggestId, bool confident) in _rows)
        {
            if (confident && !string.IsNullOrEmpty(suggestId))
            {
                names.Add(name);
            }
        }

        await ApplyBySuggestionAsync(names);
    }

    /// <summary>整组按一个目录归位：批次键交给引擎，由它取同一批的名字。</summary>
    private async Task ApplyBatchAsync(string batch, string pathId, int count)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        BusyRing.IsActive = true;
        ResultText.Text = "正在整理这一组的 " + count + " 项…";
        try
        {
            (bool ok, string message) = await CompanionClient.PostJsonAsync(
                "/api/pending/apply",
                PendingBatchJson(batch, pathId));
            ResultText.Text = ok ? "这一组已归位。" : message;
        }
        finally
        {
            _busy = false;
            BusyRing.IsActive = false;
        }

        await RefreshAsync();
    }

    /// <summary>
    /// 按引擎的建议批量搬。逐条调用而不是一条大请求：每条的目标目录来自它
    /// 自己的建议，混在一起会让引擎重新判一遍，等于把建议丢了。
    /// </summary>
    private async Task ApplyBySuggestionAsync(List<string> names)
    {
        if (_busy || names.Count == 0)
        {
            return;
        }

        _busy = true;
        BusyRing.IsActive = true;
        ResultText.Text = "正在整理 " + names.Count + " 项…";

        int moved = 0;
        int failed = 0;
        try
        {
            foreach ((string name, string suggestId, bool _) in _rows)
            {
                if (!names.Contains(name) || string.IsNullOrEmpty(suggestId))
                {
                    continue;
                }

                (bool ok, string _) = await CompanionClient.PostJsonAsync(
                    "/api/pending/apply",
                    PendingJson(new List<string> { name }, suggestId));
                if (ok)
                {
                    moved++;
                }
                else
                {
                    failed++;
                }
            }
        }
        finally
        {
            _busy = false;
            BusyRing.IsActive = false;
        }

        ResultText.Text = "搬了 " + moved + " 项" + (failed > 0 ? "，" + failed + " 项没搬动（可能被程序占用）" : string.Empty);
        await RefreshAsync();
    }

    private async Task ApplyAsync(List<string> names, string pathId)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        BusyRing.IsActive = true;
        try
        {
            (bool ok, string message) = await CompanionClient.PostJsonAsync(
                "/api/pending/apply",
                PendingJson(names, pathId));
            ResultText.Text = ok ? "已归位，这条选择也记成了规则。" : message;
        }
        finally
        {
            _busy = false;
            BusyRing.IsActive = false;
        }

        await RefreshAsync();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private static string PendingJson(List<string> names, string pathId)
    {
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("names");
            foreach (string name in names)
            {
                writer.WriteStringValue(name);
            }

            writer.WriteEndArray();
            writer.WriteString("path_id", pathId);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string PendingBatchJson(string batch, string pathId)
    {
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("batch", batch);
            writer.WriteString("path_id", pathId);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static Brush ResourceBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Colors.Transparent);

    private static string Str(JsonElement row, string name) =>
        row.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
}
