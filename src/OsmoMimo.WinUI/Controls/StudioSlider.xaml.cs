using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using OsmoMimo.Core.Localization;

namespace OsmoMimo.WinUI.Controls;

/// <summary>Compact labeled slider with monospace readout badge and Lightroom-style double-click reset.</summary>
public sealed partial class StudioSlider : UserControl
{
    public event Action<int>? ValueChanged;
    public event Action<int>? ResetRequested;
    public event Action<bool>? DragStateChanged;

    private Func<int, string> _formatter = v => v.ToString();
    private int _defaultValue;
    private bool _customReset;
    private bool _suppress;

    /// <summary>Optional custom mouse-wheel step override (0 = default WinUI behavior).</summary>
    public int WheelStepOverride { get; set; }

    public StudioSlider()
    {
        InitializeComponent();
        InnerSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(OnSliderPointerPressed), true);
        InnerSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnSliderPointerReleased), true);
        InnerSlider.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnSliderPointerWheel), true);
    }

    private void OnSliderPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        if (WheelStepOverride <= 0 || !IsEnabled) return;
        int d = e.GetCurrentPoint(InnerSlider).Properties.MouseWheelDelta;
        if (d == 0) return;
        int next = Math.Clamp(Value + (d > 0 ? WheelStepOverride : -WheelStepOverride), Minimum, Maximum);
        if (next != Value) InnerSlider.Value = next;
        e.Handled = true;
    }

    public int Minimum => (int)InnerSlider.Minimum;
    public int Maximum => (int)InnerSlider.Maximum;
    public int Value
    {
        get => (int)Math.Round(InnerSlider.Value);
        set => SetValueSilent(value);
    }

    public void Configure(string title, int min, int max, int value, Func<int, string> formatter, int? defaultValue = null, bool customReset = false)
    {
        _formatter = formatter;
        _defaultValue = defaultValue ?? value;
        _customReset = customReset;
        TitleText.Text = title;
        _suppress = true;
        InnerSlider.Minimum = min;
        InnerSlider.Maximum = max;
        InnerSlider.Value = Math.Clamp(value, min, max);
        BadgeText.Text = _formatter(Math.Clamp(value, min, max));
        _suppress = false;
        RefreshTooltip();
    }

    public void SetTitle(string title)
    {
        TitleText.Text = title;
        RefreshTooltip();
    }

    public void SetDefaultValue(int defVal)
    {
        _defaultValue = defVal;
        RefreshTooltip();
    }

    public void SetRangeSilent(int min, int max)
    {
        _suppress = true;
        InnerSlider.Minimum = min;
        InnerSlider.Maximum = max;
        int clamped = Math.Clamp((int)Math.Round(InnerSlider.Value), min, max);
        InnerSlider.Value = clamped;
        BadgeText.Text = _formatter(clamped);
        _suppress = false;
    }

    public void SetValueSilent(int value)
    {
        _suppress = true;
        int clamped = Math.Clamp(value, (int)InnerSlider.Minimum, (int)InnerSlider.Maximum);
        InnerSlider.Value = clamped;
        BadgeText.Text = _formatter(clamped);
        _suppress = false;
    }

    private void RefreshTooltip()
    {
        ToolTipService.SetToolTip(this, Loc.F("tip_slider_reset", _formatter(_defaultValue)));
    }

    private void OnInnerValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        int v = (int)Math.Round(e.NewValue);
        BadgeText.Text = _formatter(v);
        if (!_suppress) ValueChanged?.Invoke(v);
    }

    private void OnResetDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!IsEnabled) return;
        e.Handled = true;
        int dv = Math.Clamp(_defaultValue, (int)InnerSlider.Minimum, (int)InnerSlider.Maximum);
        if (_customReset)
        {
            ResetRequested?.Invoke(dv);
        }
        else
        {
            InnerSlider.Value = dv;
            ResetRequested?.Invoke(dv);
        }
    }

    private void OnSliderPointerPressed(object sender, PointerRoutedEventArgs e) => DragStateChanged?.Invoke(true);
    private void OnSliderPointerReleased(object sender, PointerRoutedEventArgs e) => DragStateChanged?.Invoke(false);
}
