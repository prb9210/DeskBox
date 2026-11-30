using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;
using Windows.UI;

namespace DeskBox.Screenshot;

internal sealed partial class CaptureOverlayWindow
{
    private readonly List<AnnotationItem> _items = new();
    private readonly List<AnnotationItem> _redo = new();
    private readonly Dictionary<ScreenshotTool, Button> _toolButtons = new();

    private Border? _toolbar;
    private StackPanel? _toolbarPanel;
    private Border? _propsBar;
    private readonly Dictionary<string, Button> _colorButtons = new();
    private readonly Dictionary<double, Button> _widthButtons = new();
    private ScreenshotTool _tool = ScreenshotTool.None;
    private AnnotationItem? _draft;
    private TextBox? _textEditor;

    // ----------------------------------------------------------------- toolbar

    private void BuildToolbar()
    {
        _toolbarPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };

        AddToolButton(ScreenshotTool.Rectangle, "rect", "矩形 R");
        AddToolButton(ScreenshotTool.Ellipse, "ellipse", "椭圆 O");
        AddToolButton(ScreenshotTool.Arrow, "arrow", "箭头 A");
        AddToolButton(ScreenshotTool.Pen, "pen", "画笔 P");
        AddToolButton(ScreenshotTool.Text, "text", "文字 T");
        AddToolButton(ScreenshotTool.Mosaic, "mosaic", "马赛克 M");
        _toolbarPanel.Children.Add(Separator());
        _toolbarPanel.Children.Add(MakeButton("undo", "撤销 Ctrl+Z", (_, _) => Undo()));
        _toolbarPanel.Children.Add(MakeButton("redo", "重做 Ctrl+Y", (_, _) => Redo()));
        _toolbarPanel.Children.Add(Separator());
        _toolbarPanel.Children.Add(MakeButton("copy", "复制（默认）", async (_, _) => await CompleteAsync(pin: false)));
        _toolbarPanel.Children.Add(MakeButton("save", "保存到 _暂存", async (_, _) => await SaveAndCloseAsync()));
        _toolbarPanel.Children.Add(MakeButton("pin", "钉在桌面 F3（Shift：钉住不退出）", async (_, _) => await CompleteAsync(pin: true), accent: true));
        _toolbarPanel.Children.Add(Separator());
        _toolbarPanel.Children.Add(MakeButton("close", "取消 Esc", (_, _) => Cancel()));
        Button done = MakeButton("check", "完成 Enter", async (_, _) => await CompleteAsync(pin: false), accent: true, solid: true);
        done.Width = 44;
        _toolbarPanel.Children.Add(done);

