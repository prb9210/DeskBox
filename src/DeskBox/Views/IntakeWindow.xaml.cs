using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using DeskBox.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace DeskBox.Views;

/// <summary>
/// 待整理区。
///
/// 这一版只做「点选下钻」：点格子进下一层，回车归档，自动跳到下一份并回顶层。
/// 拖拽下钻（悬停半秒进入）按方案排在 1.11.1，接口与数据都在，界面单独加。
///
/// 界面里所有落点都来自用户点的目录；引擎那套规则只在 SuggestText 里露一行字，
/// 按 Tab 才采纳 —— 不再有任何自动搬运的路径。
/// </summary>
public sealed partial class IntakeWindow : Window
{
    private const int DesiredWidth = 1180;
    private const int DesiredHeight = 760;

    private readonly IntakeQueue _queue;
    private readonly ObservableCollection<IntakeFileRow> _items = new();
    private readonly ObservableCollection<IntakeFolderRow> _folders = new();
    private readonly AppWindow _appWindow;

    private string _currentRel = string.Empty;
    private string _lastBatch = string.Empty;
    private bool _busy;

    public IntakeWindow(IntakeQueue queue)
    {
        _queue = queue;
        InitializeComponent();

        WindowsCompatibilityService.ApplySafeBackdrop(this);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        AppBranding.ApplyWindowIcon(_appWindow);
        _appWindow.Resize(new SizeInt32(DesiredWidth, DesiredHeight));

        FileList.ItemsSource = _items;
        FolderGrid.ItemsSource = _folders;
        Closed += OnClosed;
        Activated += OnActivated;

        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        await _queue.LoadAsync();
        _queue.DropMissing();
        RefreshQueue();
        await LoadLayerAsync(string.Empty);
        RefreshChrome();
    }

