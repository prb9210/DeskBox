using System;
using DeskBox.Platform;
using System.Threading.Tasks;
using DeskBox.Screenshot;

namespace DeskBox;

/// <summary>
/// Host wiring for the screenshot tool: one lazily created service, the global
/// F1/F3 chords (registered on the drawer's message window, same mechanism as the
/// Ctrl+Alt+Space chord), and the drawer hide/show dance that keeps DeskBox's own
/// ball out of the shot.
/// </summary>
public partial class App
{
    private ScreenshotService? _screenshotService;
    private ScreenshotHotkeys? _screenshotHotkeys;

    internal ScreenshotService Screenshot => _screenshotService ??= new ScreenshotService(this);

    internal Task CaptureRegionAsync() => Screenshot.CaptureRegionAsync();

    internal Task CaptureFullScreenAsync() => Screenshot.CaptureFullScreenAsync();

    internal Task PinClipboardAsync() => Screenshot.PinClipboardAsync();

    internal void HideDrawerForCapture() => _widgetDrawerWindow?.HideForCapture();

    internal void ShowDrawerAfterCapture() => _widgetDrawerWindow?.ShowAfterCapture();

    internal void NotifyScreenshot(string glyph, string title, string? detail) =>
        FlashDrawerGlyph(glyph, title, detail);

    private void RegisterScreenshotHotkeys(IntPtr windowHandle)
    {
        try
        {
            ScreenshotSettings settings = Screenshot.Settings;
            _screenshotHotkeys ??= new ScreenshotHotkeys(
                onScreenshot: () =>
                {
                    // Shift+F1 = three-second delay, the way Snipaste does it, without
                    // registering a second hotkey that could collide with other apps.
                    bool delayed = Win32Helper.IsKeyDown((int)Windows.System.VirtualKey.Shift);
                    _ = delayed ? Screenshot.CaptureRegionDelayedAsync() : Screenshot.CaptureRegionAsync();
                },
                onPin: () => _ = PinClipboardAsync());

            if (!_screenshotHotkeys.TryRegister(windowHandle, settings.HotkeyScreenshot, settings.HotkeyPin, out string? error) &&
                !string.IsNullOrEmpty(error))
            {
                Log($"[Screenshot] hotkey unavailable: {error}");
            }
        }
        catch (Exception ex)
        {
            Log($"[Screenshot] hotkey setup failed: {ex}");
        }
    }

    private void DetachScreenshotHotkeys()
    {
        _screenshotHotkeys?.Detach();
        _screenshotHotkeys = null;
    }
}
