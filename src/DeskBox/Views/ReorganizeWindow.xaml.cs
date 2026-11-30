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
/// 四条铁律（2026-11-30 用户反馈「建议的目录差得很多」后改的）：
///   1. 没有建议就**不许预选目录**。以前 SelectedIndex 兜底为 0，分类表第一项
///      恰好是「01 数学教学/01 教案与课件」，58 条无建议的行看起来像全被建议
///      去了教案课件——那不是建议，是默认值。
///   2. 没有建议的行不能直接点「移动到这里」，必须真的选过目录才可点。
///   3. 同一个文件夹/批次合成一组，选一次整组归位；逐条点 66 次没人受得了。
///   4. 「库里已有同名目录」的子树整棵并回，不拆成文件逐条问。
/// </summary>
public sealed partial class ReorganizeWindow : Window
{
    private const string NoSuggestion = "无建议：这个名字没有可识别的话题，请自己选一个目录";

    private readonly List<(string Id, string Dir)> _categories = new();
    private readonly List<(string Name, string SuggestId, bool Confident)> _rows = new();
    private bool _busy;

    private sealed class SuggestionInfo
    {
        public SuggestionInfo(string id, string dir, double score, string why)
        {
            Id = id;
            Dir = dir;
            Score = score;
            Why = why;
        }

        public string Id { get; }
        public string Dir { get; }
        public double Score { get; }
        public string Why { get; }
    }

    /// <summary>目录下拉 + 与显示项一一对应的目录 ID（含「请选择」占位）。</summary>
    private sealed class CategoryPicker
    {
        public ComboBox Box { get; } = new() { MinWidth = 250, FontSize = 12 };
        public List<string?> Ids { get; } = new();

        public string? SelectedId =>
            Box.SelectedIndex >= 0 && Box.SelectedIndex < Ids.Count ? Ids[Box.SelectedIndex] : null;
    }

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
        public PendingRowInfo(string name, string suggestId, string suggestDir, string reason, bool isDir, List<SuggestionInfo> candidates)
        {
            Name = name;
            SuggestId = suggestId;
            SuggestDir = suggestDir;
            Reason = reason;
            IsDir = isDir;
            Candidates = candidates;
        }

        public string Name { get; }
        public string SuggestId { get; }
        public string SuggestDir { get; }
        public string Reason { get; }
        public bool IsDir { get; }
        public List<SuggestionInfo> Candidates { get; }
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
        int merges = 0;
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
                string mergeInto = Str(item, "merge_into");
                int mergeFiles = Int(item, "merge_files");
                bool isDir = item.TryGetProperty("is_dir", out JsonElement dirFlag)
                    && dirFlag.ValueKind == JsonValueKind.True;

