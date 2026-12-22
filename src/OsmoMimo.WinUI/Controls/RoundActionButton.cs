using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace OsmoMimo.WinUI.Controls;

/// <summary>Anti-aliased concentric shutter or record button matching DJI Mimo aesthetics.</summary>
public sealed class RoundActionButton : Grid
{
    public event Action? Clicked;

    private readonly Ellipse _outerRing;
    private readonly Rectangle _innerShape;
    private bool _isRecord;
    private bool _isRecording;
    private bool _hover;
    private bool _isEnabled = true;

    public bool IsRecordMode
    {
        get => _isRecord;
        set { _isRecord = value; UpdateVisual(); }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set { _isEnabled = value; Opacity = value ? 1.0 : 0.45; }
    }

    public bool IsRecording
    {
        get => _isRecording;
        set { _isRecording = value; UpdateVisual(); }
    }

    public RoundActionButton() : this(false) { }

    public RoundActionButton(bool isRecord)
    {
        _isRecord = isRecord;
        Width = 40;
        Height = 40;
        Background = new SolidColorBrush(Colors.Transparent);

        _outerRing = new Ellipse
        {
            Width = 38,
            Height = 38,
            StrokeThickness = 2.5,
            Fill = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
        };
        _innerShape = new Rectangle
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Children.Add(_outerRing);
        Children.Add(_innerShape);
        UpdateVisual();

        PointerEntered += (_, _) => { _hover = true; UpdateVisual(); };
        PointerExited += (_, _) => { _hover = false; UpdateVisual(); };
        PointerPressed += (_, e) =>
        {
            if (!IsEnabled) return;
            e.Handled = true;
            Opacity = 0.80;
        };
        PointerReleased += (_, e) =>
        {
            if (!IsEnabled) return;
            Opacity = 1.0;
            Clicked?.Invoke();
            e.Handled = true;
        };
    }

    private void UpdateVisual()
    {
        if (!_isRecord)
        {
            _outerRing.Stroke = new SolidColorBrush(_hover ? Color.FromArgb(255, 0, 212, 170) : Color.FromArgb(255, 110, 120, 144));
            _outerRing.Fill = new SolidColorBrush(Color.FromArgb(24, 240, 244, 252));
            _innerShape.Width = 28;
            _innerShape.Height = 28;
            _innerShape.RadiusX = 14;
            _innerShape.RadiusY = 14;
            _innerShape.Fill = new SolidColorBrush(_hover ? Colors.White : Color.FromArgb(255, 242, 245, 250));
        }
        else if (_isRecording)
        {
            _outerRing.Stroke = new SolidColorBrush(Color.FromArgb(255, 255, 148, 142));
            _outerRing.Fill = new SolidColorBrush(Color.FromArgb(46, 255, 59, 48));
            _innerShape.Width = 15;
            _innerShape.Height = 15;
            _innerShape.RadiusX = 4;
            _innerShape.RadiusY = 4;
            _innerShape.Fill = new SolidColorBrush(Color.FromArgb(255, 255, 59, 48));
        }
        else
        {
            _outerRing.Stroke = new SolidColorBrush(_hover ? Color.FromArgb(255, 148, 160, 186) : Color.FromArgb(255, 96, 106, 128));
            _outerRing.Fill = new SolidColorBrush(Color.FromArgb(24, 230, 57, 70));
            _innerShape.Width = 28;
            _innerShape.Height = 28;
            _innerShape.RadiusX = 14;
            _innerShape.RadiusY = 14;
            _innerShape.Fill = new SolidColorBrush(_hover ? Color.FromArgb(255, 255, 76, 89) : Color.FromArgb(255, 230, 57, 70));
        }
    }
}
