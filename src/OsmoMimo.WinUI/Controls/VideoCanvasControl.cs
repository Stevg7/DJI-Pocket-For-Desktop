using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using OpenCvSharp;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Models;
using Windows.Foundation;
using Windows.UI;
using WpfPoint = Windows.Foundation.Point;

namespace OsmoMimo.WinUI.Controls;

/// <summary>
/// Hardware-accelerated live video viewport with WriteableBitmap rendering, composition guides,
/// tracking ROI box/reticle, circular drag gimbal control (with 10px pause deadzone),
/// countdown timer overlay, white flash, and frosted format-switch loading overlay.
/// </summary>
public sealed class VideoCanvasControl : Grid
{
    public event Action<double, double>? DragVectorChanged;
    public event Action<double>? ZoomWheelRequested;
    public event Action<NormRect>? RoiSelected;
    public event Action<double, double>? DoubleClickTarget;
    public event Action<double, double>? PointClicked;

    private readonly Image _videoImage;
    private readonly Canvas _overlay;
    private readonly Border _hudTL;
    private readonly Border _hudTR;
    private readonly Border _hudBL;
    private readonly Border _hudBR;
    private readonly TextBlock _hudTextTL;
    private readonly TextBlock _hudTextTR;
    private readonly TextBlock _hudTextBL;
    private readonly TextBlock _hudTextBR;
    private readonly Border _flashOverlay;
    private readonly Grid _countdownOverlay;
    private readonly TextBlock _countdownText;
    private readonly Grid _loadingOverlay;
    private readonly TextBlock _loadingTitle;
    private readonly TextBlock _loadingSubtitle;
    private readonly ProgressRing _loadingRing;
    private readonly StackPanel _retryDots;
    private readonly TextBlock _placeholderText;

    private WriteableBitmap? _wb;
    private int _wbW, _wbH;
    private global::Windows.Foundation.Rect _drawRect = new(0, 0, 1, 1);

