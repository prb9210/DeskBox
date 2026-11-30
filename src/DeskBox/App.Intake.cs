using System;
using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

/// <summary>
/// 待整理区的宿主：一个队列、一个桌面监听、一个窗口。
///
/// 队列与监听放在 App 上而不是窗口里：窗口关掉之后桌面还在继续来文件，
/// 关窗口不该丢监听。
/// </summary>
public partial class App
{
    private IntakeWindow? _intakeWindow;
    private IntakeQueue? _intakeQueue;
    private IntakeWatcher? _intakeWatcher;

    internal IntakeQueue IntakeQueue => _intakeQueue ??= new IntakeQueue();

    /// <summary>启动桌面监听。只登记，不搬文件。</summary>
    internal void StartIntakeWatcher()
    {
        if (_intakeWatcher is not null)
        {
            return;
        }

        try
        {
            _intakeWatcher = new IntakeWatcher(IntakeQueue);
            _intakeWatcher.ItemQueued += (_, e) =>
            {
                Log($"[Intake] queued: {e.Path}");
                _intakeWindow?.NotifyQueueChanged();
            };
            _intakeWatcher.Start();
        }
        catch (Exception ex)
        {
            Log($"[Intake] watcher start failed: {ex}");
        }
    }

    internal IntakeWindow ShowIntakeWindow(IntPtr ownerHwnd = default)
    {
        CancelBackgroundMemoryCleanup();

        if (_intakeWindow is null)
        {
            var window = new IntakeWindow(IntakeQueue);
            _intakeWindow = window;
            ThemeService.TrackWindow(window);
        }

        _intakeWindow.Activate();
        return _intakeWindow;
    }

    /// <summary>窗口自己关的时候回调，把单例清掉；否则下次打开会拿到已关闭的窗口。</summary>
    internal static void IntakeWindowClosed(IntakeWindow window)
    {
        if (Current is App app && ReferenceEquals(app._intakeWindow, window))
        {
            app._intakeWindow = null;
        }
    }
}
