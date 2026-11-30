using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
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
/// 每行一个文件或整包文件夹，右边是目录下拉（默认就是引擎的建议）。点「移动
/// 到这里」后引擎会把这一次的选择学成规则，下次同族的文件自动归位。
/// </summary>
public sealed partial class ReorganizeWindow : Window
{
    private readonly List<(string Id, string Dir)> _categories = new();
    private readonly List<(string Name, string SuggestId, bool Confident)> _rows = new();
    private bool _busy;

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
                ItemList.Children.Add(BuildRow(name, suggestId, suggestDir, reason, isDir));
            }
        }

        SummaryText.Text = total == 0
            ? "待归类里是空的，都整理好了。"
            : "待归类 " + total + " 项，其中 " + withSuggestion + " 项有建议。"
              + "选好目录点「移动到这里」，下次同类的文件会自动归位。";

        AcceptAllButton.IsEnabled = withSuggestion > 0;
        SafeOnlyButton.IsEnabled = _rows.Exists(r => r.Confident);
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
            Text = string.IsNullOrEmpty(suggestDir) ? "没把握，请帮它选一个目录" : "建议：" + suggestDir,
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

        var picker = new ComboBox { MinWidth = 210, FontSize = 12 };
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
                index = found;
            }
        }

        if (picker.Items.Count > 0)
        {
            picker.SelectedIndex = index;
        }

        Grid.SetColumn(picker, 1);
        grid.Children.Add(picker);

        var move = new Button { Content = "移动到这里", FontSize = 12 };
        move.Click += async (_, _) =>
        {
            int selected = picker.SelectedIndex;
            if (selected < 0 || selected >= _categories.Count)
            {
                return;
            }

            await ApplyAsync(new List<string> { name }, _categories[selected].Id);
        };
        Grid.SetColumn(move, 2);
        grid.Children.Add(move);

        card.Child = grid;
        return card;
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

    private static Brush ResourceBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Colors.Transparent);

    private static string Str(JsonElement row, string name) =>
        row.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
}
