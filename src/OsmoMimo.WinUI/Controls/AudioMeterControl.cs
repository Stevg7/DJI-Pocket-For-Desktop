using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace OsmoMimo.WinUI.Controls;

/// <summary>Smooth stereo L/R audio peak meter with peak-hold ticks and mute dimming.</summary>
public sealed class AudioMeterControl : Grid
{
    private readonly Rectangle _fillL, _fillR, _holdL, _holdR;
    private readonly Border _trackL, _trackR;
    private float _left, _right, _peakHoldL, _peakHoldR;
    private bool _muted;

    public AudioMeterControl()
    {
        Height = 32;
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(4) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lblL = new TextBlock { Text = "L", FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 149, 168)), VerticalAlignment = VerticalAlignment.Center };
        var lblR = new TextBlock { Text = "R", FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromArgb(255, 138, 149, 168)), VerticalAlignment = VerticalAlignment.Center };
        SetRow(lblL, 0); SetRow(lblR, 2);
        Children.Add(lblL); Children.Add(lblR);

        var meterGrad = new LinearGradientBrush
        {
            StartPoint = new global::Windows.Foundation.Point(0, 0),
            EndPoint = new global::Windows.Foundation.Point(1, 0),
        };
        meterGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 0, 212, 170), Offset = 0.0 });
        meterGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 245, 198, 40), Offset = 0.72 });
        meterGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 255, 77, 79), Offset = 0.96 });

        (_trackL, _fillL, _holdL) = MakeBar(meterGrad);
        (_trackR, _fillR, _holdR) = MakeBar(meterGrad);
        SetRow(_trackL, 0); SetColumn(_trackL, 1);
        SetRow(_trackR, 2); SetColumn(_trackR, 1);
        Children.Add(_trackL); Children.Add(_trackR);

        SizeChanged += (_, _) => Redraw();
    }

    private static (Border Track, Rectangle Fill, Rectangle Hold) MakeBar(Brush grad)
    {
        var grid = new Grid();
        var fill = new Rectangle { HorizontalAlignment = HorizontalAlignment.Left, RadiusX = 3, RadiusY = 3, Fill = grad, Width = 0 };
        var hold = new Rectangle { HorizontalAlignment = HorizontalAlignment.Left, Width = 2, Fill = new SolidColorBrush(Colors.White), Opacity = 0.85 };
        grid.Children.Add(fill);
        grid.Children.Add(hold);
        var track = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 19, 23, 33)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 38, 44, 59)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = grid,
        };
        return (track, fill, hold);
    }

    public void UpdateLevels(float left, float right, bool muted)
    {
        _left = Math.Clamp(left, 0f, 1f);
        _right = Math.Clamp(right, 0f, 1f);
        _muted = muted;
        _peakHoldL = _left >= _peakHoldL ? _left : Math.Max(0f, _peakHoldL - 0.015f);
        _peakHoldR = _right >= _peakHoldR ? _right : Math.Max(0f, _peakHoldR - 0.015f);
        Redraw();
    }

    private void Redraw()
    {
        double w = Math.Max(0, _trackL.ActualWidth - 2);
        double op = _muted ? 0.30 : 1.0;
        _fillL.Opacity = op;
        _fillR.Opacity = op;
        _fillL.Width = w * Math.Pow(_left, 0.72);
        _fillR.Width = w * Math.Pow(_right, 0.72);
        double hl = w * Math.Pow(_peakHoldL, 0.72);
        double hr = w * Math.Pow(_peakHoldR, 0.72);
        _holdL.Margin = new Thickness(Math.Max(0, hl - 2), 0, 0, 0);
        _holdR.Margin = new Thickness(Math.Max(0, hr - 2), 0, 0, 0);
        _holdL.Opacity = _peakHoldL > 0.02 ? op * 0.85 : 0;
        _holdR.Opacity = _peakHoldR > 0.02 ? op * 0.85 : 0;
    }
}
