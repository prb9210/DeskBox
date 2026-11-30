using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

public partial class App
{
    private DesktopOrganizationWindow? _desktopOrganizationWindow;

    /// <summary>
    /// 1.11.2 起所有「整理」入口统一指向待整理区。
    /// 旧窗口会按规则自己判定落点并直接搬，和「不再自动判定、由用户点目录」的方向相反，
    /// 所以入口一律改道（托盘、抽屉右键、设置页三处、IPC 都走这里）。
    /// 旧窗口类与其启动逻辑保留在 <see cref="ShowLegacyDesktopOrganizationWindow"/>，目前无调用方。
    /// </summary>
    public DesktopOrganizationWindow? ShowDesktopOrganizationWindow(IntPtr ownerHwnd = default)
    {
        CancelBackgroundMemoryCleanup();
        ShowIntakeWindow(ownerHwnd);
        return null;
    }

    private DesktopOrganizationWindow ShowLegacyDesktopOrganizationWindow(IntPtr ownerHwnd = default)
    {
        CancelBackgroundMemoryCleanup();
        if (_desktopOrganizationWindow is null)
        {
            var window = new DesktopOrganizationWindow();
            _desktopOrganizationWindow = window;
            ThemeService.TrackWindow(window);
            window.OrganizationCompleted += DesktopOrganizationWindow_StateChanged;
            window.OrganizationUndone += DesktopOrganizationWindow_StateChanged;
            window.Closed += DesktopOrganizationWindow_Closed;
        }

        if (ownerHwnd != IntPtr.Zero)
        {
            _desktopOrganizationWindow.SetOwner(ownerHwnd);
        }

        _desktopOrganizationWindow.ShowWindow();
        return _desktopOrganizationWindow;
    }

    private void DesktopOrganizationWindow_StateChanged(object? sender, EventArgs e)
    {
        // Deep review R13-2 (D8 census): the smoke-harness branch was never
        // consumed (no smoke drives the desktop-organization window) and
        // the retail push no-ops safely without the IPC server.
        _ = PushSettingsIpcEventAsync(SettingsIpcMethods.HostDesktopOrgRefresh, null);
    }

    private void DesktopOrganizationWindow_Closed(object sender, Microsoft.UI.Xaml.WindowEventArgs args)
    {
        if (sender is not DesktopOrganizationWindow window)
        {
            return;
        }

        window.OrganizationCompleted -= DesktopOrganizationWindow_StateChanged;
        window.OrganizationUndone -= DesktopOrganizationWindow_StateChanged;
        window.Closed -= DesktopOrganizationWindow_Closed;
        if (ReferenceEquals(_desktopOrganizationWindow, window))
        {
            _desktopOrganizationWindow = null;
        }

        _settingsWindow?.RefreshDesktopOrganizationState();
        ScheduleLightMemoryCleanup(completedHeavyOperation: true);
        ScheduleBackgroundMemoryCleanup("desktop-organization-closed");
    }
}