                var candidates = new List<SuggestionInfo>();
                if (item.TryGetProperty("candidates", out JsonElement cands) && cands.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement cand in cands.EnumerateArray())
                    {
                        string cid = Str(cand, "path_id");
                        string cdir = Str(cand, "dir");
                        if (cid.Length > 0 && cdir.Length > 0)
                        {
                            candidates.Add(new SuggestionInfo(cid, cdir, Double(cand, "score"), Str(cand, "why")));
                        }
                    }
                }

                if (mergeInto.Length > 0)
                {
                    ItemList.Children.Add(BuildMergeRow(name, mergeInto, mergeFiles, reason));
                    merges++;
                    continue;
                }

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

                singles.Add(new PendingRowInfo(name, suggestId, suggestDir, reason, isDir, candidates));
            }
        }

        // 大批在前：一次点击能清掉的那批先出现。
        batches.Sort((a, b) => b.Names.Count.CompareTo(a.Names.Count));

        int groups = merges;
        foreach (PendingBatchInfo batch in batches)
        {
            if (batch.Names.Count < 2)
            {
                // 只有一项的「批」不值得一个表头，退回普通行。
                singles.Add(new PendingRowInfo(batch.Names[0], batch.SuggestId, batch.SuggestDir, batch.Reason, batch.IsDir, new List<SuggestionInfo>()));
                continue;
            }

            ItemList.Children.Add(BuildGroupRow(batch));
            groups++;
        }

        foreach (PendingRowInfo row in singles)
        {
            ItemList.Children.Add(BuildRow(row.Name, row.SuggestId, row.SuggestDir, row.Reason, row.IsDir, row.Candidates));
            groups++;
        }

        string summary = total == 0
            ? "待归类里是空的，都整理好了。"
            : "待归类 " + total + " 项，合并后 " + groups + " 个动作；其中 " + withSuggestion + " 项有建议。";
        if (merges > 0)
        {
            summary += "另有 " + merges + " 棵子树可以整棵并回库里的同名目录。";
        }

        SummaryText.Text = summary;

        AcceptAllButton.IsEnabled = withSuggestion > 0;
        SafeOnlyButton.IsEnabled = _rows.Exists(r => r.Confident);
    }

    /// <summary>整棵并回：库里已有同名顶层目录，按原相对路径塞回去，不再逐条问。</summary>
    private UIElement BuildMergeRow(string name, string mergeInto, int files, string reason)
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

        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(new TextBlock
        {
            Text = "📁 " + name + "（整棵子树）",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        left.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(reason) ? "库里已有同名目录，整棵并回" : reason,
            FontSize = 11,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap
        });
        left.Children.Add(new TextBlock
        {
            Text = "按原相对路径并进「" + mergeInto + "」，同名文件走冲突规则，台账可撤销。",
            FontSize = 10,
            Opacity = 0.55,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2
        });

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var merge = new Button
        {
            Content = files > 0 ? "整棵并回（" + files + " 个文件）" : "整棵并回",
            FontSize = 12
        };
        merge.Click += async (_, _) => await ApplyMergeAsync(name);
        Grid.SetColumn(merge, 1);
        grid.Children.Add(merge);

        card.Child = grid;
        return card;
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

        CategoryPicker picker = BuildCategoryCombo(group.SuggestId, null);
        Grid.SetColumn(picker.Box, 1);
        grid.Children.Add(picker.Box);

        var move = new Button { Content = "整组归位", FontSize = 12, IsEnabled = picker.SelectedId is not null };
        picker.Box.SelectionChanged += (_, _) => move.IsEnabled = picker.SelectedId is not null;
        move.Click += async (_, _) =>
        {
            string? targetId = picker.SelectedId;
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

    private UIElement BuildRow(string name, string suggestId, string suggestDir, string reason, bool isDir, List<SuggestionInfo> candidates)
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

        CategoryPicker picker = BuildCategoryCombo(suggestId, candidates);
        Grid.SetColumn(picker.Box, 1);
        grid.Children.Add(picker.Box);

        // 没选目录就不能搬：没建议的行以前会带着「第一条分类」被点走，
        // 这就是用户看到「文档被整理到毫不相关目录」的直接原因。
        var move = new Button { Content = "移动到这里", FontSize = 12, IsEnabled = picker.SelectedId is not null };
        picker.Box.SelectionChanged += (_, _) => move.IsEnabled = picker.SelectedId is not null;
        move.Click += async (_, _) =>
        {
            string? targetId = picker.SelectedId;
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

    /// <summary>
    /// 目录下拉。结构：占位 → 前三个候选（★，带分数）→ 全部分类。
    /// 有建议时必须选中它；没有建议时停在占位，按钮保持禁用。
    /// </summary>
    private CategoryPicker BuildCategoryCombo(string suggestId, List<SuggestionInfo>? candidates)
    {
        var picker = new CategoryPicker();
        picker.Box.Items.Add("— 请选择目录 —");
        picker.Ids.Add(null);

        var used = new HashSet<string>(StringComparer.Ordinal);
        if (candidates is not null)
        {
            foreach (SuggestionInfo cand in candidates)
            {
                if (used.Count >= 3 || !used.Add(cand.Id))
                {
                    continue;
                }

                string label = cand.Score > 0
                    ? "★ " + cand.Dir + "（" + cand.Score.ToString("0.00") + "）"
                    : "★ " + cand.Dir;
                picker.Box.Items.Add(label);
                picker.Ids.Add(cand.Id);
            }
        }

        if (!string.IsNullOrEmpty(suggestId) && !used.Contains(suggestId))
        {
            int found = _categories.FindIndex(c => c.Id == suggestId);
            picker.Box.Items.Add("★ " + (found >= 0 ? _categories[found].Dir : suggestId));
            picker.Ids.Add(suggestId);
        }

        picker.Box.Items.Add("— 全部分类 —");
        picker.Ids.Add(null);

        foreach ((string id, string dir) in _categories)
        {
            picker.Box.Items.Add(dir);
            picker.Ids.Add(id);
        }

        int index = 0;
        if (!string.IsNullOrEmpty(suggestId))
        {
            int found = picker.Ids.FindIndex(id => id == suggestId);
            if (found >= 0)
            {
                index = found;
            }
        }

        picker.Box.SelectedIndex = index;
        return picker;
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

    /// <summary>整棵并回：交给引擎按原相对路径合并，绝不逐文件搬。</summary>
    private async Task ApplyMergeAsync(string name)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        BusyRing.IsActive = true;
        ResultText.Text = "正在把「" + name + "」整棵并回去…";
        try
        {
            (bool ok, string message) = await CompanionClient.PostJsonAsync(
                "/api/pending/merge",
                PendingMergeJson(name));
            ResultText.Text = ok ? "已整棵并回，可在台账里撤销。" : message;
        }
        finally
        {
            _busy = false;
            BusyRing.IsActive = false;
        }

        await RefreshAsync();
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

    private static string PendingMergeJson(string name)
    {
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("target", name);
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

    private static int Int(JsonElement row, string name) =>
        row.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)
            ? v
            : 0;

    private static double Double(JsonElement row, string name) =>
        row.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)
            ? v
            : 0;
}
