using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Views;
using Microsoft.UI.Dispatching;

namespace DeskBox;

/// <summary>
/// Companion-engine glue: starts the bundled organizer and, on the very first
/// launch after installation, maps the shared library's four categories as file
/// widgets so the user never has to add them by hand.
/// </summary>
public partial class App
{
    private static readonly string[] CompanionLibraryFolders =
    {
        "01 数学教学",
        "02 教务考务",
        "03 控辍保学",
        "04 上级文件",
        "05 班级管理",
        "06 家校沟通",
        "07 教研与进修",
        "08 行政与事务",
    };

    private void StartCompanionHostAndMapLibrary()
    {
        CompanionProcessHost.StartIfPresent();
        TryQueueCompanionLibraryWidgets();
        TryQueueCompanionWidgetDedupe();
        StartPendingWatch();
    }

    private CompanionPanelWindow? _companionPanelWindow;

    /// <summary>
    /// Opens the in-app organizer panel (status + 立即整理/同步/备份 + 同步周期),
    /// so the engine's web dashboard is optional rather than the only way in.
    /// </summary>
    public void ShowCompanionPanelWindow()
    {
        CancelBackgroundMemoryCleanup();
        if (_companionPanelWindow is null)
        {
            var window = new CompanionPanelWindow();
            _companionPanelWindow = window;
            ThemeService.TrackWindow(window);
            window.Closed += CompanionPanelWindow_Closed;
        }

        _companionPanelWindow.ShowWindow();
    }

    private ReorganizeWindow? _reorganizeWindow;

