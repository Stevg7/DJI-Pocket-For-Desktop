using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OpenCvSharp;
using OsmoMimo.Core.Localization;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace OsmoMimo.WinUI.Windows;

/// <summary>Frameless always-on-top floating PiP monitor window with drag-anywhere, auto orientation fit, and hover controls.</summary>
public sealed class PipMonitorWindow : Microsoft.UI.Xaml.Window
{
    public event Action? ClosedPip;
    public event Action? RecenterRequested;
    public event Action<int>? ZoomStepRequested;

    private readonly Grid _root;
    private readonly Image _image;
    private readonly TextBlock _placeholder;
    private readonly Border _hoverBar;
    private readonly Button _topCloseBtn;
    private WriteableBitmap? _wb;
    private int _wbW, _wbH;
    private int _lastOrient; // 0 = unset, 1 = landscape, 2 = portrait

    private readonly Button _btnCenter;
    private readonly Button _btnClose;

    private bool _dragging;
    private POINT _dragStartCursor;
    private PointInt32 _dragStartWin;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public PipMonitorWindow()
    {
        Title = Loc.T("pip_title");
        SystemBackdrop = new MicaBackdrop();
        var appWin = AppWindow;
        var hwnd = WindowNative.GetWindowHandle(this);
        uint dpi = GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        // Frameless look with native Windows 11 rounded corners, shadow, and resize borders
        try
        {
            if (appWin.Presenter is OverlappedPresenter p)
            {
                p.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                p.IsAlwaysOnTop = true;
                p.IsMinimizable = false;
                p.IsMaximizable = false;
                p.IsResizable = true;
            }
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMUTABLE_DARK_MODE
            int round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUND
        }
        catch { }

        appWin.Resize(new SizeInt32((int)Math.Round(420 * scale), (int)Math.Round(236 * scale)));
        var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.ico");
        if (File.Exists(ico)) appWin.SetIcon(ico);

        _image = new Image { Stretch = Stretch.Uniform };

        _placeholder = new TextBlock
        {
            Text = Loc.T("pip_waiting"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(160, 175, 185, 205)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };

        var fade = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(160) };

        _topCloseBtn = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            Margin = new Thickness(0, 8, 8, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(185, 18, 22, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Opacity = 0,
            IsHitTestVisible = false,
            OpacityTransition = fade,
            Content = new FontIcon { Glyph = "\uE8BB", FontSize = 10, Foreground = new SolidColorBrush(Color.FromArgb(240, 240, 244, 250)) },
        };
        _topCloseBtn.Click += (_, _) => Close();
        ToolTipService.SetToolTip(_topCloseBtn, Loc.T("pip_back"));

        var btnStyle = (Style)Application.Current.Resources["FluentDockButtonStyle"];
        _btnCenter = new Button { Content = Loc.T("dock_recenter"), Style = btnStyle, Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5 };
        var btnOut = new Button { Content = "－", Style = btnStyle, Padding = new Thickness(8, 4, 8, 4), FontSize = 11.5 };
        var btnIn = new Button { Content = "＋", Style = btnStyle, Padding = new Thickness(8, 4, 8, 4), FontSize = 11.5 };
        _btnClose = new Button { Content = Loc.T("pip_back"), Style = btnStyle, Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5 };
        _btnCenter.Click += (_, _) => RecenterRequested?.Invoke();
        btnOut.Click += (_, _) => ZoomStepRequested?.Invoke(-35);
        btnIn.Click += (_, _) => ZoomStepRequested?.Invoke(35);
        _btnClose.Click += (_, _) => Close();

        _hoverBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(205, 16, 20, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Opacity = 0,
            IsHitTestVisible = false,
            OpacityTransition = fade,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Children = { _btnCenter, btnOut, btnIn, _btnClose },
            },
        };

        var outerFrame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
        };