    private MonitorSettings _monitor = new();
    private TrackRect? _trackBox;
    private string _trackState = "idle";
    private string _trackLabel = "";
    private (double X, double Y)? _trackTarget;
    private (int W, int H) _frameDims;
    private bool _boxSelectMode;
    private bool _tapFocusMode;
    private bool _dragInverted;
    private bool _showDragIndicator = true;
    private bool _loading;
    private WpfPoint? _focusPointNorm;
    private readonly DispatcherTimer _focusReticleTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };

    // Pointer interaction states
    private bool _gimbalDragging;
    private bool _roiDragging;
    private WpfPoint _dragAnchor;
    private WpfPoint _dragCurrent;
    private uint _activePointerId;

    private string _placeholder = Loc.T("canvas_placeholder");

    public bool BoxSelectMode
    {
        get => _boxSelectMode;
        set { _boxSelectMode = value; RedrawOverlay(); }
    }

    public bool TapFocusMode
    {
        get => _tapFocusMode;
        set { _tapFocusMode = value; if (!value) { _focusPointNorm = null; _focusReticleTimer.Stop(); } RedrawOverlay(); }
    }

    public bool DragInverted
    {
        get => _dragInverted;
        set { _dragInverted = value; RedrawOverlay(); }
    }

    public bool ShowDragIndicator
    {
        get => _showDragIndicator;
        set { _showDragIndicator = value; RedrawOverlay(); }
    }

    public VideoCanvasControl()
    {
        Background = new SolidColorBrush(Color.FromArgb(255, 10, 11, 14));
        CornerRadius = new CornerRadius(7);
        IsTapEnabled = true;

        _placeholderText = new TextBlock
        {
            Text = _placeholder,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 116, 128, 150)),
            FontSize = 13,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            LineHeight = 22,
        };
        Children.Add(_placeholderText);

        _videoImage = new Image { Stretch = Stretch.Uniform };
        Children.Add(_videoImage);

        _overlay = new Canvas { IsHitTestVisible = false };
        Children.Add(_overlay);

        _hudTL = CreateHudCorner(HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(14, 12, 0, 0), TextAlignment.Left, out _hudTextTL);
        _hudTR = CreateHudCorner(HorizontalAlignment.Right, VerticalAlignment.Top, new Thickness(0, 12, 14, 0), TextAlignment.Right, out _hudTextTR);
        _hudBL = CreateHudCorner(HorizontalAlignment.Left, VerticalAlignment.Bottom, new Thickness(14, 0, 0, 14), TextAlignment.Left, out _hudTextBL);
        _hudBR = CreateHudCorner(HorizontalAlignment.Right, VerticalAlignment.Bottom, new Thickness(0, 0, 14, 14), TextAlignment.Right, out _hudTextBR);
        Children.Add(_hudTL);
        Children.Add(_hudTR);
        Children.Add(_hudBL);
        Children.Add(_hudBR);

        // Countdown overlay
        _countdownText = new TextBlock
        {
            FontSize = 68,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = new SolidColorBrush(Colors.White),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var cdCircle = new Border
        {
            Width = 136, Height = 136, CornerRadius = new CornerRadius(68),
            Background = new SolidColorBrush(Color.FromArgb(175, 10, 14, 20)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(240, 0, 212, 170)),
            BorderThickness = new Thickness(4),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _countdownText,
        };
        _countdownOverlay = new Grid { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _countdownOverlay.Children.Add(cdCircle);
        Children.Add(_countdownOverlay);

        // Flash overlay
        _flashOverlay = new Border
        {
            Background = new SolidColorBrush(Colors.White),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        Children.Add(_flashOverlay);

        // Frosted loading / reconnecting overlay
        _loadingRing = new ProgressRing { IsActive = true, Width = 38, Height = 38, Foreground = new SolidColorBrush(Color.FromArgb(255, 0, 212, 170)) };
        _loadingTitle = new TextBlock { FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Center };
        _loadingSubtitle = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(255, 152, 164, 186)), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _retryDots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        var loadCard = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(228, 17, 21, 30)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(180, 48, 58, 78)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(28, 22, 28, 22),
            MaxWidth = 380,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 12,
                Children = { _loadingRing, _loadingTitle, _loadingSubtitle, _retryDots },
            },
        };
        _loadingOverlay = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(165, 9, 11, 15)),
            Visibility = Visibility.Collapsed,
        };
        _loadingOverlay.Children.Add(loadCard);
        Children.Add(_loadingOverlay);

        SizeChanged += (_, _) => { ComputeDrawRect(); RedrawOverlay(); };
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerReleased;
        PointerWheelChanged += OnWheelChanged;
        DoubleTapped += OnDoubleTapped;
        _focusReticleTimer.Tick += (_, _) =>
        {
            _focusReticleTimer.Stop();
            _focusPointNorm = null;
            RedrawOverlay();
        };
    }

    public void SetPlaceholder(string text)
    {
        _placeholder = text;
        _placeholderText.Text = text;
    }

    public void SetMonitorSettings(MonitorSettings ms)
    {
        _monitor = ms;
        RedrawOverlay();
    }

    public void ClearFrame()
    {
        _videoImage.Source = null;
        _placeholderText.Visibility = Visibility.Visible;
        _hudTL.Visibility = Visibility.Collapsed;
        _hudTR.Visibility = Visibility.Collapsed;
        _hudBL.Visibility = Visibility.Collapsed;
        _hudBR.Visibility = Visibility.Collapsed;
        _trackBox = null;
        _trackState = "idle";
        RedrawOverlay();
    }

    public void UpdateHud(string text) => UpdateHudCorners(text, "", "", "");

    public void UpdateHudCorners(string tl, string tr, string bl, string br)
    {
        bool show = _monitor.ShowHud;
        ApplyHudCorner(_hudTL, _hudTextTL, show ? tl : "");
        ApplyHudCorner(_hudTR, _hudTextTR, show ? tr : "");
        ApplyHudCorner(_hudBL, _hudTextBL, show ? bl : "");
        ApplyHudCorner(_hudBR, _hudTextBR, show ? br : "");
    }

    private static Border CreateHudCorner(HorizontalAlignment ha, VerticalAlignment va, Thickness margin, TextAlignment align, out TextBlock tb)
    {
        tb = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11,
            TextAlignment = align,
            LineHeight = 16,
            Foreground = new SolidColorBrush(Color.FromArgb(240, 232, 236, 242)),
        };
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(170, 14, 18, 26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 48, 56, 74)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = margin,
            HorizontalAlignment = ha,
            VerticalAlignment = va,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = tb,
        };
    }

    private static void ApplyHudCorner(Border border, TextBlock tb, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            border.Visibility = Visibility.Collapsed;
            return;
        }
        tb.Text = text;
        border.Visibility = Visibility.Visible;
    }

    public void SetTrackingOverlay(TrackRect? box, string state, string label, (double X, double Y)? targetNorm, int frameW, int frameH)
    {
        _trackBox = box;
        _trackState = state;
        _trackLabel = label;
        _trackTarget = targetNorm;
        _frameDims = (frameW, frameH);
        RedrawOverlay();
    }

    public void SetCountdown(int remaining)
    {
        if (remaining > 0)
        {
            _countdownText.Text = remaining.ToString();
            _countdownOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            _countdownOverlay.Visibility = Visibility.Collapsed;
        }
    }

    public void SetFlashAlpha(double alpha)
    {
        _flashOverlay.Opacity = Math.Clamp(alpha, 0.0, 1.0);
    }

    public void SetLoading(bool visible, string title = "", string subtitle = "", int attempt = 0, int maxAttempts = 0)
    {
        _loading = visible;
        _loadingOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _loadingRing.IsActive = visible;
        if (visible)
        {
            _loadingTitle.Text = title;
            _loadingSubtitle.Text = subtitle;
            _retryDots.Children.Clear();
            if (maxAttempts > 1)
            {
                for (int i = 1; i <= maxAttempts; i++)
                {
                    _retryDots.Children.Add(new Ellipse
                    {
                        Width = 8, Height = 8,
                        Fill = new SolidColorBrush(i <= attempt
                            ? Color.FromArgb(255, 0, 212, 170)
                            : Color.FromArgb(255, 58, 66, 84)),
                    });
                }
            }
            if (_gimbalDragging || _roiDragging)
            {
                _gimbalDragging = false;
                _roiDragging = false;
                DragVectorChanged?.Invoke(0, 0);
            }
        }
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
            _videoImage.Source = _wb;
            _placeholderText.Visibility = Visibility.Collapsed;
            ComputeDrawRect();
            RedrawOverlay();
        }
        using var bgra = new Mat();
        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
        using (var stream = _wb.PixelBuffer.AsStream())
        {
            int len = w * h * 4;
            if (bgra.IsContinuous())
            {
                var span = new ReadOnlySpan<byte>(bgra.DataPointer, len);
                stream.Seek(0, SeekOrigin.Begin);
                stream.Write(span);
            }
            else
            {
                stream.Seek(0, SeekOrigin.Begin);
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
        if (_wb == null || _wbW != w || _wbH != h)
        {
            _wb = new WriteableBitmap(w, h);
            _wbW = w;
            _wbH = h;
            _videoImage.Source = _wb;
            _placeholderText.Visibility = Visibility.Collapsed;
            ComputeDrawRect();
            RedrawOverlay();
        }
        using (var stream = _wb.PixelBuffer.AsStream())
        {
            stream.Seek(0, SeekOrigin.Begin);
            stream.Write(bgraBytes, 0, w * h * 4);
        }
        _wb.Invalidate();
    }

    private void ComputeDrawRect()
    {
        double cw = ActualWidth, ch = ActualHeight;
        if (cw <= 1 || ch <= 1 || _wbW <= 0 || _wbH <= 0)
        {
            _drawRect = new global::Windows.Foundation.Rect(0, 0, Math.Max(1, cw), Math.Max(1, ch));
            return;
        }
        double scale = Math.Min(cw / _wbW, ch / _wbH);
        double dw = _wbW * scale, dh = _wbH * scale;
        _drawRect = new global::Windows.Foundation.Rect((cw - dw) * 0.5, (ch - dh) * 0.5, dw, dh);
    }

    private WpfPoint NormalizePoint(WpfPoint pt)
    {
        double x = (_drawRect.Width > 0) ? (pt.X - _drawRect.X) / _drawRect.Width : 0.5;
        double y = (_drawRect.Height > 0) ? (pt.Y - _drawRect.Y) / _drawRect.Height : 0.5;
        return new WpfPoint(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_loading) return;
        var ptr = e.GetCurrentPoint(this);
        if (!ptr.Properties.IsLeftButtonPressed) return;
        var pos = ptr.Position;
        _activePointerId = e.Pointer.PointerId;
        _dragAnchor = pos;
        _dragCurrent = pos;
        CapturePointer(e.Pointer);

        bool shift = e.KeyModifiers.HasFlag(global::Windows.System.VirtualKeyModifiers.Shift);
        if (_boxSelectMode || shift)
            _roiDragging = true;
        else
            _gimbalDragging = true;

        RedrawOverlay();
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _activePointerId) return;
        _dragCurrent = e.GetCurrentPoint(this).Position;

        if (_gimbalDragging)
        {
            double dx = _dragCurrent.X - _dragAnchor.X;
            double dy = _dragCurrent.Y - _dragAnchor.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist < 10.0)
            {
                DragVectorChanged?.Invoke(0, 0);
            }
            else
            {
                const double maxR = 110.0;
                double mag = Math.Min(1.0, (dist - 10.0) / (maxR - 10.0));
                double nx = (dx / dist) * mag;
                double ny = -(dy / dist) * mag;
                DragVectorChanged?.Invoke(nx, ny);
            }
            RedrawOverlay();
            e.Handled = true;
        }
        else if (_roiDragging)
        {
            RedrawOverlay();
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_gimbalDragging && !_roiDragging) return;
        try { ReleasePointerCapture(e.Pointer); } catch { }

        if (_gimbalDragging)
        {
            _gimbalDragging = false;
            DragVectorChanged?.Invoke(0, 0);
            double dx = _dragCurrent.X - _dragAnchor.X;
            double dy = _dragCurrent.Y - _dragAnchor.Y;
            if (_tapFocusMode && Math.Sqrt(dx * dx + dy * dy) < 8.0)
            {
                var p = NormalizePoint(_dragCurrent);
                _focusPointNorm = p;
                _focusReticleTimer.Stop();
                _focusReticleTimer.Start();
                PointClicked?.Invoke(p.X, p.Y);
            }
        }
        else if (_roiDragging)
        {
            _roiDragging = false;
            var p1 = NormalizePoint(_dragAnchor);
            var p2 = NormalizePoint(_dragCurrent);
            double x = Math.Min(p1.X, p2.X), y = Math.Min(p1.Y, p2.Y);
            double w = Math.Abs(p2.X - p1.X), h = Math.Abs(p2.Y - p1.Y);
            if (w >= 0.025 && h >= 0.025)
                RoiSelected?.Invoke(new NormRect(x, y, w, h));
        }
        RedrawOverlay();
        e.Handled = true;
    }

    private void OnWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_loading) return;
        int delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            ZoomWheelRequested?.Invoke(delta > 0 ? 30 : -30);
            e.Handled = true;
        }
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_loading) return;
        var p = NormalizePoint(e.GetPosition(this));
        DoubleClickTarget?.Invoke(p.X, p.Y);
    }

    private void RedrawOverlay()
    {
        _overlay.Children.Clear();
        ComputeDrawRect();
        var r = _drawRect;

        // 1) Composition guides
        var gBrush = new SolidColorBrush(Color.FromArgb(120, 255, 255, 255));
        switch (_monitor.GridMode)
        {
            case "thirds":
                AddLine(r.X + r.Width / 3, r.Y, r.X + r.Width / 3, r.Y + r.Height, gBrush);
                AddLine(r.X + r.Width * 2 / 3, r.Y, r.X + r.Width * 2 / 3, r.Y + r.Height, gBrush);
                AddLine(r.X, r.Y + r.Height / 3, r.X + r.Width, r.Y + r.Height / 3, gBrush);
                AddLine(r.X, r.Y + r.Height * 2 / 3, r.X + r.Width, r.Y + r.Height * 2 / 3, gBrush);
                break;
            case "golden":
                AddLine(r.X + r.Width * 0.382, r.Y, r.X + r.Width * 0.382, r.Y + r.Height, gBrush);
                AddLine(r.X + r.Width * 0.618, r.Y, r.X + r.Width * 0.618, r.Y + r.Height, gBrush);
                AddLine(r.X, r.Y + r.Height * 0.382, r.X + r.Width, r.Y + r.Height * 0.382, gBrush);
                AddLine(r.X, r.Y + r.Height * 0.618, r.X + r.Width, r.Y + r.Height * 0.618, gBrush);
                break;
            case "crosshair":
                double cx = r.X + r.Width * 0.5, cy = r.Y + r.Height * 0.5;
                AddLine(cx - 28, cy, cx + 28, cy, gBrush, 1.5);
                AddLine(cx, cy - 28, cx, cy + 28, gBrush, 1.5);
                break;
            case "safe":
                AddRect(r.X + r.Width * 0.05, r.Y + r.Height * 0.05, r.Width * 0.90, r.Height * 0.90, gBrush);
                AddRect(r.X + r.Width * 0.10, r.Y + r.Height * 0.10, r.Width * 0.80, r.Height * 0.80, new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)), dashed: true);
                break;
            case "vertical_9_16":
                double vw = Math.Min(r.Width, r.Height * 9.0 / 16.0);
                double vx = r.X + (r.Width - vw) * 0.5;
                var dim = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0));
                AddFilledRect(r.X, r.Y, Math.Max(0, vx - r.X), r.Height, dim);
                AddFilledRect(vx + vw, r.Y, Math.Max(0, r.X + r.Width - (vx + vw)), r.Height, dim);
                AddRect(vx, r.Y, vw, r.Height, new SolidColorBrush(Color.FromArgb(200, 0, 212, 170)), thickness: 1.5);
                break;
        }

        // 2) Active tracking target crosshair
        if (_trackTarget.HasValue && _trackState is "tracking" or "lost")
        {
            double tx = r.X + _trackTarget.Value.X * r.Width;
            double ty = r.Y + _trackTarget.Value.Y * r.Height;
            var tBrush = new SolidColorBrush(Color.FromArgb(140, 245, 166, 35));
            AddLine(tx - 10, ty, tx + 10, ty, tBrush, 1.2);
            AddLine(tx, ty - 10, tx, ty + 10, tBrush, 1.2);
        }

        // 3) Active tracking bounding box
        if (_trackBox.HasValue && _frameDims.W > 0 && _frameDims.H > 0)
        {
            var b = _trackBox.Value;
            double bx = r.X + (b.X / (double)_frameDims.W) * r.Width;
            double by = r.Y + (b.Y / (double)_frameDims.H) * r.Height;
            double bw = (b.Width / (double)_frameDims.W) * r.Width;
            double bh = (b.Height / (double)_frameDims.H) * r.Height;
            var col = _trackState == "tracking"
                ? Color.FromArgb(255, 0, 224, 175)
                : Color.FromArgb(255, 255, 190, 64);
            var bBrush = new SolidColorBrush(col);
            AddRect(bx, by, bw, bh, bBrush, thickness: 2, dashed: _trackState != "tracking");
            if (!string.IsNullOrEmpty(_trackLabel))
            {
                var tag = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(215, 12, 16, 24)),
                    BorderBrush = bBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2),
                    Child = new TextBlock { Text = _trackLabel, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = bBrush },
                };
                Canvas.SetLeft(tag, bx);
                Canvas.SetTop(tag, Math.Max(4, by - 24));
                _overlay.Children.Add(tag);
            }
        }

        // 4) ROI drag selection rectangle
        if (_roiDragging)
        {
            double x = Math.Min(_dragAnchor.X, _dragCurrent.X);
            double y = Math.Min(_dragAnchor.Y, _dragCurrent.Y);
            double w = Math.Abs(_dragCurrent.X - _dragAnchor.X);
            double h = Math.Abs(_dragCurrent.Y - _dragAnchor.Y);
            AddFilledRect(x, y, w, h, new SolidColorBrush(Color.FromArgb(40, 0, 212, 170)));
            AddRect(x, y, w, h, new SolidColorBrush(Color.FromArgb(255, 0, 212, 170)), thickness: 2, dashed: true);
        }
        else if (_boxSelectMode && !_loading)
        {
            var hint = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(200, 0, 196, 158)),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 5, 12, 5),
                Child = new TextBlock { Text = Loc.T("canvas_box_hint"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromArgb(255, 10, 20, 18)) },
            };
            Canvas.SetLeft(hint, Math.Max(12, r.X + r.Width * 0.5 - 108));
            Canvas.SetTop(hint, r.Y + 14);
            _overlay.Children.Add(hint);
        }

        // 4b) Brief tap-focus / spot-metering reticle
        if (_focusPointNorm.HasValue)
        {
            double fx = r.X + _focusPointNorm.Value.X * r.Width;
            double fy = r.Y + _focusPointNorm.Value.Y * r.Height;
            var fBrush = new SolidColorBrush(Color.FromArgb(235, 255, 200, 64));
            AddRect(fx - 20, fy - 20, 40, 40, fBrush, thickness: 1.8);
            AddLine(fx - 26, fy, fx - 14, fy, fBrush, 1.5);
            AddLine(fx + 14, fy, fx + 26, fy, fBrush, 1.5);
            AddLine(fx, fy - 26, fx, fy - 14, fBrush, 1.5);
            AddLine(fx, fy + 14, fx, fy + 26, fBrush, 1.5);
        }

        // 5) Circular gimbal drag reticle (respects ShowDragIndicator toggle)
        if (_gimbalDragging && _showDragIndicator)
        {
            double dx = _dragCurrent.X - _dragAnchor.X;
            double dy = _dragCurrent.Y - _dragAnchor.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            const double maxR = 110.0;
            double cx = _dragAnchor.X, cy = _dragAnchor.Y;
            double ex = dist > maxR ? cx + dx / dist * maxR : _dragCurrent.X;
            double ey = dist > maxR ? cy + dy / dist * maxR : _dragCurrent.Y;

            var accent = _dragInverted ? Color.FromArgb(220, 245, 166, 35) : Color.FromArgb(220, 0, 212, 170);
            var ring = new Ellipse
            {
                Width = 22, Height = 22,
                Stroke = new SolidColorBrush(accent),
                StrokeThickness = 1.5,
                Fill = new SolidColorBrush(Color.FromArgb(55, accent.R, accent.G, accent.B)),
            };
            Canvas.SetLeft(ring, cx - 11); Canvas.SetTop(ring, cy - 11);
            _overlay.Children.Add(ring);

            if (dist >= 10.0)
            {
                AddLine(cx, cy, ex, ey, new SolidColorBrush(accent), 2.0);
                var dot = new Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(accent) };
                Canvas.SetLeft(dot, ex - 5); Canvas.SetTop(dot, ey - 5);
                _overlay.Children.Add(dot);
            }
        }
    }

    private void AddLine(double x1, double y1, double x2, double y2, Brush brush, double thickness = 1.0)
    {
        _overlay.Children.Add(new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = brush, StrokeThickness = thickness });
    }

    private void AddRect(double x, double y, double w, double h, Brush stroke, double thickness = 1.0, bool dashed = false)
    {
        var rect = new Rectangle { Width = Math.Max(0, w), Height = Math.Max(0, h), Stroke = stroke, StrokeThickness = thickness };
        if (dashed) rect.StrokeDashArray = new DoubleCollection { 5, 4 };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        _overlay.Children.Add(rect);
    }

    private void AddFilledRect(double x, double y, double w, double h, Brush fill)
    {
        var rect = new Rectangle { Width = Math.Max(0, w), Height = Math.Max(0, h), Fill = fill };
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        _overlay.Children.Add(rect);
    }
}
