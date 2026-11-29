using System;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using DeskBox.Platform;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace DeskBox.Screenshot;

/// <summary>
/// A pinned screenshot: a borderless top-most window that can be dragged, zoomed
/// with the wheel, annotated again (double-click), grouped (Ctrl+G) and made
/// click-through (Ctrl+T). Copy/save shortcuts mirror the capture toolbar so the
/// muscle memory carries over.
/// </summary>
internal sealed class PinWindow
{
    private readonly ScreenshotService _service;
    private readonly Window _window;
    private readonly AppWindow _appWindow;
    private readonly SoftwareBitmapSource _source;
    private readonly Image _image;
    private readonly Border _frame;
    private readonly Border _groupRing;
    private readonly Button _close;
    private readonly Button _keySink = new();
    private readonly double _scale;

    private SoftwareBitmap _bitmap;
    private int _width;
    private int _height;
    private bool _dragging;
    private bool _clickThrough;
    private Point _dragStart;
    private PointInt32 _windowStart;

    public event EventHandler? Closed;

    public PinWindow(ScreenshotService service, SoftwareBitmapSource source, SoftwareBitmap bitmap, double scale)
    {
        _service = service;
        _source = source;
        _bitmap = bitmap;
        _scale = scale <= 0 ? 1 : scale;
        _width = bitmap.PixelWidth;
        _height = bitmap.PixelHeight;

        _image = new Image
        {
            Source = source,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _close = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            Content = new TextBlock { Text = "✕", FontSize = 11, Foreground = new SolidColorBrush(Colors.White) },
            Background = new SolidColorBrush(Color.FromArgb(170, 20, 24, 28)),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            Opacity = 0
        };
        ToolTipService.SetToolTip(_close, "关闭（Esc）");
        _close.Click += (_, _) => Close();

        var overlay = new Grid();
        overlay.Children.Add(_image);
        overlay.Children.Add(_close);
        overlay.PointerEntered += (_, _) => _close.Opacity = 1;
        overlay.PointerExited += (_, _) => _close.Opacity = 0;

        _groupRing = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x35, 0xB6, 0xC9)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(2),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        overlay.Children.Add(_groupRing);

