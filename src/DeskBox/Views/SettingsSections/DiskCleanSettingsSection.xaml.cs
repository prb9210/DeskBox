using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeskBox.Views.SettingsSections;

/// <summary>
/// 系统盘清理。
///
/// 分工很清楚：所有路径、保护名单、保留期都在引擎里（internal/cleaner），
/// 这个控件只做三件事——把引擎给的数字画出来、把用户勾选的「项目 ID」发回去、
/// 把风险与后果写在用户点下去之前。
/// </summary>
public sealed partial class DiskCleanSettingsSection : UserControl
{
    private static readonly string[] WeekdayNames = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    private static readonly (string Id, string Name)[] GroupOrder =
    {
        ("system", "系统与临时文件"),
        ("edge", "Edge 浏览器"),
        ("wps", "WPS 备份与缓存"),
        ("social", "社交与会议软件"),
        ("update", "Windows 更新缓存"),
        ("recycle", "回收站"),
        ("slim", "系统瘦身（只读）")
    };

    private readonly Dictionary<string, CheckBox> _checks = new();
    private readonly List<CleanItem> _items = new();
    private readonly List<CleanSlimKind> _slimKinds = new();
    private readonly DispatcherTimer _slimTimer = new();

    private bool _loadedOnce;
    private bool _busy;
    private bool _suppressScheduleWrite;
    private CleanPolicy _policy = new();

    public DiskCleanSettingsSection()
    {
        InitializeComponent();
        Loaded += DiskCleanSettingsSection_Loaded;
        Unloaded += DiskCleanSettingsSection_Unloaded;
        _slimTimer.Interval = TimeSpan.FromSeconds(1.5);
        _slimTimer.Tick += SlimTimer_Tick;
    }

    /// <summary>设置页在延迟创建这个区块时注入（目前只留一个句柄，给将来的对话框用）。</summary>
    public void Configure(nint ownerWindow)
    {
        _ = ownerWindow;
    }

