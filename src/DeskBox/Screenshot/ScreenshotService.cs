using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DeskBox.Screenshot;

/// <summary>
/// Owns the screenshot feature: capture, overlay, clipboard/file output and the
/// pinned windows. One instance per app, created lazily so an idle DeskBox pays
/// nothing for a feature that is only used a few times a day.
/// </summary>
internal sealed class ScreenshotService
{
    private const int MaxPins = 20;
    private const int StagingRetentionDays = 7;

    private readonly App _app;
    private readonly List<PinWindow> _pins = new();

    public ScreenshotService(App app)
    {
        _app = app;
    }

    private ScreenshotSettings _settings = ScreenshotSettings.Load();
    private bool _capturing;

    public ScreenshotSettings Settings => _settings;

    /// <summary>The settings page runs in its own process and writes the ini directly, so re-read before each use.</summary>
    private void ReloadSettings() => _settings = ScreenshotSettings.Load();

    public async Task CaptureRegionAsync()
    {
        if (_capturing)
        {
            return;
        }

        _capturing = true;
        ReloadSettings();
        try
        {
            CaptureBounds bounds = ScreenCapture.GetVirtualScreenBounds();
            double scale = ScreenCapture.GetScaleAt(bounds.X, bounds.Y);

            _app.HideDrawerForCapture();
            await Task.Delay(70);

            SoftwareBitmap? bitmap = ScreenCapture.CaptureVirtualScreen(out bounds);
            if (bitmap is null)
            {
                _app.NotifyScreenshot("!", "截图失败", "无法抓取屏幕内容");
                return;
            }

            var overlay = new CaptureOverlayWindow(this, Settings, bitmap, bounds, scale);
            overlay.Show();
            SoftwareBitmap? result = await overlay.Result;
            if (result is null)
            {
                return;
            }

            await DeliverAsync(result, overlay.SaveRequested);
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] capture region failed: {ex.Message}");
            _app.NotifyScreenshot("!", "截图失败", ex.Message);
        }
        finally
        {
            // Restore the ball only after the overlay is gone: AppWindow.Show()
            // activates the drawer and would steal focus from the capture surface,
            // killing Enter/Esc mid-edit.
            _app.ShowDrawerAfterCapture();
            _capturing = false;
        }
    }

    /// <summary>Full screen without the overlay (drawer context menu path).</summary>
    public async Task CaptureFullScreenAsync()
    {
        ReloadSettings();
        CaptureBounds bounds = ScreenCapture.GetVirtualScreenBounds();
        _app.HideDrawerForCapture();
        await Task.Delay(70);
        SoftwareBitmap? bitmap;
        try
        {
            bitmap = ScreenCapture.CaptureVirtualScreen(out bounds);
        }
        finally
        {
            _app.ShowDrawerAfterCapture();
        }

        if (bitmap is null)
        {
            _app.NotifyScreenshot("!", "截图失败", "无法抓取屏幕内容");
            return;
        }

        await DeliverAsync(bitmap, forceSave: false);
    }

    private async Task DeliverAsync(SoftwareBitmap bitmap, bool forceSave)
    {
        bool copied = false;
        if (Settings.CopyToClipboard)
        {
            copied = await CopyAsync(bitmap);
        }

        bool saved = false;
        if (Settings.SaveToStaging || forceSave)
        {
            saved = await SaveToStagingAsync(bitmap);
        }

        string detail = saved ? "已复制并存入 _暂存" : copied ? "已复制到剪贴板" : "截图完成";
        _app.NotifyScreenshot("✓", "截图", detail);
    }

    public async Task<bool> CopyAsync(SoftwareBitmap bitmap)
    {
        try
        {
            InMemoryRandomAccessStream stream = await EncodePngAsync(bitmap);
            stream.Seek(0);
            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(package);
            Clipboard.Flush();
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] clipboard failed: {ex.Message}");
            _app.NotifyScreenshot("!", "复制失败", ex.Message);
            return false;
        }
    }

    public async Task<bool> SaveToStagingAsync(SoftwareBitmap bitmap)
    {
        try
        {
            string library = await _app.ResolveDrawerLibraryAsync();
            if (string.IsNullOrEmpty(library))
            {
                _app.NotifyScreenshot("?", "找不到资料库", "先在设置里指定共享库");
                return false;
            }

            string folder = Path.Combine(library, "_暂存", DateTime.Now.ToString("yyyyMMdd"));
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, "截图_" + DateTime.Now.ToString("HHmmss") + ".png");

            InMemoryRandomAccessStream stream = await EncodePngAsync(bitmap);
            byte[] bytes = await ReadStreamAsync(stream);
            ScreenshotStorage.WriteBytes(file, bytes);

            ScreenshotStorage.DeleteOlderThan(folder, "截图_*.png", DateTime.Now.AddDays(-StagingRetentionDays));
            _app.NotifyScreenshot("✓", "已保存", Path.GetFileName(file));
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] save failed: {ex.Message}");
            _app.NotifyScreenshot("!", "保存失败", ex.Message);
            return false;
        }
    }

    public async Task PinAsync(SoftwareBitmap bitmap)
    {
        try
        {
            while (_pins.Count >= MaxPins)
            {
                PinWindow oldest = _pins[0];
                _pins.RemoveAt(0);
                oldest.Close();
            }

            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);

            double scale = ScreenCapture.GetScaleAt(0, 0);
            var pin = new PinWindow(this, source, bitmap, scale);
            pin.Closed += (_, _) => _pins.Remove(pin);
            _pins.Add(pin);
            pin.Show();
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] pin failed: {ex.Message}");
            _app.NotifyScreenshot("!", "钉住失败", ex.Message);
        }
    }

    internal void NotifyScreenshot(string glyph, string title, string detail) =>
        _app.NotifyScreenshot(glyph, title, detail);

    /// <summary>Ctrl+C on a pin: copy its current bitmap without touching the toast wording.</summary>
    public async Task CopyBitmapAsync(SoftwareBitmap bitmap)
    {
        if (await CopyAsync(bitmap))
        {
            _app.NotifyScreenshot("✓", "已复制贴图", "可直接粘贴到文档里");
        }
    }

    /// <summary>Drag one member of a pin group and the rest follow by the same delta.</summary>
    public void MoveGroup(PinWindow source, int dx, int dy)
    {
        if (source.GroupId == 0)
        {
            return;
        }

        foreach (PinWindow pin in _pins)
        {
            if (!ReferenceEquals(pin, source) && pin.GroupId == source.GroupId)
            {
                pin.MoveBy(dx, dy);
            }
        }
    }

    /// <summary>Ctrl+T makes a pin click-through; this is the way back (tray menu).</summary>
    public void MakeAllPinsClickable()
    {
        foreach (PinWindow pin in _pins)
        {
            pin.SetClickThrough(false);
        }
    }

    /// <summary>
    /// Double-click on a pin: re-capture the screen so the pin's current pixels are
    /// the annotation base, preselect its rect, then swap the result back in.
    /// </summary>
    public async Task AnnotatePinAsync(PinWindow pin)
    {
        if (_capturing)
        {
            return;
        }

        _capturing = true;
        ReloadSettings();
        try
        {
            CaptureBounds bounds = ScreenCapture.GetVirtualScreenBounds();
            double scale = ScreenCapture.GetScaleAt(bounds.X, bounds.Y);
            pin.PrepareForCapture();
            await Task.Delay(40);
            SoftwareBitmap? frame = ScreenCapture.CaptureVirtualScreen(out bounds);
            pin.RestoreAfterCapture();
            if (frame is null)
            {
                _app.NotifyScreenshot("!", "无法编辑贴图", "抓屏失败");
                return;
            }

            var overlay = new CaptureOverlayWindow(this, Settings, frame, bounds, scale, pin.ScreenRect);
            overlay.Show();
            SoftwareBitmap? result = await overlay.Result;
            if (result is null)
            {
                return;
            }

            await pin.ReplaceImageAsync(result);
            _app.NotifyScreenshot("✓", "贴图已更新", "双击可继续标注");
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] annotate pin failed: {ex.Message}");
            _app.NotifyScreenshot("!", "编辑贴图失败", ex.Message);
        }
        finally
        {
            _capturing = false;
        }
    }

    /// <summary>
    /// 滚动截图：先选区域，再让用户自己滚；停 3 秒自动结束，结果复制并贴一张预览。
    /// </summary>
    public async Task CaptureScrollingAsync()
    {
        if (_capturing)
        {
            return;
        }

        _capturing = true;
        ReloadSettings();
        try
        {
            CaptureBounds bounds = ScreenCapture.GetVirtualScreenBounds();
            double scale = ScreenCapture.GetScaleAt(bounds.X, bounds.Y);

            _app.HideDrawerForCapture();
            await Task.Delay(70);

            SoftwareBitmap? frame = ScreenCapture.CaptureVirtualScreen(out bounds);
            if (frame is null)
            {
                _app.NotifyScreenshot("!", "滚动截图失败", "抓屏失败");
                return;
            }

            var overlay = new CaptureOverlayWindow(this, Settings, frame, bounds, scale);
            overlay.Show();
            SoftwareBitmap? first = await overlay.Result;
            if (first is null)
            {
                return;
            }

            RectInt32 region = overlay.SelectedPhysicalRect;
            _app.NotifyScreenshot("⇣", "开始滚动截图", "自己滚动内容，停 3 秒自动结束");

            using var cts = new CancellationTokenSource();
            SoftwareBitmap? sheet = await ScrollCapture.RunAsync(region, cts.Token);
            if (sheet is null)
            {
                _app.NotifyScreenshot("!", "滚动截图失败", "没有拼出内容");
                return;
            }

            await DeliverAsync(sheet, forceSave: false);
            await PinAsync(sheet);
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] scroll capture failed: {ex.Message}");
            _app.NotifyScreenshot("!", "滚动截图失败", ex.Message);
        }
        finally
        {
            _app.ShowDrawerAfterCapture();
            _capturing = false;
        }
    }

    /// <summary>Shift+F1 / tray: three seconds to arrange the window before the frame freezes.</summary>
    public async Task CaptureRegionDelayedAsync()
    {
        _app.NotifyScreenshot("⏱", "3 秒后截图", "先把要截的窗口摆好");
        await Task.Delay(3000);
        await CaptureRegionAsync();
    }

    /// <summary>F3: pin whatever image the clipboard currently holds.</summary>
    public async Task PinClipboardAsync()
    {
        ReloadSettings();
        try
        {
            DataPackageView content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Bitmap))
            {
                _app.NotifyScreenshot("?", "剪贴板里没有图片", "先复制一张图，或按 F1 截图");
                return;
            }

            RandomAccessStreamReference reference = await content.GetBitmapAsync();
            using IRandomAccessStreamWithContentType stream = await reference.OpenReadAsync();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            await PinAsync(bitmap);
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] pin clipboard failed: {ex.Message}");
            _app.NotifyScreenshot("!", "贴图失败", ex.Message);
        }
    }

    public void CloseAllPins()
    {
        foreach (PinWindow pin in _pins.ToArray())
        {
            pin.Close();
        }

        _pins.Clear();
    }

    private static async Task<InMemoryRandomAccessStream> EncodePngAsync(SoftwareBitmap bitmap)
    {
        var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        stream.Seek(0);
        return stream;
    }

    private static async Task<byte[]> ReadStreamAsync(IRandomAccessStream stream)
    {
        stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var bytes = new byte[stream.Size];
        await reader.LoadAsync((uint)stream.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }
}
