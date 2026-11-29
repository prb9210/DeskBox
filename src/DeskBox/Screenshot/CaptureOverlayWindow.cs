using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DeskBox.Platform;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace DeskBox.Screenshot;

/// <summary>
/// Full-screen capture surface: frozen screen bitmap + dim mask + selection +
/// annotation toolbar. Built entirely in code (no XAML) so the feature can land
/// without touching the settings/XAML contract surface.
///
/// Coordinates: everything the user manipulates is DIP in window space; the
/// source bitmap and the export path are physical pixels. The two are bridged by
/// <see cref="_scale"/> (window rasterisation scale) exactly once, at compose time.
/// </summary>
internal sealed partial class CaptureOverlayWindow
{
    private const double HandleSize = 10;
    private const double ToolbarHeight = 52;

    private readonly ScreenshotService _service;
    private readonly ScreenshotSettings _settings;
    private readonly SoftwareBitmap _source;
    private readonly byte[] _pixels;
    private readonly CaptureBounds _bounds;
    private readonly double _scale;
    private readonly RectInt32? _preselect;

    private readonly Window _window;
    private readonly Grid _root = new();
    private readonly Image _screenImage = new();
    private readonly Canvas _dimLayer = new();
    private readonly Canvas _annotationCanvas = new();
    private readonly Canvas _chrome = new();
    private readonly Button _keySink = new();
    private readonly Rectangle _selectionBorder;
    private readonly List<Rectangle> _handles = new();
    private readonly Border _sizeBadge;
    private readonly TextBlock _sizeText;
    private readonly Border _posBadge;
    private readonly TextBlock _posText;
    private readonly Border _magnifier;
    private readonly Image _magnifierImage;

    private readonly TaskCompletionSource<SoftwareBitmap?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Rect _selection;
    private bool _hasSelection;
    private Point _dragStart;
    private Point _dragOrigin;
    private DragMode _dragMode;
    private ResizeEdge _resizeEdge;
    private DateTime _lastClickAt = DateTime.MinValue;
    private Point _lastClickPoint;
    private Point _cursorPoint;
    private bool _closed;

    private enum DragMode
    {
        None,
        Selecting,
        MovingSelection,
        Resizing,
        Drawing
    }

    [Flags]
    private enum ResizeEdge
    {
        None = 0,
        Left = 1,
        Right = 2,
        Top = 4,
        Bottom = 8
    }