    /// <summary>桌面监听收了新文件时由 App 调用：只刷列表，不打断用户当前在哪一层。</summary>
    public void NotifyQueueChanged()
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            await _queue.LoadAsync();
            RefreshQueue();
            RefreshChrome();
        });
    }

    private async void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            return;
        }

        // 窗口在后台时桌面可能又多了文件：重新读一次队列，别让用户看到旧列表。
        await _queue.LoadAsync();
        _queue.DropMissing();
        RefreshQueue();
        RefreshChrome();
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        await _queue.SaveAsync();
        App.IntakeWindowClosed(this);
    }

    // ---------------- 队列 ----------------

    private void RefreshQueue()
    {
        IntakeFileRow? selected = FileList.SelectedItem as IntakeFileRow;
        string keepId = selected?.Item.Id ?? string.Empty;

        List<IntakeItem> pending = _queue.Pending.ToList();
        _items.Clear();
        foreach (IntakeItem item in pending)
        {
            _items.Add(new IntakeFileRow(item));
        }

        int done = _queue.All.Count(i => !string.Equals(i.State, "pending", StringComparison.Ordinal));
        QueueHeaderText.Text = $"待整理 · {_items.Count}";
        DoneCountText.Text = done > 0 ? $"已完成 {done} 项" : "还没有整理过的记录";
        ProgressText.Text = $"{done} / {done + _items.Count}";

        if (_items.Count == 0)
        {
            ProgressSubText.Text = "桌面已经清爽了";
            FileList.SelectedIndex = -1;
            return;
        }

        int index = _items.ToList().FindIndex(i => i.Item.Id == keepId);
        FileList.SelectedIndex = index >= 0 ? index : 0;
        ProgressSubText.Text = $"还剩 {_items.Count} 份等你安置";
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshChrome();
    }

    private void MoveSelection(int delta)
    {
        if (_items.Count == 0)
        {
            return;
        }

        int next = Math.Clamp(FileList.SelectedIndex + delta, 0, _items.Count - 1);
        FileList.SelectedIndex = next;
        FileList.ScrollIntoView(_items[next]);
    }

    // ---------------- 目录 ----------------

    private async Task LoadLayerAsync(string rel)
    {
        _busy = true;
        RefreshChrome();

        (bool ok, string message, IReadOnlyList<IntakeFolderNode> children) =
            await CompanionClient.GetLibraryTreeAsync(rel);

        _busy = false;
        if (!ok)
        {
            LayerMessageText.Text = string.IsNullOrEmpty(message) ? "读不到资料库目录" : message;
            RefreshChrome();
            return;
        }

        _currentRel = rel ?? string.Empty;
        _folders.Clear();
        foreach (IntakeFolderNode node in children)
        {
            _folders.Add(new IntakeFolderRow(node));
        }

        RebuildBreadcrumb();
        LeafBanner.Visibility = _folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LayerMessageText.Text = _folders.Count == 0
            ? string.Empty
            : $"这一层有 {_folders.Count} 个目录，点一个进去；也可以直接按 Enter 放这里。";
        RefreshChrome();
    }

    private void RebuildBreadcrumb()
    {
        BreadcrumbPanel.Children.Clear();
        string[] parts = _currentRel.Split('/', StringSplitOptions.RemoveEmptyEntries);

        AddCrumb("资料库", string.Empty, parts.Length == 0);
        string acc = string.Empty;
        for (int i = 0; i < parts.Length; i++)
        {
            acc = acc.Length == 0 ? parts[i] : acc + "/" + parts[i];
            AddCrumb(parts[i], acc, i == parts.Length - 1);
        }
    }

    private void AddCrumb(string text, string rel, bool isLast)
    {
        if (BreadcrumbPanel.Children.Count > 0)
        {
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = "›",
                FontSize = 12,
                Opacity = 0.45,
                Margin = new Thickness(2, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        if (isLast)
        {
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
            return;
        }

        var button = new Button
        {
            Content = text,
            FontSize = 12.5,
            Padding = new Thickness(6, 2, 6, 2),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        button.Click += async (_, _) => await LoadLayerAsync(rel);
        BreadcrumbPanel.Children.Add(button);
    }

    private async void FolderGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_busy || e.ClickedItem is not IntakeFolderRow row)
        {
            return;
        }

        await LoadLayerAsync(row.Rel);
    }

    private async Task GoUpAsync()
    {
        if (string.IsNullOrEmpty(_currentRel))
        {
            return;
        }

        int cut = _currentRel.LastIndexOf('/');
        await LoadLayerAsync(cut > 0 ? _currentRel[..cut] : string.Empty);
    }

    // ---------------- 动作 ----------------

    private async Task ArchiveCurrentAsync()
    {
        if (_busy)
        {
            return;
        }

        if (FileList.SelectedItem is not IntakeFileRow row)
        {
            TargetText.Text = "左边已经没有待整理的文件了";
            return;
        }

        IntakeItem item = row.Item;

        if (string.IsNullOrEmpty(_currentRel))
        {
            TargetText.Text = "先点一个目录进去，再归档（不能直接放在资料库根上）";
            return;
        }

        string destLabel = _currentRel.Replace("/", " / ");
        _busy = true;
        RefreshChrome();

        (bool ok, int moved, string batch, IReadOnlyList<string> failed, string message) =
            await CompanionClient.PlaceIntakeAsync(new[] { item.Path }, _currentRel);

        _busy = false;

        if (!ok || moved == 0)
        {
            string reason = failed.Count > 0
                ? failed[0]
                : string.IsNullOrWhiteSpace(message) ? "没搬成，看看文件是不是被别的程序占着" : message;
            TargetText.Text = reason;
            RefreshChrome();
            return;
        }

        _lastBatch = batch;
        _queue.MarkState(item.Id, "done");
        await _queue.SaveAsync();
        RefreshQueue();

        // 用户拍板：点选模式归档后回到顶层，下一份通常换大类。
        await LoadLayerAsync(string.Empty);
        TargetText.Text = $"已放到 {destLabel}";
        UndoButton.IsEnabled = !string.IsNullOrEmpty(_lastBatch);
        RefreshChrome();
    }

    private async Task SkipCurrentAsync()
    {
        if (FileList.SelectedItem is not IntakeFileRow row)
        {
            return;
        }

        _queue.MarkState(row.Item.Id, "skipped");
        await _queue.SaveAsync();
        RefreshQueue();
        TargetText.Text = "已跳过，文件留在桌面";
    }

    private async Task UndoLastAsync()
    {
        if (string.IsNullOrEmpty(_lastBatch))
        {
            return;
        }

        (bool ok, string message) = await CompanionClient.PostAsync("/api/undo");
        TargetText.Text = ok
            ? "已撤销上一批，文件退回原处（重新打开窗口会重新入队）"
            : string.IsNullOrWhiteSpace(message) ? "撤销失败" : message;

        if (ok)
        {
            _lastBatch = string.Empty;
            UndoButton.IsEnabled = false;
        }
    }

    private void RefreshChrome()
    {
        bool hasItem = FileList.SelectedItem is IntakeFileRow;
        bool hasDest = !string.IsNullOrEmpty(_currentRel);

        PlaceButton.IsEnabled = !_busy && hasItem && hasDest;
        SkipButton.IsEnabled = !_busy && hasItem;
        PlaceButton.Content = hasDest ? "就放这里 · Enter" : "就放这里";

        if (_busy)
        {
            return;
        }

        string where = hasDest ? _currentRel.Replace("/", " / ") : "资料库（先点一层目录）";
        TargetText.Text = hasItem ? $"将移动到：{where}" : "左边没有待整理的文件了";
    }

    // ---------------- 输入 ----------------

    private async void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Enter:
                e.Handled = true;
                await ArchiveCurrentAsync();
                break;
            case Windows.System.VirtualKey.Escape:
                e.Handled = true;
                Close();
                break;
            case Windows.System.VirtualKey.Up:
                e.Handled = true;
                MoveSelection(-1);
                break;
            case Windows.System.VirtualKey.Down:
                e.Handled = true;
                MoveSelection(1);
                break;
            case Windows.System.VirtualKey.Left:
            case Windows.System.VirtualKey.Back:
                e.Handled = true;
                await GoUpAsync();
                break;
            case Windows.System.VirtualKey.S:
                e.Handled = true;
                await SkipCurrentAsync();
                break;
        }
    }

    private async void PlaceButton_Click(object sender, RoutedEventArgs e) => await ArchiveCurrentAsync();

    private async void SkipButton_Click(object sender, RoutedEventArgs e) => await SkipCurrentAsync();

    private async void UndoButton_Click(object sender, RoutedEventArgs e) => await UndoLastAsync();
}