    private async void DiskCleanSettingsSection_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce)
        {
            return;
        }
        _loadedOnce = true;
        BuildWeekdayCombo();
        await RefreshAsync().ConfigureAwait(true);
        await LoadScheduleAsync().ConfigureAwait(true);
        await LoadSlimKindsAsync().ConfigureAwait(true);
    }

    private void DiskCleanSettingsSection_Unloaded(object sender, RoutedEventArgs e)
    {
        _slimTimer.Stop();
    }

    // ---------------- 扫描与列表 ----------------

    private async Task RefreshAsync()
    {
        if (_busy)
        {
            return;
        }
        SetBusy(true);
        CleanScanResult result = await CleanClient.ScanAsync().ConfigureAwait(true);
        SetBusy(false);

        _items.Clear();
        _items.AddRange(result.Items);
        UpdateDiskCard(result);
        RebuildItemRows();

        if (!result.Reachable)
        {
            ShowInfo(InfoBarSeverity.Warning, "连不上清理引擎",
                "管家后台还没起来。稍等几秒再点一次「重新扫描」；一直这样请重启管家。");
        }
    }

    private void UpdateDiskCard(CleanScanResult result)
    {
        CleanDisk disk = result.Disk;
        DiskDriveText.Text = string.IsNullOrEmpty(disk.Drive) ? "系统盘" : $"系统盘 {disk.Drive}";
        DiskFreeText.Text = string.IsNullOrEmpty(disk.FreeLabel) ? "—" : disk.FreeLabel;
        DiskBar.Value = disk.UsedPercent;

        if (disk.Total <= 0)
        {
            DiskDetailText.Text = "拿不到磁盘容量（引擎可能不在运行）。";
            return;
        }

        string detail = $"已用 {disk.UsedLabel} / 共 {disk.TotalLabel}";
        if (disk.LowSpace)
        {
            detail += "　·　空间偏紧，建议清理";
            DiskFreeText.Foreground = new SolidColorBrush(Color.FromArgb(255, 0xDC, 0x26, 0x26));
        }
        else if (result.TotalBytes > 0)
        {
            detail += $"　·　可清理 {result.TotalLabel}（{result.TotalFiles} 个文件）";
        }
        DiskDetailText.Text = detail;
    }

    private void RebuildItemRows()
    {
        ItemListPanel.Children.Clear();
        _checks.Clear();

        foreach ((string groupId, string groupName) in GroupOrder)
        {
            var groupItems = new List<CleanItem>();
            foreach (CleanItem item in _items)
            {
                if (string.Equals(item.Group, groupId, StringComparison.Ordinal))
                {
                    groupItems.Add(item);
                }
            }
            if (groupItems.Count == 0)
            {
                continue;
            }

            long total = 0;
            foreach (CleanItem item in groupItems)
            {
                total += item.Bytes;
            }
            ItemListPanel.Children.Add(BuildGroupHeader(groupName, CleanClient.FormatBytes(total), groupItems.Count));

            foreach (CleanItem item in groupItems)
            {
                ItemListPanel.Children.Add(BuildRow(item));
            }
        }

        UpdateSelectionText();
    }

    private FrameworkElement BuildGroupHeader(string name, string totalLabel, int count)
    {
        var grid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock { Text = name };
        ApplyStyle(title, "SettingsSubsectionTitleTextStyle");

        var summary = new TextBlock
        {
            Text = $"{count} 项 · {totalLabel}",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        ApplyStyle(summary, "SettingDescriptionTextStyle");

        Grid.SetColumn(title, 0);
        Grid.SetColumn(summary, 1);
        grid.Children.Add(title);
        grid.Children.Add(summary);
        return grid;
    }

    private FrameworkElement BuildRow(CleanItem item)
    {
        var check = new CheckBox
        {
            IsChecked = item.Deletable && item.DefaultOn,
            IsEnabled = item.Deletable,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0)
        };
        check.Checked += (_, _) => UpdateSelectionText();
        check.Unchecked += (_, _) => UpdateSelectionText();
        if (item.Deletable)
        {
            _checks[item.ItemId] = check;
        }

        var left = new StackPanel { Spacing = 1 };
        var name = new TextBlock { Text = item.ItemName, TextWrapping = TextWrapping.Wrap };
        ApplyStyle(name, "SettingTitleTextStyle");
        left.Children.Add(name);

        if (!string.IsNullOrWhiteSpace(item.Note))
        {
            var note = new TextBlock { Text = item.Note, TextWrapping = TextWrapping.Wrap };
            ApplyStyle(note, "SettingDescriptionTextStyle");
            left.Children.Add(note);
        }

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        right.Children.Add(BuildRiskPill(item.RiskLabel, item.Risk));

        if (!string.IsNullOrWhiteSpace(item.Hint))
        {
            var hint = new TextBlock { Text = item.Hint, VerticalAlignment = VerticalAlignment.Center };
            ApplyStyle(hint, "SettingDescriptionTextStyle");
            right.Children.Add(hint);
        }

        var size = new TextBlock
        {
            Text = item.SizeLabel,
            MinWidth = 76,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyStyle(size, "SettingValueTextStyle");
        right.Children.Add(size);

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(check, 0);
        Grid.SetColumn(left, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(check);
        grid.Children.Add(left);
        grid.Children.Add(right);

        var row = new Border
        {
            Padding = new Thickness(16, 8, 16, 8),
            Child = grid
        };
        ApplyStyle(row, "SettingsGroupStyle");
        if (!item.Deletable)
        {
            row.Opacity = 0.72;
        }
        if (!string.IsNullOrWhiteSpace(item.Note))
        {
            ToolTipService.SetToolTip(row, item.Note);
        }
        return row;
    }

    /// <summary>风险胶囊：四色低饱和背景 + 同色文字，明暗主题下都能看清。</summary>
    private static Border BuildRiskPill(string label, int risk)
    {
        Color color = risk switch
        {
            1 => Color.FromArgb(255, 0x16, 0xA3, 0x4A),
            3 => Color.FromArgb(255, 0xD9, 0x77, 0x06),
            4 => Color.FromArgb(255, 0xDC, 0x26, 0x26),
            _ => Color.FromArgb(255, 0x7C, 0x3A, 0xBD)
        };
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(0x26, color.R, color.G, color.B)),
            Child = new TextBlock
            {
                Text = label,
                FontSize = 11,
                Foreground = new SolidColorBrush(color)
            }
        };
    }

    private void UpdateSelectionText()
    {
        long bytes = 0;
        int count = 0;
        foreach (CleanItem item in _items)
        {
            if (_checks.TryGetValue(item.ItemId, out CheckBox check) && check.IsChecked == true)
            {
                bytes += item.Bytes;
                count++;
            }
        }
        SelectionText.Text = count == 0
            ? "未选任何项目"
            : $"已选 {count} 项 · {CleanClient.FormatBytes(bytes)}";
        CleanButton.IsEnabled = count > 0 && !_busy;
    }

    private async void RescanButton_Click(object sender, RoutedEventArgs e)
    {
        HideInfo();
        await RefreshAsync().ConfigureAwait(true);
    }

    // ---------------- 清理 ----------------

    private async void CleanButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = new List<string>();
        foreach (CleanItem item in _items)
        {
            if (_checks.TryGetValue(item.ItemId, out CheckBox check) && check.IsChecked == true)
            {
                ids.Add(item.ItemId);
            }
        }
        if (ids.Count == 0)
        {
            return;
        }

        // 先让引擎算一遍「会删多少」，用户看到数字再确认——不猜、不拍脑袋。
        CleanApplyResult preview = await CleanClient.ApplyAsync(ids, dryRun: true).ConfigureAwait(true);
        if (!preview.Reachable)
        {
            ShowInfo(InfoBarSeverity.Error, "清理引擎没有响应", preview.Error);
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "确认清理",
            Content = $"将释放约 {preview.FreedLabel}（{preview.Files} 个文件）。\n\n" +
                      "回收站、聊天记录、个人文档不在本次范围内；有文件正在被占用时，会在重启后释放。",
            PrimaryButtonText = "开始清理",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dialog.ShowAsync().ConfigureAwait(true) != ContentDialogResult.Primary)
        {
            return;
        }

        SetBusy(true);
        CleanApplyResult result = await CleanClient.ApplyAsync(ids, dryRun: false).ConfigureAwait(true);
        SetBusy(false);

        if (!result.Reachable)
        {
            ShowInfo(InfoBarSeverity.Error, "清理失败", result.Error);
            return;
        }

        string summary = $"已释放 {result.FreedLabel}（{result.Files} 个文件）";
        if (result.PendingReboot > 0)
        {
            summary += $"；另有 {result.PendingReboot} 个文件被占用，重启后释放（{CleanClient.FormatBytes(result.PendingRebootBytes)}）";
        }
        if (result.FailureCount > 0)
        {
            summary += $"；{result.FailureCount} 项没删掉，多半是被程序占用";
        }
        ShowInfo(InfoBarSeverity.Success, summary, "建议勾选状态已刷新，可继续清理其它项目。");
        await RefreshAsync().ConfigureAwait(true);
    }

    // ---------------- 系统瘦身 ----------------

    private async Task LoadSlimKindsAsync()
    {
        _slimKinds.Clear();
        _slimKinds.AddRange(await CleanClient.GetSlimKindsAsync().ConfigureAwait(true));
        SlimPanel.Children.Clear();
        foreach (CleanSlimKind kind in _slimKinds)
        {
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var button = new Button
            {
                Content = kind.Name,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Tag = kind.Id
            };
            ApplyStyle(button, kind.Danger ? "DangerActionButtonStyle" : "ActionButtonStyle");
            button.Click += SlimButton_Click;

            var desc = new TextBlock
            {
                Text = kind.Desc,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            ApplyStyle(desc, "SettingDescriptionTextStyle");

            Grid.SetColumn(button, 0);
            Grid.SetColumn(desc, 1);
            grid.Children.Add(button);
            grid.Children.Add(desc);
            SlimPanel.Children.Add(grid);
        }
    }

    private async void SlimButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string kindId)
        {
            return;
        }

        CleanSlimKind? kind = null;
        foreach (CleanSlimKind candidate in _slimKinds)
        {
            if (string.Equals(candidate.Id, kindId, StringComparison.Ordinal))
            {
                kind = candidate;
                break;
            }
        }
        if (kind is null)
        {
            return;
        }

        if (kind.Danger && !string.IsNullOrEmpty(kind.Confirm))
        {
            var confirm = new ContentDialog
            {
                Title = kind.Name,
                Content = kind.Confirm,
                PrimaryButtonText = "确认执行",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await confirm.ShowAsync().ConfigureAwait(true) != ContentDialogResult.Primary)
            {
                return;
            }
        }

        HideInfo();
        CleanSlimStatus status = await CleanClient.StartSlimAsync(kindId).ConfigureAwait(true);
        SlimProgressPanel.Visibility = Visibility.Visible;
        SlimProgressBar.Value = 0;
        SlimStageText.Text = string.IsNullOrEmpty(status.Err) ? "已开始…" : status.Err;

        if (string.IsNullOrEmpty(status.Id))
        {
            SlimProgressPanel.Visibility = Visibility.Collapsed;
            ShowInfo(InfoBarSeverity.Error, "启动失败", status.Err);
            return;
        }
        _slimTimer.Start();
    }

    private async void SlimTimer_Tick(object? sender, object e)
    {
        CleanSlimStatus status = await CleanClient.SlimStatusAsync().ConfigureAwait(true);
        SlimProgressBar.Value = status.Progress;
        SlimStageText.Text = string.IsNullOrEmpty(status.Stage) ? "运行中…" : status.Stage;

        if (status.Running)
        {
            return;
        }
        _slimTimer.Stop();

        if (status.NeedsElevation)
        {
            ShowInfo(InfoBarSeverity.Warning, "需要管理员权限",
                "这一步要动系统组件存储：请关掉管家，右键「以管理员身份运行」后再点一次。其它清理项不受影响。");
        }
        else if (!string.IsNullOrEmpty(status.Err))
        {
            ShowInfo(InfoBarSeverity.Error, "执行失败", status.Err);
        }
        else
        {
            var detail = new System.Text.StringBuilder("已完成。");
            for (int i = Math.Max(0, status.Output.Count - 4); i < status.Output.Count; i++)
            {
                detail.Append("\n").Append(status.Output[i]);
            }
            ShowInfo(InfoBarSeverity.Success, $"{status.Name} 完成", detail.ToString());
        }
        await RefreshAsync().ConfigureAwait(true);
    }

    // ---------------- 定时清理 ----------------

    private void BuildWeekdayCombo()
    {
        ScheduleWeekdayCombo.Items.Clear();
        foreach (string name in WeekdayNames)
        {
            ScheduleWeekdayCombo.Items.Add(name);
        }
    }

    private async Task LoadScheduleAsync()
    {
        CleanSchedule schedule = await CleanClient.GetScheduleAsync().ConfigureAwait(true);
        _suppressScheduleWrite = true;
        try
        {
            _policy = schedule.Policy;
            ScheduleToggle.IsOn = _policy.Enabled;
            ScheduleWeekdayCombo.SelectedIndex = Math.Clamp(_policy.Weekday, 0, 6);
            ScheduleTimePicker.SelectedTime = new TimeSpan(_policy.Hour, _policy.Minute, 0);
            ScheduleThresholdBox.Value = _policy.MinFreeGB;
            ScheduleDetailPanel.IsHitTestVisible = _policy.Enabled;
            ScheduleDetailPanel.Opacity = _policy.Enabled ? 1 : 0.5;

            if (!schedule.Reachable)
            {
                ScheduleStateText.Text = "上次自动清理：拿不到记录（引擎未运行）";
            }
            else if (schedule.LastRun is null)
            {
                ScheduleStateText.Text = "上次自动清理：从未执行";
            }
            else
            {
                string when = schedule.LastRun.Value.ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
                ScheduleStateText.Text = string.IsNullOrEmpty(schedule.LastErr)
                    ? $"上次自动清理：{when}，释放 {CleanClient.FormatBytes(schedule.LastFreed)}"
                    : $"上次自动清理：{when}，有失败（{schedule.LastErr}）";
            }
        }
        finally
        {
            _suppressScheduleWrite = false;
        }
    }

    private async Task SaveScheduleAsync()
    {
        await CleanClient.SaveScheduleAsync(_policy).ConfigureAwait(true);
    }

    private async void ScheduleToggle_Toggled(object sender, RoutedEventArgs e)
    {
        ScheduleDetailPanel.IsHitTestVisible = ScheduleToggle.IsOn;
        ScheduleDetailPanel.Opacity = ScheduleToggle.IsOn ? 1 : 0.5;
        if (_suppressScheduleWrite)
        {
            return;
        }
        _policy.Enabled = ScheduleToggle.IsOn;
        await SaveScheduleAsync().ConfigureAwait(true);
    }

    private async void ScheduleWeekdayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressScheduleWrite || ScheduleWeekdayCombo.SelectedIndex < 0)
        {
            return;
        }
        _policy.Weekday = ScheduleWeekdayCombo.SelectedIndex;
        await SaveScheduleAsync().ConfigureAwait(true);
    }

    private async void ScheduleTimePicker_TimeChanged(object sender, TimePickerValueChangedEventArgs e)
    {
        if (_suppressScheduleWrite)
        {
            return;
        }
        _policy.Hour = e.NewTime.Hours;
        _policy.Minute = e.NewTime.Minutes;
        await SaveScheduleAsync().ConfigureAwait(true);
    }

    private async void ScheduleThresholdBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressScheduleWrite || double.IsNaN(args.NewValue))
        {
            return;
        }
        _policy.MinFreeGB = (int)args.NewValue;
        await SaveScheduleAsync().ConfigureAwait(true);
    }

    // ---------------- 小工具 ----------------

    private void ApplyStyle(FrameworkElement element, string key)
    {
        if (Resources.TryGetValue(key, out object value) && value is Style style)
        {
            element.Style = style;
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RescanButton.IsEnabled = !busy;
        CleanButton.IsEnabled = !busy && CountChecked() > 0;
    }

    private int CountChecked()
    {
        int count = 0;
        foreach (CheckBox check in _checks.Values)
        {
            if (check.IsChecked == true)
            {
                count++;
            }
        }
        return count;
    }

    private void ShowInfo(InfoBarSeverity severity, string title, string message)
    {
        CleanStatusInfo.Severity = severity;
        CleanStatusInfo.Title = title;
        CleanStatusInfo.Message = message;
        CleanStatusInfo.IsOpen = true;
    }

    private void HideInfo()
    {
        CleanStatusInfo.IsOpen = false;
    }
}
