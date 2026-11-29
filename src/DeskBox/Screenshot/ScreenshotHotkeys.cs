using System;
using DeskBox.Platform;

namespace DeskBox.Screenshot;

/// <summary>
/// Global F1 / F3 hotkeys for the screenshot tool.
///
/// Same shape as <see cref="Services.DrawerHotkeyService"/>: subclass an existing
/// DeskBox window and let WM_HOTKEY arrive there. F1/F3 are registered plain (no
/// modifiers) exactly like Snipaste, so muscle memory survives the switch; if the
/// chord is taken the failure is reported instead of silently degrading.
/// </summary>
internal sealed class ScreenshotHotkeys : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int ScreenshotId = 0x0D5C;
    private const int PinId = 0x0D5D;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    private static readonly UIntPtr SubclassId = new(0x0D5C);

    private readonly Action _onScreenshot;
    private readonly Action _onPin;
    private readonly Win32Helper.SubclassProc _subclassProc;

    private IntPtr _windowHandle = IntPtr.Zero;
    private bool _subclassInstalled;
    private bool _screenshotRegistered;
    private bool _pinRegistered;

    public ScreenshotHotkeys(Action onScreenshot, Action onPin)
    {
        _onScreenshot = onScreenshot;
        _onPin = onPin;
        _subclassProc = CallbackDepth.WrapSubclassProc(WindowSubclassProc);
    }

    public bool TryRegister(IntPtr windowHandle, string screenshotChord, string pinChord, out string? error)
    {
        error = null;
        if (windowHandle == IntPtr.Zero)
        {
            error = "窗口句柄无效";
            return false;
        }

        if (_windowHandle == windowHandle && (_screenshotRegistered || _pinRegistered))
        {
            return true;
        }

        Detach();
        _windowHandle = windowHandle;
        try
        {
            _subclassInstalled = Win32Helper.SetWindowSubclass(_windowHandle, _subclassProc, SubclassId, UIntPtr.Zero);
        }
        catch (Exception ex)
        {
            App.Log($"[ScreenshotHotkey] subclass failed: {ex.Message}");
        }

        (uint screenshotMods, uint screenshotVk) = Parse(screenshotChord, 0x70); // F1
        (uint pinMods, uint pinVk) = Parse(pinChord, 0x72);                     // F3

        _screenshotRegistered = TryRegisterOne(ScreenshotId, screenshotMods, screenshotVk, screenshotChord);
        _pinRegistered = TryRegisterOne(PinId, pinMods, pinVk, pinChord);

        if (!_screenshotRegistered && !_pinRegistered)
        {
            error = $"{screenshotChord} / {pinChord} 已被其他程序占用";
            App.Log($"[ScreenshotHotkey] unavailable: {error}");
            return false;
        }

        if (!_screenshotRegistered)
        {
            error = $"{screenshotChord} 已被其他程序占用";
        }
        else if (!_pinRegistered)
        {
            error = $"{pinChord} 已被其他程序占用";
        }

        return true;
    }

    private bool TryRegisterOne(int id, uint modifiers, uint vk, string chord)
    {
        try
        {
            bool ok = Win32Helper.RegisterHotKey(_windowHandle, id, modifiers | ModNoRepeat, vk);
            if (!ok)
            {
                App.Log($"[ScreenshotHotkey] {chord} unavailable");
            }

            return ok;
        }
        catch (Exception ex)
        {
            App.Log($"[ScreenshotHotkey] RegisterHotKey {chord} threw: {ex.Message}");
            return false;
        }
    }

    public void Detach()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (_screenshotRegistered)
            {
                Win32Helper.UnregisterHotKey(_windowHandle, ScreenshotId);
            }

            if (_pinRegistered)
            {
                Win32Helper.UnregisterHotKey(_windowHandle, PinId);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[ScreenshotHotkey] UnregisterHotKey failed: {ex.Message}");
        }

        if (_subclassInstalled)
        {
            try
            {
                Win32Helper.RemoveWindowSubclass(_windowHandle, _subclassProc, SubclassId);
            }
            catch (Exception ex)
            {
                App.Log($"[ScreenshotHotkey] RemoveWindowSubclass failed: {ex.Message}");
            }
        }

        _screenshotRegistered = false;
        _pinRegistered = false;
        _subclassInstalled = false;
        _windowHandle = IntPtr.Zero;
    }

    public void Dispose() => Detach();

    private IntPtr WindowSubclassProc(
        IntPtr hWnd,
        uint msg,
        UIntPtr wParam,
        IntPtr lParam,
        UIntPtr uIdSubclass,
        UIntPtr dwRefData)
    {
        if (msg == WmHotkey)
        {
            ulong id = wParam.ToUInt64();
            try
            {
                if (id == ScreenshotId)
                {
                    _onScreenshot();
                    return IntPtr.Zero;
                }

                if (id == PinId)
                {
                    _onPin();
                    return IntPtr.Zero;
                }
            }
            catch (Exception ex)
            {
                App.Log($"[ScreenshotHotkey] handler failed: {ex.Message}");
            }
        }

        return Win32Helper.DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>"F1" / "Ctrl+Alt+X" → Win32 modifiers + virtual key.</summary>
    internal static (uint Modifiers, uint Vk) Parse(string? chord, uint fallbackVk)
    {
        uint modifiers = 0;
        uint vk = fallbackVk;
        if (string.IsNullOrWhiteSpace(chord))
        {
            return (modifiers, vk);
        }

        foreach (string raw in chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string part = raw.ToUpperInvariant();
            switch (part)
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModControl;
                    continue;
                case "ALT":
                    modifiers |= ModAlt;
                    continue;
                case "SHIFT":
                    modifiers |= ModShift;
                    continue;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModWin;
                    continue;
            }

            if (part.Length == 1 && part[0] >= 'A' && part[0] <= 'Z')
            {
                vk = part[0];
            }
            else if (part.Length == 1 && part[0] >= '0' && part[0] <= '9')
            {
                vk = part[0];
            }
            else if (part.StartsWith('F') && int.TryParse(part[1..], out int number) && number >= 1 && number <= 24)
            {
                vk = (uint)(0x70 + number - 1);
            }
        }

        return (modifiers, vk);
    }
}