        _root = new Grid
        {
            RequestedTheme = ElementTheme.Dark,
            Background = new SolidColorBrush(Color.FromArgb(255, 9, 11, 15)),
            Children = { _image, _placeholder, _hoverBar, _topCloseBtn, outerFrame },
        };
        _root.PointerEntered += (_, _) => SetChromeVisible(true);
        _root.PointerExited += (_, _) => { if (!_dragging) SetChromeVisible(false); };
        _root.PointerPressed += OnRootPointerPressed;
        _root.PointerMoved += OnRootPointerMoved;
        _root.PointerReleased += OnRootPointerReleased;
        _root.PointerCaptureLost += OnRootPointerReleased;
        _root.PointerWheelChanged += (_, e) =>
        {
            int d = e.GetCurrentPoint(_root).Properties.MouseWheelDelta;
            if (d != 0) ZoomStepRequested?.Invoke(d > 0 ? 30 : -30);
        };
        Content = _root;
        Closed += (_, _) => ClosedPip?.Invoke();
    }

    private void SetChromeVisible(bool visible)
    {
        double op = visible ? 1.0 : 0.0;
        _hoverBar.Opacity = op;
        _hoverBar.IsHitTestVisible = visible;
        _topCloseBtn.Opacity = op;
        _topCloseBtn.IsHitTestVisible = visible;
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_root);
        if (!pt.Properties.IsLeftButtonPressed) return;
        if (!GetCursorPos(out _dragStartCursor)) return;
        _dragStartWin = AppWindow.Position;
        _dragging = _root.CapturePointer(e.Pointer);
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        if (!GetCursorPos(out var cur)) return;
        AppWindow.Move(new PointInt32(
            _dragStartWin.X + (cur.X - _dragStartCursor.X),
            _dragStartWin.Y + (cur.Y - _dragStartCursor.Y)));
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _root.ReleasePointerCapture(e.Pointer);
    }

    public void RefreshLocalization()
    {
        Title = Loc.T("pip_title");
        _placeholder.Text = Loc.T("pip_waiting");
        _btnCenter.Content = Loc.T("dock_recenter");
        _btnClose.Content = Loc.T("pip_back");
        ToolTipService.SetToolTip(_topCloseBtn, Loc.T("pip_back"));
    }

    public unsafe void UpdateFrame(Mat bgr)
    {
        if (bgr.Empty()) return;
        int w = bgr.Cols, h = bgr.Rows;
        if (_placeholder.Visibility != Visibility.Collapsed)
            _placeholder.Visibility = Visibility.Collapsed;

        // Auto-fit window aspect ratio only when orientation changes (landscape <-> portrait)
        int orient = w >= h ? 1 : 2;
        if (_lastOrient != orient)
        {
            _lastOrient = orient;
            FitOrientation(w, h);
        }

        if (_wb == null || _wbW != w || _wbH != h)
        {
            _wb = new WriteableBitmap(w, h);
            _wbW = w;
            _wbH = h;
            _image.Source = _wb;
        }
        using var bgra = new Mat();
        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
        using (var stream = _wb.PixelBuffer.AsStream())
        {
            int len = w * h * 4;
            stream.Seek(0, SeekOrigin.Begin);
            if (bgra.IsContinuous())
                stream.Write(new ReadOnlySpan<byte>(bgra.DataPointer, len));
            else
            {
                int rowBytes = w * 4;
                int step = (int)bgra.Step();
                byte* ptr = (byte*)bgra.DataPointer;
                for (int y = 0; y < h; y++)
                    stream.Write(new ReadOnlySpan<byte>(ptr + y * step, rowBytes));
            }
        }
        _wb.Invalidate();
    }

    public void UpdateFrameBgra(byte[] bgraBytes, int w, int h)
    {
        if (w <= 0 || h <= 0 || bgraBytes.Length < w * h * 4) return;
        if (_placeholder.Visibility != Visibility.Collapsed)
            _placeholder.Visibility = Visibility.Collapsed;

        int orient = w >= h ? 1 : 2;
        if (_lastOrient != orient)
        {
            _lastOrient = orient;
            FitOrientation(w, h);
        }

        if (_wb == null || _wbW != w || _wbH != h)
        {
            _wb = new WriteableBitmap(w, h);
            _wbW = w;
            _wbH = h;
            _image.Source = _wb;
        }
        using (var stream = _wb.PixelBuffer.AsStream())
        {
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(bgraBytes, 0, w * h * 4);
        }
        _wb.Invalidate();
    }

    private void FitOrientation(int frameW, int frameH)
    {
        try
        {
            double aspect = frameW / (double)frameH;
            var cur = AppWindow.Size;
            int longEdge = Math.Max(cur.Width, cur.Height);
            uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            longEdge = Math.Clamp(longEdge, (int)Math.Round(300 * scale), (int)Math.Round(960 * scale));
            int newW = aspect >= 1.0 ? longEdge : (int)Math.Round(longEdge * aspect);
            int newH = aspect >= 1.0 ? (int)Math.Round(longEdge / aspect) : longEdge;
            if (Math.Abs(newW - cur.Width) > 12 || Math.Abs(newH - cur.Height) > 12)
                AppWindow.Resize(new SizeInt32(newW, newH));
        }
        catch { }
    }
}
