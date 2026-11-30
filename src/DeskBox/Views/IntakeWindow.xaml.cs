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
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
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

        // handledEventsToo: true —— ListViewItem 自己会吃掉 Pointer 事件，
        // 漏了就永远起不了拖。捕获在 RootGrid 上，不在项容器上（项容器会被回收）。
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), true);
        RootGrid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnRootPointerMoved), true);
        RootGrid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnRootPointerReleased), true);
        RootGrid.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnRootPointerLost), true);
        RootGrid.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnRootPointerLost), true);
        // ListView/GridView 会把 Enter 标成 Handled，XAML 里的 KeyDown 订阅收不到；
        // 用 handledEventsToo 才能让「焦点在右边目录上按回车」也走归档。
        RootGrid.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(RootGrid_KeyDown), true);

        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        await _queue.LoadAsync();
        _queue.DropMissing();
        await SyncDesktopIntoQueueAsync();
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
        await SyncDesktopIntoQueueAsync();
        RefreshQueue();
        RefreshChrome();
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        await _queue.SaveAsync();
        App.IntakeWindowClosed(this);
    }

    // ---------------- 队列 ----------------

    /// <summary>
    /// 桌面此刻已有的文件全补进队列 —— 只等 watcher 的话，程序后装或用户
    /// 先丢文件再开窗口，这一屏就是空的。
    /// </summary>
    private async Task SyncDesktopIntoQueueAsync()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (desktop.Length == 0)
        {
            return;
        }

        if (_queue.SyncDesktop(desktop) > 0)
        {
            await _queue.SaveAsync();
        }
    }

    private void RefreshQueue()
    {
        IntakeFileRow? selected = FileList.SelectedItem as IntakeFileRow;
        string keepId = selected?.Item.Id ?? string.Empty;

        // 历史队列里可能有统一过滤规则上线之前收进来的快捷方式条目：
        // 显示层再拦一道，免得用户还得手动一条条跳过。
        List<IntakeItem> pending = _queue.Pending
            .Where(i => !IntakeQueue.ShouldIgnore(i.Name))
            .ToList();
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

        if (string.IsNullOrEmpty(_currentRel))
        {
            TargetText.Text = "先点一个目录进去，再归档（不能直接放在资料库根上）";
            return;
        }

        // 用户拍板：点选模式归档后回顶层，下一份通常换大类。
        await PlaceAsync(row.Item, _currentRel, returnToRoot: true);
    }

    /// <summary>
    /// 把一份文件搬到 <paramref name="dest"/>。点选与拖拽共用这一条，
    /// 只有「搬完停在哪一层」不一样。
    /// </summary>
    private async Task<bool> PlaceAsync(IntakeItem item, string dest, bool returnToRoot)
    {
        if (_busy || string.IsNullOrEmpty(dest))
        {
            return false;
        }

        string destLabel = dest.Replace("/", " / ");
        _busy = true;
        RefreshChrome();

        (bool ok, int moved, string batch, IReadOnlyList<string> failed, string message) =
            await CompanionClient.PlaceIntakeAsync(new[] { item.Path }, dest);

        _busy = false;

        if (!ok || moved == 0)
        {
            string reason = failed.Count > 0
                ? string.Join("；", failed.Take(3))
                : string.IsNullOrWhiteSpace(message) ? "没搬成，看看文件是不是被别的程序占着" : message;
            TargetText.Text = reason;
            RefreshChrome();
            return false;
        }

        _lastBatch = batch;
        _queue.MarkState(item.Id, "done");
        await _queue.SaveAsync();
        RefreshQueue();

        if (returnToRoot)
        {
            await LoadLayerAsync(string.Empty);
        }

        // 先刷状态再写文案：RefreshChrome 会把 TargetText 改回「将移动到…」，
        // 顺序反了用户就永远看不到「已放到」。
        RefreshChrome();
        TargetText.Text = $"已放到 {destLabel}";
        UndoButton.IsEnabled = !string.IsNullOrEmpty(_lastBatch);
        return true;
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

    // ---------------- 拖拽（窗口内自绘 ghost，不走 OLE） ----------------
    //
    // 窗口内的拖拽用 Pointer 事件自己画，只有「从资源管理器拖进来」才走系统拖放。
    // 理由：拖拽途中要反复换右侧那一层格子，OLE 的拖放循环对目标区重绘有侵入，
    // 典型症状是钻到第三层指针就丢了。

    private const double DragThresholdPick = 8;
    private const double DragThresholdDrag = 4;
    private const int HoverEnterMilliseconds = 500;

    private Point _pressPoint;
    private Point _lastPoint;
    private IntakeFileRow? _pressRow;
    private bool _dragging;
    private string _hoverRel = string.Empty;
    private string _hoverName = string.Empty;
    private DateTime _hoverStarted;
    private DispatcherTimer? _hoverTimer;

    private bool _dragMode;

    private double DragThreshold => _dragMode ? DragThresholdDrag : DragThresholdPick;

    private void ModeButton_Click(object sender, RoutedEventArgs e)
    {
        _dragMode = !_dragMode;
        ModeButton.Content = _dragMode ? "拖拽模式" : "点选模式";
        TargetText.Text = _dragMode
            ? "拖拽模式：按住左边的文件拖到格子上，停半秒进下一层"
            : "点选模式：点格子进下一层，回车放这里";
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _pressRow = null;
        if (_busy)
        {
            return;
        }

        PointerPoint point = e.GetCurrentPoint(RootGrid);
        if (point.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject)?.DataContext is not IntakeFileRow row)
        {
            return;
        }

        _pressRow = row;
        _pressPoint = point.Position;
        _lastPoint = _pressPoint;
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_pressRow is null)
        {
            return;
        }

        Point pt = e.GetCurrentPoint(RootGrid).Position;
        _lastPoint = pt;

        if (!_dragging)
        {
            double dx = pt.X - _pressPoint.X;
            double dy = pt.Y - _pressPoint.Y;
            if (Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold)
            {
                return;
            }

            BeginDrag(e.Pointer);
        }

        // Pointer 坐标已是 DIP，别再乘 RasterizationScale（高 DPI 会偏一倍）。
        Canvas.SetLeft(DragGhost, pt.X + 14);
        Canvas.SetTop(DragGhost, pt.Y + 10);
        UpdateHover(pt);
    }

    private void BeginDrag(Pointer pointer)
    {
        _dragging = true;
        if (_pressRow is not null)
        {
            FileList.SelectedItem = _pressRow;
        }

        // 捕获在窗口根上：ListViewItem 会被虚拟化回收，捕获在它身上会丢指针。
        RootGrid.CapturePointer(pointer);
        DragLayer.Visibility = Visibility.Visible;
        DragGhost.Visibility = Visibility.Visible;
        DragGhostText.Text = _pressRow?.Name ?? string.Empty;
        TargetText.Text = "拖到目录格子上松手；停在格子上 0.5 秒会自动进下一层";
    }

    private void UpdateHover(Point pt)
    {
        GridViewItem? hit = null;
        IntakeFolderRow? hitRow = null;

        foreach (IntakeFolderRow row in _folders)
        {
            if (FolderGrid.ContainerFromItem(row) is not GridViewItem container)
            {
                continue;
            }

            Rect bounds = container.TransformToVisual(RootGrid)
                .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
            if (bounds.Contains(pt))
            {
                hit = container;
                hitRow = row;
                break;
            }
        }

        if (hit is null || hitRow is null)
        {
            ClearHover();
            TargetText.Text = string.IsNullOrEmpty(_currentRel)
                ? "还没进目录：把文件拖到格子上再松手"
                : $"松手放到：{_currentRel.Replace("/", " / ")}（这一层）";
            return;
        }

        Rect box = hit.TransformToVisual(RootGrid)
            .TransformBounds(new Rect(0, 0, hit.ActualWidth, hit.ActualHeight));
        Canvas.SetLeft(DropHighlight, box.X);
        Canvas.SetTop(DropHighlight, box.Y);
        DropHighlight.Width = box.Width;
        DropHighlight.Height = box.Height;
        DropHighlight.Visibility = Visibility.Visible;

        TargetText.Text = $"松手放到：{hitRow.Name}";

        if (string.Equals(_hoverRel, hitRow.Rel, StringComparison.Ordinal))
        {
            return;
        }

        _hoverRel = hitRow.Rel;
        _hoverName = hitRow.Name;

        Canvas.SetLeft(HoverRing, box.X + box.Width - 26);
        Canvas.SetTop(HoverRing, box.Y + 8);
        HoverRing.Visibility = Visibility.Visible;
        HoverRing.IsActive = true;
        _hoverStarted = DateTime.UtcNow;

        _hoverTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _hoverTimer.Tick -= OnHoverTick;
        _hoverTimer.Tick += OnHoverTick;
        _hoverTimer.Start();
    }

    private async void OnHoverTick(object? sender, object e)
    {
        if (!_dragging || string.IsNullOrEmpty(_hoverRel))
        {
            ClearHover();
            return;
        }

        if ((DateTime.UtcNow - _hoverStarted).TotalMilliseconds < HoverEnterMilliseconds)
        {
            return;
        }

        string rel = _hoverRel;
        string name = _hoverName;
        ClearHover();
        await LoadLayerAsync(rel);

        if (!_dragging)
        {
            return;
        }

        TargetText.Text = $"已进入 {name}";
        // 指针没动过：按当前位置在新一层里重找格子，才能一路钻到最底层。
        UpdateHover(_lastPoint);
    }

    private void ClearHover()
    {
        _hoverTimer?.Stop();
        _hoverRel = string.Empty;
        _hoverName = string.Empty;
        DropHighlight.Visibility = Visibility.Collapsed;
        HoverRing.IsActive = false;
        HoverRing.Visibility = Visibility.Collapsed;
    }

    private async void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            _pressRow = null;
            return;
        }

        IntakeFileRow? row = _pressRow;
        string dest = _hoverRel;
        _pressRow = null;

        EndDrag(e.Pointer);

        if (row is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(dest))
        {
            TargetText.Text = "松手的地方不是目录，文件还在桌面";
            return;
        }

        // 拖拽是连续动作，同一批常放同一目录：搬完停在这一层，不回顶层。
        await PlaceAsync(row.Item, dest, returnToRoot: false);
    }

    private void EndDrag(Pointer pointer)
    {
        _dragging = false;
        ClearHover();
        DragLayer.Visibility = Visibility.Collapsed;
        DragGhost.Visibility = Visibility.Collapsed;
        RootGrid.ReleasePointerCapture(pointer);
    }

    private void OnRootPointerLost(object sender, PointerRoutedEventArgs e)
    {
        _pressRow = null;
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        ClearHover();
        DragLayer.Visibility = Visibility.Collapsed;
        DragGhost.Visibility = Visibility.Collapsed;
    }

    private static T? FindAncestor<T>(DependencyObject? node)
        where T : DependencyObject
    {
        while (node is not null and not T)
        {
            node = VisualTreeHelper.GetParent(node);
        }

        return node as T;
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