    public CaptureOverlayWindow(
        ScreenshotService service,
        ScreenshotSettings settings,
        SoftwareBitmap source,
        CaptureBounds bounds,
        double scale,
        RectInt32? preselect = null)
    {
        _service = service;
        _settings = settings;
        _source = source;
        _bounds = bounds;
        _preselect = preselect;
        _scale = scale <= 0 ? 1 : scale;
        _pixels = ReadPixels(source);

        _window = new Window();
        _root.Background = new SolidColorBrush(Color.FromArgb(255, 0, 0, 0));

        _screenImage.Stretch = Stretch.Fill;
        _screenImage.Width = bounds.Width / _scale;
        _screenImage.Height = bounds.Height / _scale;
        _screenImage.HorizontalAlignment = HorizontalAlignment.Left;
        _screenImage.VerticalAlignment = VerticalAlignment.Top;
        _screenImage.IsHitTestVisible = false;

        _annotationCanvas.IsHitTestVisible = true;
        _annotationCanvas.HorizontalAlignment = HorizontalAlignment.Left;
        _annotationCanvas.VerticalAlignment = VerticalAlignment.Top;
        _annotationCanvas.Width = 0;
        _annotationCanvas.Height = 0;

        _selectionBorder = new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromArgb(255, 0x35, 0xB6, 0xC9)),
            StrokeThickness = 1.5,
            Fill = null,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };

        for (int i = 0; i < 4; i++)
        {
            var handle = new Rectangle
            {
                Width = HandleSize,
                Height = HandleSize,
                Fill = new SolidColorBrush(Colors.White),
                Stroke = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)),
                StrokeThickness = 1,
                RadiusX = 2,
                RadiusY = 2,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            _handles.Add(handle);
        }

        _sizeBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(230, 26, 30, 36)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 4, 8, 4),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _sizeText = new TextBlock
        {
            FontFamily = new FontFamily("Microsoft YaHei"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.White)
        };
        _sizeBadge.Child = _sizeText;

        _posBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(180, 26, 30, 36)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 3, 7, 3),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _posText = new TextBlock
        {
            FontFamily = new FontFamily("Microsoft YaHei"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255))
        };
        _posBadge.Child = _posText;

        _magnifierImage = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        _magnifier = new Border
        {
            Width = 168,
            Height = 168,
            Background = new SolidColorBrush(Color.FromArgb(230, 26, 30, 36)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _magnifierImage,
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, 168, 168) }
        };

        _root.Children.Add(_screenImage);
        _root.Children.Add(_annotationCanvas);
        _root.Children.Add(_dimLayer);
        _root.Children.Add(_chrome);

        _chrome.Children.Add(_selectionBorder);
        foreach (Rectangle handle in _handles)
        {
            _chrome.Children.Add(handle);
        }

        _chrome.Children.Add(_sizeBadge);
        _chrome.Children.Add(_posBadge);
        _chrome.Children.Add(_magnifier);

        _dimLayer.IsHitTestVisible = false;
        _dimLayer.HorizontalAlignment = HorizontalAlignment.Left;
        _dimLayer.VerticalAlignment = VerticalAlignment.Top;

        // The chrome canvas itself must be hit-testable or its children (toolbar,
        // buttons) never see the pointer; an empty Canvas has no background and
        // therefore still passes clicks on empty space through to the root.
        _chrome.IsHitTestVisible = true;
        _dimLayer.Width = bounds.Width / _scale;
        _dimLayer.Height = bounds.Height / _scale;

        // Keyboard focus needs a Control; a 1×1 invisible Button is the least
        // invasive sink (Grid has no Focus on every SDK we ship to).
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
        _root.Children.Add(_keySink);

        _root.PointerPressed += OnPointerPressed;
        _root.PointerMoved += OnPointerMoved;
        _root.PointerReleased += OnPointerReleased;
        _root.Loaded += OnLoaded;

        _window.Content = _root;
        ConfigureWindow();
        BuildToolbar();
    }

    public Task<SoftwareBitmap?> Result => _completion.Task;

    /// <summary>True when the user pressed the save button, so the service saves even if the automatic toggle is off.</summary>
    public bool SaveRequested { get; private set; }

    private void ConfigureWindow()
    {
        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(_window);
            Microsoft.UI.WindowId id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            AppWindow appWindow = AppWindow.GetFromWindowId(id);
            appWindow.MoveAndResize(new RectInt32(_bounds.X, _bounds.Y, _bounds.Width, _bounds.Height));
            if (appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsAlwaysOnTop = true;
                presenter.IsResizable = false;
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
            }

            // Keep the capture surface out of Alt+Tab / the taskbar.
            int style = Win32Helper.GetWindowLong(hwnd, Win32Helper.GWL_EXSTYLE);
            _ = Win32Helper.SetWindowLong(hwnd, Win32Helper.GWL_EXSTYLE, style | Win32Helper.WS_EX_TOOLWINDOW);

        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] overlay window setup failed: {ex.Message}");
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(_source);
            _screenImage.Source = source;
            _magnifierImage.Source = source;
            _magnifierImage.Width = _bounds.Width / _scale;
            _magnifierImage.Height = _bounds.Height / _scale;
            ApplyPreselect();
            _keySink.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] overlay image failed: {ex.Message}");
            Finish(null);
        }
    }

    /// <summary>Editing a pin: start with its on-screen rect already selected.</summary>
    private void ApplyPreselect()
    {
        if (_preselect is not RectInt32 rect)
        {
            return;
        }

        double left = Math.Clamp(rect.X - _bounds.X, 0, _bounds.Width) / _scale;
        double top = Math.Clamp(rect.Y - _bounds.Y, 0, _bounds.Height) / _scale;
        double right = Math.Clamp(rect.X - _bounds.X + rect.Width, 0, _bounds.Width) / _scale;
        double bottom = Math.Clamp(rect.Y - _bounds.Y + rect.Height, 0, _bounds.Height) / _scale;
        if (right - left < 8 || bottom - top < 8)
        {
            return;
        }

        _selection = new Rect(left, top, right - left, bottom - top);
        _hasSelection = true;
        UpdateChromeForTool();
        PositionToolbar();
        PositionHandles();
        UpdateReadouts();
        RebuildDim();
    }

    /// <summary>The confirmed selection in physical screen pixels (scroll capture needs it).</summary>
    public RectInt32 SelectedPhysicalRect => new(
        _bounds.X + (int)Math.Round(_selection.X * _scale),
        _bounds.Y + (int)Math.Round(_selection.Y * _scale),
        Math.Max(1, (int)Math.Round(_selection.Width * _scale)),
        Math.Max(1, (int)Math.Round(_selection.Height * _scale)));

    public void Show()
    {
        _window.Activate();
        try
        {
            _window.AppWindow?.Show();
        }
        catch
        {
            // Activate is enough on older Windows App SDK builds.
        }
    }

    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        try
        {
            _window.Close();
        }
        catch
        {
            // already gone
        }
    }

    private void Finish(SoftwareBitmap? bitmap)
    {
        _completion.TrySetResult(bitmap);
        Close();
    }

    private static byte[] ReadPixels(SoftwareBitmap bitmap)
    {
        var buffer = new Windows.Storage.Streams.Buffer((uint)(bitmap.PixelWidth * bitmap.PixelHeight * 4));
        bitmap.CopyToBuffer(buffer);
        var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer);
        var bytes = new byte[buffer.Length];
        reader.ReadBytes(bytes);
        return bytes;
    }

    // ---------------------------------------------------------------- pointer

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsInsideToolbar(e.OriginalSource as DependencyObject))
        {
            return;
        }

        Point point = e.GetCurrentPoint(_root).Position;
        _ = _root.CapturePointer(e.Pointer);

        if (!_hasSelection || _selection.Width < 2 || _selection.Height < 2)
        {
            BeginSelection(point);
            return;
        }

        ResizeEdge edge = HitResizeEdge(point);
        if (edge != ResizeEdge.None)
        {
            _dragMode = DragMode.Resizing;
            _resizeEdge = edge;
            _dragStart = point;
            _selectionStartSnapshot = _selection;
            ShowMagnifier(point);
            return;
        }

        if (!_selection.Contains(point))
        {
            BeginSelection(point);
            return;
        }

        // Alt+click picks the colour under the cursor (Snipaste's eyedropper habit).
        bool alt = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) &
                    Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        if (alt)
        {
            Color picked = SampleColor(point);
            SetColor($"#{picked.R:X2}{picked.G:X2}{picked.B:X2}");
            _dragMode = DragMode.None;
            return;
        }

        if (_tool == ScreenshotTool.None)
        {
            _dragMode = DragMode.MovingSelection;
            _dragOrigin = point;
            _selectionStartSnapshot = _selection;
            return;
        }

        if (_tool == ScreenshotTool.Text)
        {
            BeginTextAnnotation(point);
            return;
        }

        _dragMode = DragMode.Drawing;
        BeginAnnotation(point);
    }

    private Rect _selectionStartSnapshot;

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        Point point = e.GetCurrentPoint(_root).Position;
        _cursorPoint = point;
        if (_hasSelection)
        {
            ShowMagnifier(point);
            UpdateReadouts();
        }

        switch (_dragMode)
        {
            case DragMode.Selecting:
                SelectFrom(_dragStart, point);
                break;

            case DragMode.MovingSelection:
                MoveSelection(point);
                break;

            case DragMode.Resizing:
                ResizeSelection(point);
                break;

            case DragMode.Drawing:
                UpdateAnnotation(point);
                break;
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        Point point = e.GetCurrentPoint(_root).Position;
        _root.ReleasePointerCapture(e.Pointer);

        if (_dragMode == DragMode.Selecting)
        {
            if (_selection.Width < 4 || _selection.Height < 4)
            {
                TrySelectWindowOrFullScreen(point);
            }
        }
        else if (_dragMode == DragMode.Drawing)
        {
            CommitAnnotation(point);
        }

        _dragMode = DragMode.None;
        HideMagnifier();
        UpdateChromeForTool();
        _keySink.Focus(FocusState.Programmatic);
    }

    private void BeginSelection(Point point)
    {
        _dragMode = DragMode.Selecting;
        _dragStart = point;
        _tool = ScreenshotTool.None;
        _hasSelection = false;
        _selection = new Rect(point.X, point.Y, 0, 0);
        _annotationCanvas.Children.Clear();
        _items.Clear();
        _redo.Clear();
        UpdateSelectionVisuals();
        UpdateChromeForTool();
    }

    private void SelectFrom(Point start, Point current)
    {
        double x = Math.Min(start.X, current.X);
        double y = Math.Min(start.Y, current.Y);
        double width = Math.Abs(current.X - start.X);
        double height = Math.Abs(current.Y - start.Y);
        _selection = new Rect(x, y, width, height);
        _hasSelection = width >= 1 && height >= 1;
        UpdateSelectionVisuals();
    }

    private void MoveSelection(Point point)
    {
        double dx = point.X - _dragOrigin.X;
        double dy = point.Y - _dragOrigin.Y;
        double maxX = (_bounds.Width / _scale) - _selectionStartSnapshot.Width;
        double maxY = (_bounds.Height / _scale) - _selectionStartSnapshot.Height;
        double x = Math.Clamp(_selectionStartSnapshot.X + dx, 0, Math.Max(0, maxX));
        double y = Math.Clamp(_selectionStartSnapshot.Y + dy, 0, Math.Max(0, maxY));
        _selection = new Rect(x, y, _selectionStartSnapshot.Width, _selectionStartSnapshot.Height);
        UpdateSelectionVisuals();
    }

    private void ResizeSelection(Point point)
    {
        Rect snapshot = _selectionStartSnapshot;
        double left = snapshot.Left;
        double top = snapshot.Top;
        double right = snapshot.Right;
        double bottom = snapshot.Bottom;
        double maxWidth = _bounds.Width / _scale;
        double maxHeight = _bounds.Height / _scale;

        if ((_resizeEdge & ResizeEdge.Left) != 0)
        {
            left = Math.Clamp(point.X, 0, right - 2);
        }

        if ((_resizeEdge & ResizeEdge.Right) != 0)
        {
            right = Math.Clamp(point.X, left + 2, maxWidth);
        }

        if ((_resizeEdge & ResizeEdge.Top) != 0)
        {
            top = Math.Clamp(point.Y, 0, bottom - 2);
        }

        if ((_resizeEdge & ResizeEdge.Bottom) != 0)
        {
            bottom = Math.Clamp(point.Y, top + 2, maxHeight);
        }

        _selection = new Rect(left, top, right - left, bottom - top);
        UpdateSelectionVisuals();
    }

    private ResizeEdge HitResizeEdge(Point point)
    {
        const double tolerance = 7;
        var edges = ResizeEdge.None;
        if (Math.Abs(point.X - _selection.Left) <= tolerance)
        {
            edges |= ResizeEdge.Left;
        }
        else if (Math.Abs(point.X - _selection.Right) <= tolerance)
        {
            edges |= ResizeEdge.Right;
        }

        if (Math.Abs(point.Y - _selection.Top) <= tolerance)
        {
            edges |= ResizeEdge.Top;
        }
        else if (Math.Abs(point.Y - _selection.Bottom) <= tolerance)
        {
            edges |= ResizeEdge.Bottom;
        }

        bool insideX = point.X >= _selection.Left - tolerance && point.X <= _selection.Right + tolerance;
        bool insideY = point.Y >= _selection.Top - tolerance && point.Y <= _selection.Bottom + tolerance;
        return insideX && insideY ? edges : ResizeEdge.None;
    }

    private void TrySelectWindowOrFullScreen(Point point)
    {
        DateTime now = DateTime.UtcNow;
        bool doubleClick = (now - _lastClickAt).TotalMilliseconds < 420 &&
                           Math.Abs(point.X - _lastClickPoint.X) < 6 &&
                           Math.Abs(point.Y - _lastClickPoint.Y) < 6;
        _lastClickAt = now;
        _lastClickPoint = point;

        if (doubleClick)
        {
            SelectFullScreen();
            return;
        }

        int screenX = _bounds.X + (int)Math.Round(point.X * _scale);
        int screenY = _bounds.Y + (int)Math.Round(point.Y * _scale);
        if (ScreenCapture.TryGetWindowBoundsAt(screenX, screenY, out CaptureBounds window))
        {
            var rect = new Rect(
                (window.X - _bounds.X) / _scale,
                (window.Y - _bounds.Y) / _scale,
                window.Width / _scale,
                window.Height / _scale);
            _selection = ClampToScreen(rect);
            _hasSelection = true;
            UpdateSelectionVisuals();
            return;
        }

        SelectFullScreen();
    }

    private void SelectFullScreen()
    {
        _selection = ClampToScreen(new Rect(0, 0, _bounds.Width / _scale, _bounds.Height / _scale));
        _hasSelection = true;
        UpdateSelectionVisuals();
    }

    private Rect ClampToScreen(Rect rect)
    {
        double maxWidth = _bounds.Width / _scale;
        double maxHeight = _bounds.Height / _scale;
        double width = Math.Min(rect.Width, maxWidth);
        double height = Math.Min(rect.Height, maxHeight);
        double x = Math.Clamp(rect.X, 0, Math.Max(0, maxWidth - width));
        double y = Math.Clamp(rect.Y, 0, Math.Max(0, maxHeight - height));
        return new Rect(x, y, width, height);
    }

    private void UpdateSelectionVisuals()
    {
        if (!_hasSelection || _selection.Width < 1 || _selection.Height < 1)
        {
            _selectionBorder.Visibility = Visibility.Collapsed;
            foreach (Rectangle handle in _handles)
            {
                handle.Visibility = Visibility.Collapsed;
            }

            _sizeBadge.Visibility = Visibility.Collapsed;
            _posBadge.Visibility = Visibility.Collapsed;
            _annotationCanvas.Width = 0;
            _annotationCanvas.Height = 0;
            RebuildDim();
            return;
        }

        _selectionBorder.Visibility = Visibility.Visible;
        Canvas.SetLeft(_selectionBorder, _selection.X);
        Canvas.SetTop(_selectionBorder, _selection.Y);
        _selectionBorder.Width = _selection.Width;
        _selectionBorder.Height = _selection.Height;

        PositionHandles();
        RebuildDim();
        LayoutAnnotationLayer();

        _sizeBadge.Visibility = Visibility.Visible;
        Canvas.SetLeft(_sizeBadge, Math.Max(4, _selection.Right - 172));
        Canvas.SetTop(_sizeBadge, Math.Max(4, _selection.Top - 32));
        _posBadge.Visibility = Visibility.Visible;
        Canvas.SetLeft(_posBadge, Math.Max(4, _selection.Left));
        Canvas.SetTop(_posBadge, Math.Min((_bounds.Height / _scale) - 26, _selection.Bottom + 6));

        UpdateReadouts();
        PositionToolbar();
    }

    private void PositionHandles()
    {
        double[] xs = [_selection.Left, _selection.Left + (_selection.Width / 2), _selection.Right];
        double[] ys = [_selection.Top, _selection.Top + (_selection.Height / 2), _selection.Bottom];
        int index = 0;
        for (int row = 0; row < 3; row += 2)
        {
            for (int col = 0; col < 3; col += 2)
            {
                Rectangle handle = _handles[index++];
                handle.Visibility = Visibility.Visible;
                Canvas.SetLeft(handle, xs[col] - (HandleSize / 2));
                Canvas.SetTop(handle, ys[row] - (HandleSize / 2));
            }
        }
    }

    private void UpdateReadouts()
    {
        int width = Math.Max(0, (int)Math.Round(_selection.Width * _scale));
        int height = Math.Max(0, (int)Math.Round(_selection.Height * _scale));
        _sizeText.Text = $"宽 {width} × 高 {height} px";
        int x = (int)Math.Round((_bounds.X + (_selection.X * _scale)));
        int y = (int)Math.Round((_bounds.Y + (_selection.Y * _scale)));
        Color sample = SampleColor(_cursorPoint);
        _posText.Text = $"x {x} · y {y} · #{sample.R:X2}{sample.G:X2}{sample.B:X2}";
    }

    /// <summary>Colour under a DIP point, straight from the frozen frame (never a second GDI grab).</summary>
    private Color SampleColor(Point dip)
    {
        int width = _source.PixelWidth;
        int height = _source.PixelHeight;
        int x = Math.Clamp((int)Math.Round(dip.X * _scale), 0, Math.Max(0, width - 1));
        int y = Math.Clamp((int)Math.Round(dip.Y * _scale), 0, Math.Max(0, height - 1));
        int index = ((y * width) + x) * 4;
        if (index < 0 || index + 3 >= _pixels.Length)
        {
            return Color.FromArgb(255, 0, 0, 0);
        }

        return Color.FromArgb(255, _pixels[index + 2], _pixels[index + 1], _pixels[index]);
    }

    private void RebuildDim()
    {
        _dimLayer.Children.Clear();
        var brush = new SolidColorBrush(Color.FromArgb(132, 0, 0, 0));
        double screenWidth = _bounds.Width / _scale;
        double screenHeight = _bounds.Height / _scale;
        if (!_hasSelection)
        {
            _dimLayer.Children.Add(new Rectangle { Width = screenWidth, Height = screenHeight, Fill = brush });
            return;
        }

        AddDim(0, 0, screenWidth, _selection.Top, brush);
        AddDim(0, _selection.Bottom, screenWidth, screenHeight - _selection.Bottom, brush);
        AddDim(0, _selection.Top, _selection.Left, _selection.Height, brush);
        AddDim(_selection.Right, _selection.Top, screenWidth - _selection.Right, _selection.Height, brush);
    }

    private void AddDim(double x, double y, double width, double height, Brush brush)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var rect = new Rectangle { Width = width, Height = height, Fill = brush };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        _dimLayer.Children.Add(rect);
    }

    private void LayoutAnnotationLayer()
    {
        _annotationCanvas.Width = _selection.Width;
        _annotationCanvas.Height = _selection.Height;
        _annotationCanvas.Margin = new Thickness(_selection.X, _selection.Y, 0, 0);
        _annotationCanvas.Clip = new RectangleGeometry { Rect = new Rect(0, 0, _selection.Width, _selection.Height) };
    }

    // -------------------------------------------------------------- magnifier

    private void ShowMagnifier(Point point)
    {
        if (!_hasSelection || _selection.Width < 1)
        {
            return;
        }

        const double size = 168;
        const double zoom = 6;
        double screenWidth = _bounds.Width / _scale;
        double screenHeight = _bounds.Height / _scale;

        _magnifier.Visibility = Visibility.Visible;
        double left = point.X + 22;
        if (left + size > screenWidth - 8)
        {
            left = point.X - size - 22;
        }

        double top = point.Y + 22;
        if (top + size > screenHeight - 8)
        {
            top = point.Y - size - 22;
        }

        Canvas.SetLeft(_magnifier, Math.Clamp(left, 8, Math.Max(8, screenWidth - size - 8)));
        Canvas.SetTop(_magnifier, Math.Clamp(top, 8, Math.Max(8, screenHeight - size - 8)));

        var transform = new TransformGroup();
        transform.Children.Add(new ScaleTransform { ScaleX = zoom, ScaleY = zoom, CenterX = 0, CenterY = 0 });
        transform.Children.Add(new TranslateTransform
        {
            X = -(point.X * zoom) + (size / 2),
            Y = -(point.Y * zoom) + (size / 2)
        });
        _magnifierImage.RenderTransform = transform;
        _magnifierImage.RenderTransformOrigin = new Point(0, 0);
    }

    private void HideMagnifier() => _magnifier.Visibility = Visibility.Collapsed;

    private bool IsInsideToolbar(DependencyObject? source)
    {
        if (_toolbar is null)
        {
            return false;
        }

        DependencyObject? current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, _toolbar))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    // --------------------------------------------------------------- keyboard

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool control = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) &
                        Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

        switch (e.Key)
        {
            case VirtualKey.Escape:
                if (_tool != ScreenshotTool.None)
                {
                    SetTool(ScreenshotTool.None);
                }
                else
                {
                    Finish(null);
                }

                e.Handled = true;
                break;

            case VirtualKey.Enter:
                _ = CompleteAsync(pin: false);
                e.Handled = true;
                break;

            case VirtualKey.Z when control:
                Undo();
                e.Handled = true;
                break;

            case VirtualKey.Y when control:
                Redo();
                e.Handled = true;
                break;

            case VirtualKey.R when !control:
                SetTool(ScreenshotTool.Rectangle);
                e.Handled = true;
                break;

            case VirtualKey.O when !control:
                SetTool(ScreenshotTool.Ellipse);
                e.Handled = true;
                break;

            case VirtualKey.A when !control:
                SetTool(ScreenshotTool.Arrow);
                e.Handled = true;
                break;

            case VirtualKey.P when !control:
                SetTool(ScreenshotTool.Pen);
                e.Handled = true;
                break;

            case VirtualKey.T when !control:
                SetTool(ScreenshotTool.Text);
                e.Handled = true;
                break;

            case VirtualKey.M when !control:
                SetTool(ScreenshotTool.Mosaic);
                e.Handled = true;
                break;

            case VirtualKey.F3:
                _ = CompleteAsync(pin: true);
                e.Handled = true;
                break;
        }
    }

    private async Task CompleteAsync(bool pin)
    {
        if (!_hasSelection || _selection.Width < 2 || _selection.Height < 2)
        {
            return;
        }

        SoftwareBitmap? bitmap = await ComposeAsync();
        if (bitmap is null)
        {
            Finish(null);
            return;
        }

        if (pin)
        {
            bool keepOpen = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) &
                             Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
            await _service.PinAsync(bitmap);
            if (keepOpen)
            {
                return;
            }

            Finish(null);
            return;
        }

        Finish(bitmap);
    }

    private void Cancel() => Finish(null);
}
