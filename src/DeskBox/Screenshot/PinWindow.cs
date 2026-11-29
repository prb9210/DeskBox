using System;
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
using Windows.UI;
using WinRT.Interop;

namespace DeskBox.Screenshot;

/// <summary>
/// A pinned screenshot: a borderless top-most window that can be dragged, zoomed
/// with the wheel and closed from its corner button. Deliberately lightweight —
/// no group management, no history; the “最近截图” list owns recall instead.
/// </summary>
internal sealed class PinWindow
{
    private readonly Window _window;
    private readonly AppWindow _appWindow;
    private readonly Image _image;
    private readonly Border _frame;
    private readonly double _scale;
    private int _width;
    private int _height;
    private bool _dragging;
    private Point _dragStart;
    private PointInt32 _windowStart;

    public event EventHandler? Closed;

    public PinWindow(SoftwareBitmapSource source, int pixelWidth, int pixelHeight, double scale)
    {
        _scale = scale <= 0 ? 1 : scale;
        _width = pixelWidth;
        _height = pixelHeight;

        _image = new Image
        {
            Source = source,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var close = new Button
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
        ToolTipService.SetToolTip(close, "关闭");
        close.Click += (_, _) => Close();

        var overlay = new Grid();
        overlay.Children.Add(_image);
        overlay.Children.Add(close);
        overlay.PointerEntered += (_, _) => close.Opacity = 1;
        overlay.PointerExited += (_, _) => close.Opacity = 0;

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

        _frame.PointerPressed += OnPointerPressed;
        _frame.PointerMoved += OnPointerMoved;
        _frame.PointerReleased += OnPointerReleased;
        _frame.PointerWheelChanged += OnPointerWheelChanged;
    }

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

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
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
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        _frame.ReleasePointerCapture(e.Pointer);
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(_frame).Properties.MouseWheelDelta;
        double factor = delta > 0 ? 1.1 : 1 / 1.1;
        var size = _appWindow.Size;
        int width = (int)Math.Round(size.Width * factor);
        int height = (int)Math.Round(size.Height * factor);
        width = Math.Clamp(width, 80, 4000);
        height = Math.Clamp(height, 60, 4000);
        _appWindow.Resize(new SizeInt32(width, height));
        e.Handled = true;
    }
}
