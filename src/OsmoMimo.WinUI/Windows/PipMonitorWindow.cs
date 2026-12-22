using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OpenCvSharp;
using OsmoMimo.Core.Localization;
using Windows.Graphics;
using Windows.UI;

namespace OsmoMimo.WinUI.Windows;

/// <summary>Compact always-on-top floating PiP monitor window with hover quick controls.</summary>
public sealed class PipMonitorWindow : Microsoft.UI.Xaml.Window
{
    public event Action? ClosedPip;
    public event Action? RecenterRequested;
    public event Action<int>? ZoomStepRequested;

    private readonly Image _image;
    private readonly Border _hoverBar;
    private WriteableBitmap? _wb;
    private int _wbW, _wbH;

    private readonly Button _btnCenter;
    private readonly Button _btnClose;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public PipMonitorWindow()
    {
        Title = Loc.T("pip_title");
        SystemBackdrop = new MicaBackdrop();
        var appWin = AppWindow;
        uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        appWin.Resize(new SizeInt32((int)Math.Round(420 * scale), (int)Math.Round(240 * scale)));
        if (appWin.Presenter is OverlappedPresenter p)
        {
            p.IsAlwaysOnTop = true;
            p.IsMinimizable = false;
            p.IsMaximizable = false;
        }
        var ico = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.ico");
        if (System.IO.File.Exists(ico)) appWin.SetIcon(ico);

        _image = new Image { Stretch = Stretch.Uniform };

        var btnStyle = (Style)Application.Current.Resources["FluentDockButtonStyle"];
        _btnCenter = new Button { Content = Loc.T("dock_recenter"), Style = btnStyle };
        var btnOut = new Button { Content = "－", Style = btnStyle };
        var btnIn = new Button { Content = "＋", Style = btnStyle };
        _btnClose = new Button { Content = Loc.T("pip_back"), Style = btnStyle };
        _btnCenter.Click += (_, _) => RecenterRequested?.Invoke();
        btnOut.Click += (_, _) => ZoomStepRequested?.Invoke(-35);
        btnIn.Click += (_, _) => ZoomStepRequested?.Invoke(35);
        _btnClose.Click += (_, _) => Close();

        _hoverBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 15, 18, 25)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(220, 45, 52, 70)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(6, 3, 6, 3),
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Opacity = 0,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { _btnCenter, btnOut, btnIn, _btnClose },
            },
        };

        var root = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 9, 11, 15)),
            Children = { _image, _hoverBar },
        };
        root.PointerEntered += (_, _) => _hoverBar.Opacity = 1;
        root.PointerExited += (_, _) => _hoverBar.Opacity = 0;
        root.PointerWheelChanged += (_, e) =>
        {
            int d = e.GetCurrentPoint(root).Properties.MouseWheelDelta;
            if (d != 0) ZoomStepRequested?.Invoke(d > 0 ? 30 : -30);
        };
        Content = root;
        Closed += (_, _) => ClosedPip?.Invoke();
    }

    public void RefreshLocalization()
    {
        Title = Loc.T("pip_title");
        _btnCenter.Content = Loc.T("dock_recenter");
        _btnClose.Content = Loc.T("pip_back");
    }

    public unsafe void UpdateFrame(Mat bgr)
    {
        if (bgr.Empty()) return;
        int w = bgr.Cols, h = bgr.Rows;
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
}
