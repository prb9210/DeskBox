using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

public partial class App
{
    private DesktopOrganizationWindow? _desktopOrganizationWindow;

    public DesktopOrganizationWindow ShowDesktopOrganizationWindow(IntPtr ownerHwnd = default)
    {
        // 引擎接管资料库之后，不要再走「按文件类型整理」：那套把桌面文件归进
        // 「文档」「其他」两个类型目录，每个还各建一个格子，和 01~08 业务分类
        // 打架（用户 2026-11-29 明确不要这两个目录）。改为直接触发引擎整理。
        if (EngineOwnsLibrary())
        {
            _ = OrganizeWithEngineAsync();
            return null!;
        }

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

    /// <summary>companion\config.json 里有 library，说明引擎在管这个库。</summary>
    private static bool EngineOwnsLibrary()
    {
        try
        {
            string path = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DeskBox", "companion", "config.json");
            if (!System.IO.File.Exists(path))
            {
                return false;
            }

            using System.Text.Json.JsonDocument doc =
                System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("library", out System.Text.Json.JsonElement lib) &&
                   lib.ValueKind == System.Text.Json.JsonValueKind.String &&
                   !string.IsNullOrWhiteSpace(lib.GetString());
        }
        catch
        {
            return false;
        }
    }

    /// <summary>走引擎的 01~08 业务归位，替代按文件类型的旧整理。</summary>
    private static async Task OrganizeWithEngineAsync()
    {
        try
        {
            await CompanionClient.PostAsync("/api/apply").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("引擎整理失败：" + ex.Message);
        }
    }
