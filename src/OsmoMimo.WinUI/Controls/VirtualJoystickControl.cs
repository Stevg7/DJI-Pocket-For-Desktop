using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OsmoMimo.Core.Localization;
using Windows.Foundation;
using Windows.UI;

namespace OsmoMimo.WinUI.Controls;

/// <summary>Smooth radial virtual joystick outputting normalized vector (-1..1, -1..1).</summary>
public sealed class VirtualJoystickControl : Canvas
{
    public event Action<double, double>? VectorChanged;

    private const double PadSize = 152;
    private const double MaxRadius = 52;
    private const double PuckRadius = 21;

    private readonly Ellipse _puck;
    private readonly Line _vecLine;
    private readonly TextBlock _lblUp, _lblDown, _lblLeft, _lblRight;
    private bool _dragging;
    private uint _pointerId;
    private bool _isEnabled = true;

    public bool IsEnabled
    {
        get => _isEnabled;
        set { _isEnabled = value; Opacity = value ? 1.0 : 0.45; }
    }

    public VirtualJoystickControl()
    {
        Width = PadSize;
        Height = PadSize;
        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

        double cx = PadSize * 0.5, cy = PadSize * 0.5;
        var bg = new Ellipse
        {
            Width = PadSize - 4, Height = PadSize - 4,
            Fill = new SolidColorBrush(Color.FromArgb(255, 22, 26, 36)),
            Stroke = new SolidColorBrush(Color.FromArgb(255, 49, 57, 76)),
            StrokeThickness = 1.5,
        };
        SetLeft(bg, 2); SetTop(bg, 2); Children.Add(bg);

        foreach (double r in new[] { MaxRadius, MaxRadius * 0.52 })
        {
            var ring = new Ellipse
            {
                Width = r * 2, Height = r * 2,
                Stroke = new SolidColorBrush(Color.FromArgb(140, 56, 66, 88)),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 3 },
            };
            SetLeft(ring, cx - r); SetTop(ring, cy - r); Children.Add(ring);
        }

        var crossColor = new SolidColorBrush(Color.FromArgb(140, 62, 72, 95));
        Children.Add(new Line { X1 = cx - MaxRadius - 8, Y1 = cy, X2 = cx + MaxRadius + 8, Y2 = cy, Stroke = crossColor, StrokeThickness = 1 });
        Children.Add(new Line { X1 = cx, Y1 = cy - MaxRadius - 8, X2 = cx, Y2 = cy + MaxRadius + 8, Stroke = crossColor, StrokeThickness = 1 });

        TextBlock Label(string txt, double x, double y)
        {
            var tb = new TextBlock { Text = txt, FontSize = 10, Foreground = new SolidColorBrush(Color.FromArgb(255, 128, 140, 162)) };
            SetLeft(tb, x); SetTop(tb, y); Children.Add(tb);
            return tb;
        }
        _lblUp = Label(Loc.T("joy_up"), cx - 5, 7);
        _lblDown = Label(Loc.T("joy_down"), cx - 5, PadSize - 21);
        _lblLeft = Label(Loc.T("joy_left"), 8, cy - 8);
        _lblRight = Label(Loc.T("joy_right"), PadSize - 20, cy - 8);

        _vecLine = new Line
        {
            X1 = cx, Y1 = cy, X2 = cx, Y2 = cy,
            Stroke = new SolidColorBrush(Color.FromArgb(190, 0, 212, 170)),
            StrokeThickness = 2,
        };
        Children.Add(_vecLine);

        _puck = new Ellipse
        {
            Width = PuckRadius * 2, Height = PuckRadius * 2,
            Fill = new SolidColorBrush(Color.FromArgb(255, 58, 67, 88)),
            Stroke = new SolidColorBrush(Color.FromArgb(255, 118, 132, 162)),
            StrokeThickness = 2,
        };
        SetPuckPos(cx, cy);
        Children.Add(_puck);

        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerReleased;
    }

    public void RefreshLocalization()
    {
        _lblUp.Text = Loc.T("joy_up");
        _lblDown.Text = Loc.T("joy_down");
        _lblLeft.Text = Loc.T("joy_left");
        _lblRight.Text = Loc.T("joy_right");
    }

    private void SetPuckPos(double px, double py)
    {
        SetLeft(_puck, px - PuckRadius);
        SetTop(_puck, py - PuckRadius);
        _vecLine.X2 = px;
        _vecLine.Y2 = py;
    }

    private void UpdateFromPoint(Point pt)
    {
        double cx = PadSize * 0.5, cy = PadSize * 0.5;
        double dx = pt.X - cx, dy = pt.Y - cy;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist > MaxRadius)
        {
            dx = dx / dist * MaxRadius;
            dy = dy / dist * MaxRadius;
        }
        SetPuckPos(cx + dx, cy + dy);
        double nx = dx / MaxRadius;
        double ny = -dy / MaxRadius; // +ny = tilt up
        if (Math.Abs(nx) < 0.05) nx = 0;
        if (Math.Abs(ny) < 0.05) ny = 0;
        VectorChanged?.Invoke(nx, ny);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled) return;
        _dragging = true;
        _pointerId = e.Pointer.PointerId;
        CapturePointer(e.Pointer);
        _puck.Stroke = new SolidColorBrush(Color.FromArgb(255, 0, 212, 170));
        _puck.Fill = new SolidColorBrush(Color.FromArgb(255, 42, 74, 72));
        UpdateFromPoint(e.GetCurrentPoint(this).Position);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || e.Pointer.PointerId != _pointerId) return;
        UpdateFromPoint(e.GetCurrentPoint(this).Position);
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        try { ReleasePointerCapture(e.Pointer); } catch { }
        double cx = PadSize * 0.5, cy = PadSize * 0.5;
        SetPuckPos(cx, cy);
        _puck.Stroke = new SolidColorBrush(Color.FromArgb(255, 118, 132, 162));
        _puck.Fill = new SolidColorBrush(Color.FromArgb(255, 58, 67, 88));
        VectorChanged?.Invoke(0, 0);
        e.Handled = true;
    }
}