        _toolbar = new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(235, 58, 63, 69), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(240, 27, 31, 37), Offset = 1 }
                }
            },
            BorderBrush = new SolidColorBrush(Color.FromArgb(78, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(8, 6, 8, 6),
            Child = _toolbarPanel,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = true
        };

        _chrome.Children.Add(_toolbar);
        BuildPropsBar();
    }

    /// <summary>Colour + stroke-width row. Kept out of the main toolbar so the
    /// tool row stays one glance wide on a 1366 px classroom projector.</summary>
    private void BuildPropsBar()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        panel.Children.Add(new TextBlock
        {
            Text = "颜色",
            FontFamily = new FontFamily("Microsoft YaHei"),
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0)
        });

        foreach (string hex in ScreenshotPalette.Colors)
        {
            var swatch = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = ScreenshotPalette.Brush(hex),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255))
            };
            ToolTipService.SetToolTip(swatch, hex);
            swatch.Click += (_, _) => SetColor(hex);
            ReduceButtonChrome(swatch);
            _colorButtons[hex] = swatch;
            panel.Children.Add(swatch);
        }

        panel.Children.Add(Separator());

        foreach (double width in new[] { 2.0, 3.5, 5.0 })
        {
            var dot = new Ellipse
            {
                Width = 4 + (width * 1.6),
                Height = 4 + (width * 1.6),
                Fill = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0xED, 0xF1))
            };
            var button = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                Content = dot
            };
            ToolTipService.SetToolTip(button, $"{width:0.#} px");
            button.Click += (_, _) => SetStroke(width);
            ReduceButtonChrome(button);
            _widthButtons[width] = button;
            panel.Children.Add(button);
        }

        _propsBar = new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(235, 58, 63, 69), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(240, 27, 31, 37), Offset = 1 }
                }
            },
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(8, 5, 8, 5),
            Child = panel,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = true
        };
        _chrome.Children.Add(_propsBar);
        RefreshPropsSelection();
    }

    private void SetColor(string hex)
    {
        _settings.LastColor = hex;
        _settings.Save();
        RefreshPropsSelection();
        _keySink.Focus(FocusState.Programmatic);
    }

    private void SetStroke(double width)
    {
        _settings.LastStrokeWidth = width;
        _settings.Save();
        RefreshPropsSelection();
        _keySink.Focus(FocusState.Programmatic);
    }

    private void RefreshPropsSelection()
    {
        foreach ((string hex, Button button) in _colorButtons)
        {
            bool active = string.Equals(hex, _settings.LastColor, StringComparison.OrdinalIgnoreCase);
            button.BorderBrush = new SolidColorBrush(active ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(0, 255, 255, 255));
        }

        foreach ((double width, Button button) in _widthButtons)
        {
            bool active = Math.Abs(width - _settings.LastStrokeWidth) < 0.01;
            button.BorderBrush = new SolidColorBrush(active ? Color.FromArgb(210, 0x35, 0xB6, 0xC9) : Color.FromArgb(0, 0, 0, 0));
            button.Background = new SolidColorBrush(active ? Color.FromArgb(46, 0x35, 0xB6, 0xC9) : Color.FromArgb(0, 0, 0, 0));
        }
    }

    private void AddToolButton(ScreenshotTool tool, string icon, string tooltip)
    {
        Button button = MakeButton(icon, tooltip, (_, _) => SetTool(_tool == tool ? ScreenshotTool.None : tool));
        _toolButtons[tool] = button;
        _toolbarPanel!.Children.Add(button);
    }

    private static Border Separator() => new()
    {
        Width = 1,
        Height = 24,
        Margin = new Thickness(6, 0, 6, 0),
        Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
        VerticalAlignment = VerticalAlignment.Center
    };

    private Button MakeButton(string icon, string tooltip, RoutedEventHandler onClick, bool accent = false, bool solid = false)
    {
        var button = new Button
        {
            Width = 38,
            Height = 38,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(accent && !solid
                ? Color.FromArgb(190, 0x35, 0xB6, 0xC9)
                : Color.FromArgb(0, 0, 0, 0)),
            Background = new SolidColorBrush(solid
                ? Color.FromArgb(255, 0x35, 0xB6, 0xC9)
                : Color.FromArgb(0, 0, 0, 0)),
            Content = BuildIcon(icon, solid ? Color.FromArgb(255, 4, 34, 42) : Color.FromArgb(255, 0xE8, 0xED, 0xF1))
        };
        ToolTipService.SetToolTip(button, tooltip);
        button.Click += onClick;
        ReduceButtonChrome(button);
        return button;
    }

    private static void ReduceButtonChrome(Button button)
    {
        button.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
        button.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255));
        button.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        button.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
    }

    private void SetTool(ScreenshotTool tool)
    {
        _tool = tool;
        UpdateChromeForTool();
        _keySink.Focus(FocusState.Programmatic);
    }

    private void UpdateChromeForTool()
    {
        foreach ((ScreenshotTool tool, Button button) in _toolButtons)
        {
            bool active = tool == _tool;
            button.Background = new SolidColorBrush(active ? Color.FromArgb(46, 0x35, 0xB6, 0xC9) : Color.FromArgb(0, 0, 0, 0));
            button.BorderBrush = new SolidColorBrush(active ? Color.FromArgb(200, 0x35, 0xB6, 0xC9) : Color.FromArgb(0, 0, 0, 0));
        }

        if (_toolbar is not null)
        {
            _toolbar.Visibility = _hasSelection ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_propsBar is not null)
        {
            _propsBar.Visibility = _hasSelection ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void PositionToolbar()
    {
        if (_toolbar is null)
        {
            return;
        }

        if (!_hasSelection)
        {
            _toolbar.Visibility = Visibility.Collapsed;
            return;
        }

        _toolbar.Visibility = Visibility.Visible;
        _toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Size desired = _toolbar.DesiredSize;
        double screenWidth = _bounds.Width / _scale;
        double screenHeight = _bounds.Height / _scale;
        double x = _selection.X + ((_selection.Width - desired.Width) / 2);
        double y = _selection.Bottom + 12;
        if (y + desired.Height > screenHeight - 8)
        {
            y = _selection.Top - desired.Height - 12;
        }

        double toolbarLeft = Math.Clamp(x, 8, Math.Max(8, screenWidth - desired.Width - 8));
        double toolbarTop = Math.Clamp(y, 8, Math.Max(8, screenHeight - desired.Height - 8));
        Canvas.SetLeft(_toolbar, toolbarLeft);
        Canvas.SetTop(_toolbar, toolbarTop);

        if (_propsBar is not null)
        {
            _propsBar.Visibility = Visibility.Visible;
            _propsBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size props = _propsBar.DesiredSize;
            Canvas.SetLeft(_propsBar, Math.Clamp(toolbarLeft + ((desired.Width - props.Width) / 2), 8, Math.Max(8, screenWidth - props.Width - 8)));
            Canvas.SetTop(_propsBar, Math.Clamp(toolbarTop + desired.Height + 8, 8, Math.Max(8, screenHeight - props.Height - 8)));
        }
    }

    // ----------------------------------------------------------------- icons

    private static FrameworkElement BuildIcon(string name, Color color)
    {
        var brush = new SolidColorBrush(color);
        var canvas = new Canvas { Width = 22, Height = 22, IsHitTestVisible = false };

        void Place(FrameworkElement element, double left, double top)
        {
            Canvas.SetLeft(element, left);
            Canvas.SetTop(element, top);
            canvas.Children.Add(element);
        }

        switch (name)
        {
            case "rect":
                Place(new Rectangle { Width = 14, Height = 10, Stroke = brush, StrokeThickness = 1.6, RadiusX = 2, RadiusY = 2 }, 4, 6);
                break;

            case "ellipse":
                Place(new Ellipse { Width = 14, Height = 10, Stroke = brush, StrokeThickness = 1.6 }, 4, 6);
                break;

            case "arrow":
                Place(new Line { X1 = 5, Y1 = 17, X2 = 17, Y2 = 5, Stroke = brush, StrokeThickness = 1.6 }, 0, 0);
                Place(new Polygon { Points = new PointCollection { new Point(10, 4), new Point(18, 4), new Point(18, 12) }, Fill = brush }, 0, 0);
                break;

            case "pen":
                Place(new XamlPath
                {
                    Data = new PathGeometry
                    {
                        Figures =
                        {
                            new PathFigure
                            {
                                StartPoint = new Point(4, 18),
                                IsClosed = true,
                                Segments =
                                {
                                    new BezierSegment { Point1 = new Point(8, 18), Point2 = new Point(9, 15), Point3 = new Point(11, 13) },
                                    new LineSegment { Point = new Point(17, 5) },
                                    new LineSegment { Point = new Point(19, 7) },
                                    new LineSegment { Point = new Point(12, 14) },
                                    new BezierSegment { Point1 = new Point(10, 16), Point2 = new Point(6, 18), Point3 = new Point(4, 18) }
                                }
                            }
                        }
                    },
                    Stroke = brush,
                    StrokeThickness = 1.4
                }, 0, 0);
                break;

            case "text":
                Place(new TextBlock
                {
                    Text = "T",
                    FontFamily = new FontFamily("Segoe UI"),
                    FontSize = 17,
                    Foreground = brush
                }, 6, 1);
                break;

            case "mosaic":
                Place(new Rectangle { Width = 5, Height = 5, Stroke = brush, StrokeThickness = 1.3 }, 4, 4);
                Place(new Rectangle { Width = 5, Height = 5, Stroke = brush, StrokeThickness = 1.3 }, 13, 4);
                Place(new Rectangle { Width = 5, Height = 5, Stroke = brush, StrokeThickness = 1.3 }, 8.5, 8.5);
                Place(new Rectangle { Width = 5, Height = 5, Stroke = brush, StrokeThickness = 1.3 }, 4, 13);
                Place(new Rectangle { Width = 5, Height = 5, Stroke = brush, StrokeThickness = 1.3 }, 13, 13);
                break;

            case "undo":
            case "redo":
                // 箭头 U+21B6/U+21B7 走默认字体（Segoe UI），不要把已下线的
                // Segoe UI Symbol 钉进来 —— TodoColorMarkerFontSafetyContractTests 盯着。
                Place(new TextBlock
                {
                    Text = name == "undo" ? "\u21B6" : "\u21B7",
                    FontSize = 19,
                    Foreground = brush
                }, 1, 0);
                break;

            case "copy":
                Place(new Rectangle { Width = 9, Height = 11, Stroke = brush, StrokeThickness = 1.4, RadiusX = 1.5, RadiusY = 1.5 }, 8, 6);
                Place(new XamlPath
                {
                    Data = new PathGeometry
                    {
                        Figures =
                        {
                            new PathFigure
                            {
                                StartPoint = new Point(5, 16),
                                Segments =
                                {
                                    new LineSegment { Point = new Point(5, 5) },
                                    new LineSegment { Point = new Point(14, 5) }
                                }
                            }
                        }
                    },
                    Stroke = brush,
                    StrokeThickness = 1.4
                }, 0, 0);
                break;

            case "save":
                Place(new Rectangle { Width = 13, Height = 15, Stroke = brush, StrokeThickness = 1.4, RadiusX = 2, RadiusY = 2 }, 4.5, 3.5);
                Place(new Rectangle { Width = 7, Height = 5, Stroke = brush, StrokeThickness = 1.3 }, 7.5, 4);
                Place(new Rectangle { Width = 7, Height = 5, Stroke = brush, StrokeThickness = 1.3 }, 7.5, 12);
                break;

            case "pin":
                Place(new XamlPath
                {
                    Data = new PathGeometry
                    {
                        Figures =
                        {
                            new PathFigure
                            {
                                StartPoint = new Point(8.5, 3.5),
                                IsClosed = true,
                                Segments =
                                {
                                    new LineSegment { Point = new Point(15.5, 3.5) },
                                    new LineSegment { Point = new Point(14.5, 10) },
                                    new LineSegment { Point = new Point(17.5, 13.5) },
                                    new LineSegment { Point = new Point(6.5, 13.5) },
                                    new LineSegment { Point = new Point(9.5, 10) }
                                }
                            },
                            new PathFigure
                            {
                                StartPoint = new Point(12, 13.5),
                                Segments = { new LineSegment { Point = new Point(12, 19.5) } }
                            }
                        }
                    },
                    Stroke = brush,
                    StrokeThickness = 1.5,
                    StrokeLineJoin = PenLineJoin.Round
                }, 0, 0);
                break;

            case "close":
                Place(new Line { X1 = 6, Y1 = 6, X2 = 16, Y2 = 16, Stroke = brush, StrokeThickness = 1.6 }, 0, 0);
                Place(new Line { X1 = 16, Y1 = 6, X2 = 6, Y2 = 16, Stroke = brush, StrokeThickness = 1.6 }, 0, 0);
                break;

            case "check":
                Place(new XamlPath
                {
                    Data = new PathGeometry
                    {
                        Figures =
                        {
                            new PathFigure
                            {
                                StartPoint = new Point(5, 11.5),
                                Segments =
                                {
                                    new LineSegment { Point = new Point(9.5, 16) },
                                    new LineSegment { Point = new Point(18, 6.5) }
                                }
                            }
                        }
                    },
                    Stroke = brush,
                    StrokeThickness = 2.1,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round
                }, 0, 0);
                break;
        }

        return canvas;
    }

    // -------------------------------------------------------------- annotation

    private Point ToCanvas(Point rootPoint) => new(rootPoint.X - _selection.X, rootPoint.Y - _selection.Y);

    private void BeginAnnotation(Point point)
    {
        var item = new AnnotationItem
        {
            Tool = _tool,
            Color = _settings.LastColor,
            StrokeWidth = Math.Max(1, _settings.LastStrokeWidth / _scale),
            FontSize = 18
        };
        item.Points.Add(ToCanvas(point));
        if (_tool == ScreenshotTool.Pen)
        {
            item.Points.Add(ToCanvas(point));
        }

        _draft = item;
        RenderAnnotations();
    }

    private void UpdateAnnotation(Point point)
    {
        if (_draft is null)
        {
            return;
        }

        Point canvasPoint = ToCanvas(point);
        if (_draft.Tool == ScreenshotTool.Pen)
        {
            if (_draft.Points.Count == 0 ||
                Math.Abs(_draft.Points[^1].X - canvasPoint.X) + Math.Abs(_draft.Points[^1].Y - canvasPoint.Y) > 1.5)
            {
                _draft.Points.Add(canvasPoint);
            }
        }
        else
        {
            if (_draft.Points.Count < 2)
            {
                _draft.Points.Add(canvasPoint);
            }
            else
            {
                _draft.Points[^1] = canvasPoint;
            }
        }

        RenderAnnotations();
    }

    private void CommitAnnotation(Point point)
    {
        if (_draft is null)
        {
            _dragMode = DragMode.None;
            return;
        }

        UpdateAnnotation(point);
        AnnotationItem draft = _draft;
        _draft = null;

        bool tooSmall = draft.Tool switch
        {
            ScreenshotTool.Pen => draft.Points.Count < 2,
            _ => draft.Points.Count < 2 || Distance(draft.Points[0], draft.Points[^1]) < 4
        };
        if (tooSmall)
        {
            RenderAnnotations();
            return;
        }

        if (draft.Tool == ScreenshotTool.Mosaic)
        {
            draft.Rect = ItemBounds(draft);
        }

        _items.Add(draft);
        _redo.Clear();
        RenderAnnotations();

        if (draft.Tool == ScreenshotTool.Mosaic)
        {
            _ = BuildMosaicAsync(draft);
        }
    }

    private static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private async Task BuildMosaicAsync(AnnotationItem item)
    {
        try
        {
            Rect rect = ItemBounds(item);
            int x = (int)Math.Round((_selection.X + rect.X) * _scale);
            int y = (int)Math.Round((_selection.Y + rect.Y) * _scale);
            int width = (int)Math.Round(rect.Width * _scale);
            int height = (int)Math.Round(rect.Height * _scale);
            SoftwareBitmap? mosaic = Pixelate(x, y, width, height, 12);
            if (mosaic is null)
            {
                return;
            }

            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(mosaic);
            item.MosaicSource = source;
            RenderAnnotations();
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] mosaic failed: {ex.Message}");
        }
    }

    private SoftwareBitmap? Pixelate(int x, int y, int width, int height, int block)
    {
        int screenWidth = _source.PixelWidth;
        int screenHeight = _source.PixelHeight;
        x = Math.Clamp(x, 0, screenWidth - 1);
        y = Math.Clamp(y, 0, screenHeight - 1);
        width = Math.Clamp(width, 1, screenWidth - x);
        height = Math.Clamp(height, 1, screenHeight - y);

        var output = new byte[width * height * 4];
        for (int by = 0; by < height; by += block)
        {
            for (int bx = 0; bx < width; bx += block)
            {
                int endX = Math.Min(bx + block, width);
                int endY = Math.Min(by + block, height);
                long blue = 0, green = 0, red = 0, alpha = 0;
                int count = 0;
                for (int py = by; py < endY; py++)
                {
                    int row = (y + py) * screenWidth;
                    for (int px = bx; px < endX; px++)
                    {
                        int index = (row + x + px) * 4;
                        blue += _pixels[index];
                        green += _pixels[index + 1];
                        red += _pixels[index + 2];
                        alpha += _pixels[index + 3];
                        count++;
                    }
                }

                if (count == 0)
                {
                    continue;
                }

                byte b = (byte)(blue / count);
                byte g = (byte)(green / count);
                byte r = (byte)(red / count);
                byte a = (byte)(alpha / count);
                for (int py = by; py < endY; py++)
                {
                    for (int px = bx; px < endX; px++)
                    {
                        int index = ((py * width) + px) * 4;
                        output[index] = b;
                        output[index + 1] = g;
                        output[index + 2] = r;
                        output[index + 3] = a;
                    }
                }
            }
        }

        var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
        bitmap.CopyFromBuffer(CryptographicBuffer.CreateFromByteArray(output));
        return bitmap;
    }

    private void BeginTextAnnotation(Point point)
    {
        CommitTextEditor();
        Point canvasPoint = ToCanvas(point);
        double fontSize = 18;
        _textEditor = new TextBox
        {
            Width = 220,
            FontFamily = new FontFamily("Microsoft YaHei"),
            FontSize = fontSize,
            Foreground = ScreenshotPalette.Brush(_settings.LastColor),
            Background = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2),
            AcceptsReturn = false
        };
        Canvas.SetLeft(_textEditor, Math.Clamp(canvasPoint.X, 0, Math.Max(0, _selection.Width - 40)));
        Canvas.SetTop(_textEditor, Math.Clamp(canvasPoint.Y, 0, Math.Max(0, _selection.Height - 30)));
        _annotationCanvas.Children.Add(_textEditor);
        _textEditor.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                CommitTextEditor();
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Escape)
            {
                RemoveTextEditor();
                e.Handled = true;
            }
        };
        _textEditor.LostFocus += (_, _) => CommitTextEditor();
        _textEditor.Focus(FocusState.Programmatic);
    }

    private void CommitTextEditor()
    {
        if (_textEditor is null)
        {
            return;
        }

        string text = _textEditor.Text?.Trim() ?? string.Empty;
        if (text.Length > 0)
        {
            var item = new AnnotationItem
            {
                Tool = ScreenshotTool.Text,
                Text = text,
                Color = _settings.LastColor,
                FontSize = 18,
                StrokeWidth = 1
            };
            item.Points.Add(new Point(Canvas.GetLeft(_textEditor), Canvas.GetTop(_textEditor)));
            _items.Add(item);
            _redo.Clear();
        }

        RemoveTextEditor();
        RenderAnnotations();
    }

    private void RemoveTextEditor()
    {
        if (_textEditor is not null)
        {
            _annotationCanvas.Children.Remove(_textEditor);
            _textEditor = null;
        }
    }

    private void Undo()
    {
        if (_items.Count == 0)
        {
            return;
        }

        AnnotationItem last = _items[^1];
        _items.RemoveAt(_items.Count - 1);
        _redo.Add(last);
        RenderAnnotations();
    }

    private void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        AnnotationItem item = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _items.Add(item);
        RenderAnnotations();
    }

    private void RenderAnnotations()
    {
        _annotationCanvas.Children.Clear();
        foreach (AnnotationItem item in _items)
        {
            UIElement? visual = CreateVisual(item);
            if (visual is not null)
            {
                _annotationCanvas.Children.Add(visual);
            }
        }

        if (_draft is not null)
        {
            UIElement? preview = CreateVisual(_draft);
            if (preview is not null)
            {
                _annotationCanvas.Children.Add(preview);
            }
        }

        if (_textEditor is not null && !_annotationCanvas.Children.Contains(_textEditor))
        {
            _annotationCanvas.Children.Add(_textEditor);
        }
    }

    private UIElement? CreateVisual(AnnotationItem item)
    {
        Brush stroke = ScreenshotPalette.Brush(item.Color);
        switch (item.Tool)
        {
            case ScreenshotTool.Rectangle:
            {
                Rect rect = ItemBounds(item);
                var rectangle = new Rectangle
                {
                    Width = Math.Max(1, rect.Width),
                    Height = Math.Max(1, rect.Height),
                    Stroke = stroke,
                    StrokeThickness = item.StrokeWidth,
                    RadiusX = 1,
                    RadiusY = 1,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rectangle, rect.X);
                Canvas.SetTop(rectangle, rect.Y);
                return rectangle;
            }

            case ScreenshotTool.Ellipse:
            {
                Rect rect = ItemBounds(item);
                var ellipse = new Ellipse
                {
                    Width = Math.Max(1, rect.Width),
                    Height = Math.Max(1, rect.Height),
                    Stroke = stroke,
                    StrokeThickness = item.StrokeWidth,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(ellipse, rect.X);
                Canvas.SetTop(ellipse, rect.Y);
                return ellipse;
            }

            case ScreenshotTool.Arrow:
            {
                Rect rect = ItemBounds(item);
                var canvas = new Canvas { Width = Math.Max(1, rect.Width + 20), Height = Math.Max(1, rect.Height + 20), IsHitTestVisible = false };
                Canvas.SetLeft(canvas, rect.X - 10);
                Canvas.SetTop(canvas, rect.Y - 10);
                Point start = item.Points[0];
                Point end = item.Points[^1];
                double ox = start.X - rect.X + 10;
                double oy = start.Y - rect.Y + 10;
                double ex = end.X - rect.X + 10;
                double ey = end.Y - rect.Y + 10;
                canvas.Children.Add(new Line { X1 = ox, Y1 = oy, X2 = ex, Y2 = ey, Stroke = stroke, StrokeThickness = item.StrokeWidth });
                double angle = Math.Atan2(ey - oy, ex - ox);
                double head = Math.Max(8, item.StrokeWidth * 4);
                var polygon = new Polygon { Fill = stroke };
                polygon.Points.Add(new Point(ex, ey));
                polygon.Points.Add(new Point(ex - (head * Math.Cos(angle - 0.45)), ey - (head * Math.Sin(angle - 0.45))));
                polygon.Points.Add(new Point(ex - (head * Math.Cos(angle + 0.45)), ey - (head * Math.Sin(angle + 0.45))));
                canvas.Children.Add(polygon);
                return canvas;
            }

            case ScreenshotTool.Pen:
            {
                if (item.Points.Count < 2)
                {
                    return null;
                }

                var figure = new PathFigure { StartPoint = item.Points[0], IsClosed = false };
                for (int i = 1; i < item.Points.Count; i++)
                {
                    figure.Segments.Add(new LineSegment { Point = item.Points[i] });
                }

                return new XamlPath
                {
                    Data = new PathGeometry { Figures = { figure } },
                    Stroke = stroke,
                    StrokeThickness = item.StrokeWidth,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    IsHitTestVisible = false
                };
            }

            case ScreenshotTool.Text:
            {
                var text = new TextBlock
                {
                    Text = item.Text,
                    FontFamily = new FontFamily("Microsoft YaHei"),
                    FontSize = item.FontSize,
                    Foreground = stroke,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(text, item.Points[0].X);
                Canvas.SetTop(text, item.Points[0].Y);
                return text;
            }

            case ScreenshotTool.Mosaic:
            {
                Rect rect = ItemBounds(item);
                if (item.MosaicSource is null)
                {
                    var placeholder = new Rectangle
                    {
                        Width = Math.Max(1, rect.Width),
                        Height = Math.Max(1, rect.Height),
                        Stroke = stroke,
                        StrokeThickness = 1,
                        StrokeDashArray = new DoubleCollection { 4, 3 },
                        Fill = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255)),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(placeholder, rect.X);
                    Canvas.SetTop(placeholder, rect.Y);
                    return placeholder;
                }

                var image = new Image
                {
                    Source = item.MosaicSource,
                    Width = Math.Max(1, rect.Width),
                    Height = Math.Max(1, rect.Height),
                    Stretch = Stretch.Fill,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(image, rect.X);
                Canvas.SetTop(image, rect.Y);
                return image;
            }

            default:
                return null;
        }
    }

    private static Rect ItemBounds(AnnotationItem item)
    {
        if (item.Points.Count == 0)
        {
            return default;
        }

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (Point point in item.Points)
        {
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }

        if (item.Tool == ScreenshotTool.Text)
        {
            return new Rect(minX, minY, 1, 1);
        }

        return new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
    }

    // ----------------------------------------------------------------- export

    private async Task SaveAndCloseAsync()
    {
        SoftwareBitmap? bitmap = await ComposeAsync();
        if (bitmap is null)
        {
            Finish(null);
            return;
        }

        SaveRequested = true;
        Finish(bitmap);
    }

    private async Task<SoftwareBitmap?> ComposeAsync()
    {
        try
        {
            CommitTextEditor();
            int sourceWidth = _source.PixelWidth;
            int sourceHeight = _source.PixelHeight;
            int x = Math.Clamp((int)Math.Round(_selection.X * _scale), 0, sourceWidth - 1);
            int y = Math.Clamp((int)Math.Round(_selection.Y * _scale), 0, sourceHeight - 1);
            int width = Math.Clamp((int)Math.Round(_selection.Width * _scale), 1, sourceWidth - x);
            int height = Math.Clamp((int)Math.Round(_selection.Height * _scale), 1, sourceHeight - y);

            var output = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
            {
                System.Buffer.BlockCopy(_pixels, (((y + row) * sourceWidth) + x) * 4, output, row * width * 4, width * 4);
            }

            if (_items.Count > 0)
            {
                var render = new RenderTargetBitmap();
                await render.RenderAsync(_annotationCanvas);
                byte[] annotations = ReadBuffer(await render.GetPixelsAsync());
                int aw = render.PixelWidth;
                int ah = render.PixelHeight;
                if (aw > 0 && ah > 0)
                {
                    for (int row = 0; row < Math.Min(height, ah); row++)
                    {
                        for (int col = 0; col < Math.Min(width, aw); col++)
                        {
                            int ai = ((row * aw) + col) * 4;
                            int di = ((row * width) + col) * 4;
                            byte alpha = annotations[ai + 3];
                            if (alpha == 0)
                            {
                                continue;
                            }

                            int inverse = 255 - alpha;
                            output[di] = (byte)Math.Min(255, annotations[ai] + ((output[di] * inverse) / 255));
                            output[di + 1] = (byte)Math.Min(255, annotations[ai + 1] + ((output[di + 1] * inverse) / 255));
                            output[di + 2] = (byte)Math.Min(255, annotations[ai + 2] + ((output[di + 2] * inverse) / 255));
                            output[di + 3] = 255;
                        }
                    }
                }
            }

            var result = new SoftwareBitmap(BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
            result.CopyFromBuffer(CryptographicBuffer.CreateFromByteArray(output));
            return result;
        }
        catch (Exception ex)
        {
            App.Log($"[Screenshot] compose failed: {ex.Message}");
            return null;
        }
    }

    private static byte[] ReadBuffer(IBuffer buffer)
    {
        var reader = DataReader.FromBuffer(buffer);
        var bytes = new byte[buffer.Length];
        reader.ReadBytes(bytes);
        return bytes;
    }

}