        _frame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromArgb(255, 20, 24, 28)),
            Child = overlay
        };

        _window = new Window { Content = _frame };
        _window.Closed += (_, _) => Closed?.Invoke(this, EventArgs.Empty);

        IntPtr hwnd = WindowNative.GetWindowHandle(_window);
        Microsoft.UI.WindowId id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(id);
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
        }

        int exStyle = Win32Helper.GetWindowLong(hwnd, Win32Helper.GWL_EXSTYLE);
        _ = Win32Helper.SetWindowLong(hwnd, Win32Helper.GWL_EXSTYLE, exStyle | Win32Helper.WS_EX_TOOLWINDOW);

        var work = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary).WorkArea;

        double width = Math.Max(80, _width / _scale);
        double height = Math.Max(60, _height / _scale);
        double maxWidth = work.Width * 0.7;
        double maxHeight = work.Height * 0.7;
        double factor = Math.Min(1.0, Math.Min(maxWidth / width, maxHeight / height));
        var size = new SizeInt32
        {
            Width = Math.Max(80, (int)Math.Round(width * factor)),
            Height = Math.Max(60, (int)Math.Round(height * factor))
        };
        int x = work.X + ((work.Width - size.Width) / 2);
        int y = work.Y + ((work.Height - size.Height) / 2);
        _appWindow.MoveAndResize(new RectInt32(x, y, size.Width, size.Height));

        // Keyboard needs a Control: a 1×1 transparent button is the smallest sink.
        _keySink.Width = 1;
        _keySink.Height = 1;
        _keySink.Opacity = 0;
        _keySink.IsTabStop = true;
        _keySink.Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        _keySink.BorderThickness = new Thickness(0);
        _keySink.Padding = new Thickness(0);
        _keySink.HorizontalAlignment = HorizontalAlignment.Left;
        _keySink.VerticalAlignment = VerticalAlignment.Top;
        _keySink.KeyDown += OnKeyDown;
        overlay.Children.Add(_keySink);

        _frame.PointerPressed += OnPointerPressed;
        _frame.PointerMoved += OnPointerMoved;
        _frame.PointerReleased += OnPointerReleased;
        _frame.PointerWheelChanged += OnPointerWheelChanged;
        _frame.DoubleTapped += (_, args) =>
        {
            args.Handled = true;
            _ = _service.AnnotatePinAsync(this);
        };
        _window.Activated += (_, _) => _keySink.Focus(FocusState.Programmatic);
    }

    public int GroupId { get; private set; }

    public SoftwareBitmap Bitmap => _bitmap;

    public double Scale => _scale;

    public RectInt32 ScreenRect => new(
        _appWindow.Position.X,
        _appWindow.Position.Y,
        _appWindow.Size.Width,
        _appWindow.Size.Height);

    public void Show()
    {
        _window.Activate();
    }

    public void Close()
    {
        try
        {
            _window.Close();
        }
        catch
        {
            // already closed
        }
    }

    /// <summary>Swap in a freshly annotated bitmap without losing position or zoom.</summary>
    public async Task ReplaceImageAsync(SoftwareBitmap bitmap)
    {
        _bitmap = bitmap;
        _width = bitmap.PixelWidth;
        _height = bitmap.PixelHeight;
        await _source.SetBitmapAsync(bitmap);
    }

    /// <summary>
    /// Strip the 1 px frame and the hover-only close button before a re-capture, so
    /// the annotation base is the image itself rather than a picture of the window.
    /// </summary>
    public void PrepareForCapture()
    {
        _frame.BorderThickness = new Thickness(0);
        _close.Opacity = 0;
        _groupRing.Visibility = Visibility.Collapsed;
    }

    public void RestoreAfterCapture()
    {
        _frame.BorderThickness = new Thickness(1);
        _groupRing.Visibility = GroupId == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void MoveBy(int dx, int dy)
    {
        PointInt32 position = _appWindow.Position;
        _appWindow.Move(new PointInt32(position.X + dx, position.Y + dy));
    }

    public void ToggleGroup()
    {
        GroupId = GroupId == 0 ? 1 : 0;
        _groupRing.Visibility = GroupId == 0 ? Visibility.Collapsed : Visibility.Visible;
        _service.NotifyScreenshot("⧉", GroupId == 0 ? "已移出贴图组" : "已加入贴图组", "拖动这张会带走同组贴图");
    }

    public void SetClickThrough(bool on)
    {
        _clickThrough = on;
        IntPtr hwnd = WindowNative.GetWindowHandle(_window);
        int style = Win32Helper.GetWindowLong(hwnd, Win32Helper.GWL_EXSTYLE);
        style = on ? style | Win32Helper.WS_EX_TRANSPARENT : style & ~Win32Helper.WS_EX_TRANSPARENT;
        _ = Win32Helper.SetWindowLong(hwnd, Win32Helper.GWL_EXSTYLE, style);
        _service.NotifyScreenshot("◎", on ? "贴图已穿透" : "贴图可点击", on ? "托盘菜单可一键恢复" : string.Empty);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_clickThrough)
        {
            return;
        }

        _keySink.Focus(FocusState.Programmatic);
        Point point = e.GetCurrentPoint(_frame).Position;
        _dragging = true;
        _dragStart = point;
        _windowStart = _appWindow.Position;
        _frame.CapturePointer(e.Pointer);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        Point point = e.GetCurrentPoint(_frame).Position;
        int dx = (int)Math.Round((point.X - _dragStart.X) * _scale);
        int dy = (int)Math.Round((point.Y - _dragStart.Y) * _scale);
        _appWindow.Move(new PointInt32(_windowStart.X + dx, _windowStart.Y + dy));
        _service.MoveGroup(this, dx, dy);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        _frame.ReleasePointerCapture(e.Pointer);
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(_frame).Properties.MouseWheelDelta;
        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            // Ctrl+wheel = opacity, the way Snipaste lets you fade a reference image.
            double opacity = Math.Clamp(_frame.Opacity + (delta > 0 ? 0.1 : -0.1), 0.25, 1.0);
            _frame.Opacity = opacity;
        }
        else
        {
            ApplyZoom(delta > 0 ? 1.1 : 1 / 1.1);
        }

        e.Handled = true;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool control = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) &
                        Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

        switch (e.Key)
        {
            case VirtualKey.Escape:
                Close();
                break;
            case VirtualKey.C when control:
                _ = _service.CopyBitmapAsync(_bitmap);
                break;
            case VirtualKey.S when control:
                _ = _service.SaveToStagingAsync(_bitmap);
                break;
            case VirtualKey.T when control:
                SetClickThrough(!_clickThrough);
                break;
            case VirtualKey.G when control:
                ToggleGroup();
                break;
            case VirtualKey.Number0 when control:
                ResetZoom();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void ApplyZoom(double factor)
    {
        var size = _appWindow.Size;
        int width = (int)Math.Round(size.Width * factor);
        int height = (int)Math.Round(size.Height * factor);
        width = Math.Clamp(width, 80, 4000);
        height = Math.Clamp(height, 60, 4000);
        _appWindow.Resize(new SizeInt32(width, height));
    }

    private void ResetZoom()
    {
        var work = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        double width = Math.Max(80, _width / _scale);
        double height = Math.Max(60, _height / _scale);
        double factor = Math.Min(1.0, Math.Min(work.Width * 0.7 / width, work.Height * 0.7 / height));
        _appWindow.Resize(new SizeInt32(
            Math.Max(80, (int)Math.Round(width * factor)),
            Math.Max(60, (int)Math.Round(height * factor))));
    }
}
