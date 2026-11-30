using System;

namespace DeskBox;

public partial class App
{
    /// <summary>
    /// 「整理」入口（设置页、托盘、文件组件卡、设置子进程 IPC）统一打开待整理区。
    ///
    /// 1.11.3 起自动整理子系统整体移除：程序不再按规则判定落点、不再自己搬文件，
    /// 桌面上的东西只有用户在待整理区点了目录之后才会动。
    /// </summary>
    public void ShowDesktopOrganizationWindow(IntPtr ownerHwnd = default)
    {
        CancelBackgroundMemoryCleanup();
        ShowIntakeWindow(ownerHwnd);
    }
}