    /// <summary>
    /// 打开「重新整理」窗口（悬浮球右键进来的那条路）。单实例：重复点只把
    /// 已有的窗口提到前面，不开第二份——两份窗口会各自刷新，看着像在打架。
    /// </summary>
    public void ShowReorganizeWindow()
    {
        CancelBackgroundMemoryCleanup();

        if (_reorganizeWindow is null)
        {
            var window = new ReorganizeWindow();
            _reorganizeWindow = window;
            ThemeService.TrackWindow(window);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(window, _reorganizeWindow))
                {
                    _reorganizeWindow = null;
                }
            };
        }

        _reorganizeWindow.ShowWindow();
    }

    private void CompanionPanelWindow_Closed(object sender, Microsoft.UI.Xaml.WindowEventArgs args)
    {
        if (sender is not CompanionPanelWindow window)
        {
            return;
        }

        window.Closed -= CompanionPanelWindow_Closed;
        if (ReferenceEquals(_companionPanelWindow, window))
        {
            _companionPanelWindow = null;
        }

        ScheduleLightMemoryCleanup(completedHeavyOperation: false);
    }

    /// <summary>
    /// Lays the four library widgets out in a tidy grid. Runs before the widget
    /// windows are restored, so the stored rects win and nothing has to be
    /// dragged by hand.
    /// </summary>
    private void ArrangeCompanionWidgets()
    {
        try
        {
            string companionDirectory = Path.Combine(AppContext.BaseDirectory, "companion");
            string configPath = Path.Combine(companionDirectory, "config.json");
            string markerPath = Path.Combine(companionDirectory, "widgets.arranged");
            if (!File.Exists(configPath) || File.Exists(markerPath))
            {
                return;
            }

            string library = ReadCompanionLibraryPath(configPath);
            if (string.IsNullOrWhiteSpace(library))
            {
                return;
            }

            string root = library.TrimEnd('\\') + "\\";
            var targets = new List<WidgetConfig>();
            foreach (WidgetConfig widget in SettingsService.Settings.WidgetLayout.Widgets)
            {
                string? mapped = widget.MappedFolderPath;
                if (!string.IsNullOrWhiteSpace(mapped) &&
                    mapped!.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    targets.Add(widget);
                }
            }

            if (targets.Count == 0)
            {
                return;
            }

            const double width = 356;
            const double height = 428;
            const double gap = 18;
            const double margin = 40;

            double screenWidth = 1920;
            double screenHeight = 1040;
            var screens = WidgetScreenCatalog.Capture();
            if (screens.Count > 0)
            {
                screenWidth = screens[0].WorkArea.Width;
                screenHeight = screens[0].WorkArea.Height;
            }

            int perRow = Math.Max(1, (int)((screenWidth - (margin * 2) + gap) / (width + gap)));
            if (perRow > targets.Count)
            {
                perRow = targets.Count;
            }

            int rows = (int)Math.Ceiling(targets.Count / (double)perRow);
            double totalWidth = (perRow * width) + ((perRow - 1) * gap);
            double totalHeight = (rows * height) + ((rows - 1) * gap);
            double startX = Math.Max(margin, (screenWidth - totalWidth) / 2);
            double startY = Math.Max(margin, (screenHeight - totalHeight) / 2);

            for (int i = 0; i < targets.Count; i++)
            {
                int row = i / perRow;
                int column = i % perRow;
                targets[i].X = Math.Round(startX + (column * (width + gap)));
                targets[i].Y = Math.Round(startY + (row * (height + gap)));
                targets[i].Width = width;
                targets[i].Height = height;
            }

            SettingsService.SaveDebounced(notifySubscribers: false);
            File.WriteAllText(markerPath, DateTime.Now.ToString("s") + " arranged=" + targets.Count);
            Log($"[Companion] arranged {targets.Count} library widget(s)");
        }
        catch (Exception ex)
        {
            Log($"[Companion] widget arrangement failed: {ex.Message}");
        }
    }

    private void TryQueueCompanionLibraryWidgets()
    {
        try
        {
            string companionDirectory = Path.Combine(AppContext.BaseDirectory, "companion");
            string configPath = Path.Combine(companionDirectory, "config.json");
            string markerPath = Path.Combine(companionDirectory, "widgets.created");
            if (!File.Exists(configPath) || File.Exists(markerPath))
            {
                return;
            }

            UiDispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, async () =>
            {
                try
                {
                    await CreateCompanionLibraryWidgetsAsync(configPath, markerPath);
                }
                catch (Exception ex)
                {
                    Log($"[Companion] library widget mapping failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            Log($"[Companion] library widget mapping skipped: {ex.Message}");
        }
    }

    private async Task CreateCompanionLibraryWidgetsAsync(string configPath, string markerPath)
    {
        WidgetManager? manager = WidgetManager;
        if (manager is null)
        {
            // Widget layer not ready yet: leave the marker absent so the mapping
            // is retried on the next launch.
            return;
        }

        string library = ReadCompanionLibraryPath(configPath);
        if (string.IsNullOrWhiteSpace(library))
        {
            Log("[Companion] config has no library path");
            return;
        }

        // The engine creates the tree on start; give it a few seconds to win
        // the race instead of giving up permanently.
        for (int attempt = 0; attempt < 5 && !Directory.Exists(library); attempt++)
        {
            await Task.Delay(3000);
        }

        if (!Directory.Exists(library))
        {
            Log($"[Companion] library folder not found: '{library}'");
            return;
        }

        int created = 0;
        foreach (string folderName in CompanionLibraryFolders)
        {
            string folderPath = Path.Combine(library, folderName);
            if (!Directory.Exists(folderPath))
            {
                continue;
            }

            if (HasWidgetForPath(folderPath, folderName))
            {
                continue;
            }

            await manager.CreateFolderWidgetAsync(folderPath);
            created++;
        }

        int removed = await RemoveStaleDesktopWidgetsAsync(manager);

        // Only mark done once at least one mapping exists, otherwise a missing
        // library would permanently disable the bootstrap.
        if (created > 0 || HasAnyCompanionWidget(library))
        {
            File.WriteAllText(markerPath, DateTime.Now.ToString("s") + " created=" + created);
            Log($"[Companion] mapped {created} library folder(s) as widgets, removed {removed} stale desktop widget(s)");
        }
    }

    /// <summary>
    /// Drops file widgets that pointed at desktop folders the organizer already
    /// moved into the library. Widget-only removal: the folder is never touched.
    /// </summary>
    private async Task<int> RemoveStaleDesktopWidgetsAsync(WidgetManager manager)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory).TrimEnd('\\');
        if (string.IsNullOrWhiteSpace(desktop))
        {
            return 0;
        }

        var stale = new List<string>();
        foreach (WidgetConfig widget in SettingsService.Settings.WidgetLayout.Widgets)
        {
            string? mapped = widget.MappedFolderPath;
            if (string.IsNullOrWhiteSpace(mapped))
            {
                continue;
            }

            string path = mapped!.TrimEnd('\\');
            if (!path.StartsWith(desktop + "\\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!Directory.Exists(path))
            {
                stale.Add(widget.Id);
            }
        }

        int removed = 0;
        foreach (string widgetId in stale)
        {
            try
            {
                await manager.RemoveWidgetAsync(widgetId);
                removed++;
            }
            catch (Exception ex)
            {
                Log($"[Companion] could not remove stale widget '{widgetId}': {ex.Message}");
            }
        }

        return removed;
    }

    /// <summary>
    /// 是否已经有这个分类的格子。除了比路径，还要比名字：
    /// 换机/换同步根之后库路径会变（同一台机器从 D:\ 变成坚果云目录），
    /// 只比路径会让八个分类各建第二遍，桌面上就出现两套 01~08。
    /// </summary>
    private bool HasWidgetForPath(string folderPath, string folderName)
    {
        string target = folderPath.TrimEnd('\\');
        foreach (WidgetConfig widget in SettingsService.Settings.WidgetLayout.Widgets)
        {
            if (widget.IsDisabled)
            {
                continue;
            }

            if (string.Equals((widget.Name ?? string.Empty).Trim(), folderName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string? mapped = widget.MappedFolderPath;
            if (!string.IsNullOrWhiteSpace(mapped) &&
                string.Equals(mapped!.TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private bool _pendingWatchStarted;

    /// <summary>
    /// 引擎把拿不准的文件静默放进 _待归类，不叫人，用户就永远不知道有事要处理
    /// （2026-11-30 用户问「为什么整理时不弹窗询问」）。这里每 90 秒看一眼
    /// 待归类库存，比上次提示过的多就发一条系统通知；同一数量不重复打扰。
    /// 不弹模态对话框：整理多半在后台跑，模态窗会挡住用户正在做的事。
    /// </summary>
    private void StartPendingWatch()
    {
        if (_pendingWatchStarted)
        {
            return;
        }

        _pendingWatchStarted = true;
        _ = Task.Run(async () =>
        {
            int lastNotified = -1;
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
                try
                {
                    CompanionStatus status = await CompanionClient.GetStatusAsync().ConfigureAwait(false);
                    if (!status.Reachable || status.PendingCount <= 0 || status.PendingCount <= lastNotified)
                    {
                        continue;
                    }

                    lastNotified = status.PendingCount;
                    int count = status.PendingCount;
                    UiDispatcherQueue?.TryEnqueue(() =>
                    {
                        try
                        {
                            EnsureNativeNotificationService();
                            _nativeNotificationService?.TryShow(
                                "有 " + count + " 个文件拿不准放哪",
                                "打开桌面管家 →「待归类治理」，建议对就点「全部采纳建议」。",
                                new Dictionary<string, string> { ["type"] = "companion-pending" });
                        }
                        catch (Exception ex)
                        {
                            Log("[Companion] pending notification failed: " + ex.Message);
                        }
                    });
                }
                catch
                {
                    // 引擎没起来（正在重启/升级）就下一轮再看。
                }
            }
        });
    }

    private void TryQueueCompanionWidgetDedupe()
    {
        try
        {
            UiDispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, async () =>
            {
                try
                {
                    await DedupeCompanionWidgetsAsync();
                }
                catch (Exception ex)
                {
                    Log($"[Companion] widget dedupe failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            Log($"[Companion] widget dedupe skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// 清掉重复的分类格子（01~08 各只该有一个）。幂等：没有重复时什么都不做。
    ///
    /// 只在「安全」时删：同名的两个格子里，若目标目录都不存在、或指向同一个目录，
    /// 就保留能用的那个、删掉另一个；若两个都指向真实存在但不同的目录，那是用户
    /// 自己放的，一律不动。
    /// </summary>
    private async Task<int> DedupeCompanionWidgetsAsync()
    {
        WidgetManager? manager = WidgetManager;
        if (manager is null)
        {
            return 0;
        }

        var layout = SettingsService.Settings.WidgetLayout;
        int removed = 0;
        foreach (string folderName in CompanionLibraryFolders)
        {
            List<WidgetConfig> same = layout.Widgets
                .Where(w => !w.IsDisabled &&
                            !layout.DeletedWidgetIds.Contains(w.Id) &&
                            string.Equals((w.Name ?? string.Empty).Trim(), folderName,
                                StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (same.Count < 2)
            {
                continue;
            }

            // 这八个是固定分类，一个名字只该有一个格子：留着还能打开的那个，
            // 其余删格不删目录（RemoveWidgetOnly），旧库里真有东西也不会丢。
            List<WidgetConfig> alive = same.Where(w => FolderIsAlive(w.MappedFolderPath)).ToList();
            WidgetConfig keep = (alive.Count > 0 ? alive : same)[^1];

            foreach (WidgetConfig duplicate in same)
            {
                if (duplicate.Id == keep.Id)
                {
                    continue;
                }

                await manager.RemoveWidgetAsync(duplicate.Id);
                removed++;
                Log($"[Companion] removed duplicate widget '{folderName}' ({duplicate.Id})");
            }
        }

        if (removed > 0)
        {
            Log($"[Companion] dedupe removed {removed} duplicate category widget(s)");
            await SettingsService.SaveAsync();
        }

        return removed;
    }

    private static bool FolderIsAlive(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private bool HasAnyCompanionWidget(string library)
    {
        string root = library.TrimEnd('\\') + "\\";
        foreach (WidgetConfig widget in SettingsService.Settings.WidgetLayout.Widgets)
        {
            string? mapped = widget.MappedFolderPath;
            if (!string.IsNullOrWhiteSpace(mapped) &&
                mapped!.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ReadCompanionLibraryPath(string configPath)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(configPath));
        if (!document.RootElement.TryGetProperty("library", out JsonElement element))
        {
            return string.Empty;
        }

        string raw = element.GetString() ?? string.Empty;
        return Environment.ExpandEnvironmentVariables(raw);
    }
}
