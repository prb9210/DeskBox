using System;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;

namespace DeskBox.Platform;

/// <summary>Virtual-screen rectangle in physical pixels (may start at a negative X/Y when monitors sit left of the primary).</summary>
internal readonly record struct CaptureBounds(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// GDI screen capture and window hit-testing for the screenshot tool.
///
/// Kept in <c>DeskBox.Platform</c> on purpose: module-boundary tests only allow
/// native declarations and file mutation here. Everything is physical pixels;
/// DIP conversion happens in the caller, which knows the window's rasterization
/// scale. The old drawer screenshot shelled out to PowerShell + System.Drawing
/// (AOT forbids System.Drawing); this is the same GDI path minus the process
/// startup, so a 4K frame lands in ~20 ms instead of ~1 s.
/// </summary>
internal static class ScreenCapture
{
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const int DIB_RGB_COLORS = 0;

    private const uint GA_ROOT = 2;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    /// <summary>Rectangle covering every monitor. Falls back to the primary display when the virtual metrics look broken.</summary>
    public static CaptureBounds GetVirtualScreenBounds()
    {
        int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (width <= 0 || height <= 0)
        {
            x = 0;
            y = 0;
            width = GetSystemMetrics(SM_CXSCREEN);
            height = GetSystemMetrics(SM_CYSCREEN);
        }

        return new CaptureBounds(x, y, width, height);
    }

    /// <summary>
    /// Copies the whole virtual screen into a Bgra8 <see cref="SoftwareBitmap"/>.
    /// Returns null when GDI refuses (locked session, DRM surface, out of memory);
    /// callers surface that as a气泡提示 instead of throwing.
    /// </summary>
    public static SoftwareBitmap? CaptureVirtualScreen(out CaptureBounds bounds)
    {
        bounds = GetVirtualScreenBounds();
        if (bounds.IsEmpty)
        {
            return null;
        }

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memoryDc = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        IntPtr previous = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                return null;
            }

            memoryDc = CreateCompatibleDC(screenDc);
            if (memoryDc == IntPtr.Zero)
            {
                return null;
            }

            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = bounds.Width,
                    biHeight = -bounds.Height, // top-down rows, matching SoftwareBitmap
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            dib = CreateDIBSection(screenDc, ref info, DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            previous = SelectObject(memoryDc, dib);
            if (!BitBlt(memoryDc, 0, 0, bounds.Width, bounds.Height, screenDc, bounds.X, bounds.Y, SRCCOPY | CAPTUREBLT))
            {
                return null;
            }

            int byteCount = checked(bounds.Width * bounds.Height * 4);
            byte[] pixels = new byte[byteCount];
            Marshal.Copy(bits, pixels, 0, byteCount);

            var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, bounds.Width, bounds.Height, BitmapAlphaMode.Ignore);
            bitmap.CopyFromBuffer(CryptographicBuffer.CreateFromByteArray(pixels));
            return bitmap;
        }
        catch (Exception ex)
        {
            App.Log($"[ScreenCapture] capture failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (memoryDc != IntPtr.Zero && previous != IntPtr.Zero)
            {
                _ = SelectObject(memoryDc, previous);
            }

            if (dib != IntPtr.Zero)
            {
                _ = DeleteObject(dib);
            }

            if (memoryDc != IntPtr.Zero)
            {
                _ = DeleteDC(memoryDc);
            }

            if (screenDc != IntPtr.Zero)
            {
                _ = ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    /// <summary>
    /// DPI scale of the monitor nearest to a physical point (1.0 when the query
    /// fails). The overlay spans monitors; mixed-DPI setups use the scale of the
    /// monitor under the virtual screen's top-left corner.
    /// </summary>
    public static double GetScaleAt(int screenX, int screenY)
    {
        try
        {
            IntPtr monitor = MonitorFromPoint(new POINT { X = screenX, Y = screenY }, 2);
            if (monitor != IntPtr.Zero &&
                GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 &&
                dpiX > 0)
            {
                return dpiX / 96.0;
            }

            uint systemDpi = GetDpiForSystem();
            if (systemDpi > 0)
            {
                return systemDpi / 96.0;
            }
        }
        catch
        {
            // fall through
        }

        return 1.0;
    }

    /// <summary>
    /// Top-level window under a physical screen point, using DWM's extended frame
    /// bounds so the shot matches what the user sees (no invisible resize border).
    /// Returns false for the desktop/shell or an invalid window.
    /// </summary>
    public static bool TryGetWindowBoundsAt(int screenX, int screenY, out CaptureBounds bounds)
    {
        bounds = default;
        try
        {
            IntPtr window = WindowFromPoint(new POINT { X = screenX, Y = screenY });
            if (window == IntPtr.Zero)
            {
                return false;
            }

            IntPtr root = GetAncestor(window, GA_ROOT);
            if (root != IntPtr.Zero)
            {
                window = root;
            }

            if (!IsWindowVisible(window) || IsIconic(window))
            {
                return false;
            }

            RECT rect;
            if (DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) != 0)
            {
                if (!GetWindowRect(window, out rect))
                {
                    return false;
                }
            }

            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width < 8 || height < 8)
            {
                return false;
            }

            bounds = new CaptureBounds(rect.Left, rect.Top, width, height);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out RECT rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out RECT value, int size);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO info, int usage, out IntPtr bits, IntPtr section, int offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint rop);
}
