using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenCvSharp;
using OsmoMimo.Core.Hardware;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Media;
using OsmoMimo.Core.Models;
using OsmoMimo.WinUI.Controls;
using OsmoMimo.WinUI.Windows;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace OsmoMimo.WinUI;

public sealed partial class MainWindow : Microsoft.UI.Xaml.Window
{
    private readonly AppSettings _settings;
    private readonly PocketHardwareService _hw = new();
    private readonly MediaCaptureService _capture = new();
    private readonly ColorPipeline _color = new();
    private readonly ScopesEngine _scopes = new();
    private readonly ObjectTrackerService _tracker = new();
    private readonly LocalRecorderService _recorder = new();
    private readonly ObsVirtualCamService _vcam = new();

    private PipMonitorWindow? _pip;
    private ProbeResult? _probeData;
    private List<VideoDeviceInfo> _videoDevices = new();
    private List<AudioDeviceInfo> _audioDevices = new();
    private readonly Dictionary<(int W, int H), Dictionary<int, List<string>>> _formatTree = new();

    private bool _connected;
    private bool _coopMode;
    private bool _suppressUiEvents;
    private (int W, int H) _selectedRes = (1920, 1080);
    private int _selectedFps = 30;
    private string _selectedCodec = "H264";
    private bool _switchingFormat;
    private bool _fallbackAttempted;
    private bool _confirmedExit;
    private bool _closeDialogOpen;
    private bool _skipSaveOnExit;
    private bool _audioAutoConnectDone;
    private bool _audioConnected;
    private string _selectedAudioId = "";
    private CaptureConfig? _lastGoodCfg;
    private CaptureConfig? _pendingCfg;
    private AxisPose _axesState = new(0, 0, 0, 100);
    private readonly Dictionary<string, bool> _userDraggingAxis = new() { ["pan"] = false, ["tilt"] = false, ["roll"] = false, ["zoom"] = false };

    private (double X, double Y) _joystickVec;
    private (double X, double Y) _canvasDragVec;
    private readonly HashSet<VirtualKey> _heldKeys = new();
    private readonly object _rawFrameLock = new();
    private readonly object _trackerLock = new();
    private long _lastFrameSeq = -1;
    private Mat? _lastRawFrame;
    private FrameStats _frameStats;
    private int _overlayPhase;
    private int _trackTick;
    private int _scopeTick;
    private TrackRect? _lastTrackBox;
    private string _lastTrackState = "idle";
    private string _lastTrackLabel = "";
    private (double X, double Y)? _lastTrackTarget;
    private int _countdownRemaining;
    private double _flashAlpha;
    private DateTime _toastUntil = DateTime.MinValue;
    private string _currentAudioName = "";

    private readonly DispatcherTimer _renderTimer = new();
    private readonly DispatcherTimer _hotplugTimer = new();
    private readonly DispatcherTimer _countdownTimer = new();
    private readonly DispatcherTimer _flashTimer = new();
    private readonly DispatcherTimer _switchWatchdog = new();
    private readonly DispatcherTimer _saveTimer = new();
    private bool _settingsDirty;

    private static readonly (string Key, string LocKey)[] GridModes =
    {
        ("none", "grid_none"),
        ("thirds", "grid_thirds"),
        ("golden", "grid_golden"),
        ("crosshair", "grid_crosshair"),
        ("safe", "grid_safe"),
        ("vertical_9_16", "grid_v916"),
    };

    public MainWindow()
    {
        _suppressUiEvents = true;
        InitializeComponent();
        Title = AppInfo.DisplayTitle;
        SystemBackdrop = new MicaBackdrop();
        ConfigureCustomCaptionBar();
        var ico = Path.Combine(AppContext.BaseDirectory, "Assets", "app_icon.ico");
        if (File.Exists(ico)) AppWindow.SetIcon(ico);
        ApplyDarkTitleBar();
        ResizeForDpi(1380, 880);
        AppWindow.Closing += OnAppWindowClosing;
        AppWindow.Changed += OnAppWindowChanged;
        Activated += OnWindowActivated;
        TitleDragArea.SizeChanged += (_, _) => UpdateDragRegion();
        CaptionButtons.SizeChanged += (_, _) => UpdateDragRegion();
        AppTitleBar.Loaded += (_, _) => UpdateDragRegion();

        _settings = AppSettings.Load();
        _settings.Tracking.Enabled = false;
        Loc.SetLanguage(_settings.Language, notify: false);
        Loc.LanguageChanged += () => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyLocalization);

        InitializeControlsFromSettings();
        ApplyLocalization();
        WireEvents();
        InitWifiUi();

        _renderTimer.Interval = TimeSpan.FromMilliseconds(16);
        _renderTimer.Tick += (_, _) => OnRenderTick();
        _renderTimer.Start();

        _hotplugTimer.Interval = TimeSpan.FromMilliseconds(2500);
        _hotplugTimer.Tick += (_, _) => CheckHotplug();

        _countdownTimer.Interval = TimeSpan.FromSeconds(1);
        _countdownTimer.Tick += (_, _) => OnCountdownTick();

        _flashTimer.Interval = TimeSpan.FromMilliseconds(20);
        _flashTimer.Tick += (_, _) => OnFlashTick();

        _switchWatchdog.Interval = TimeSpan.FromSeconds(15);
        _switchWatchdog.Tick += (_, _) => OnSwitchTimeout();

        _saveTimer.Interval = TimeSpan.FromMilliseconds(400);
        _saveTimer.Tick += (_, _) => FlushSettingsSave();

        _hw.Start();
        StartFramePipeline();
        DispatcherQueue.TryEnqueue(Bootstrap);
    }

    private void ConfigureCustomCaptionBar()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter op)
            {
                op.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
                op.IsMinimizable = true;
                op.IsMaximizable = true;
                op.IsResizable = true;
            }
        }
        catch { }
    }

    private void UpdateDragRegion()
    {
        try
        {
            if (TitleDragArea.ActualWidth <= 0 || AppTitleBar.ActualHeight <= 0) return;
            var hwnd = WindowNative.GetWindowHandle(this);
            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int dragW = (int)Math.Round(TitleDragArea.ActualWidth * scale);
            int dragH = (int)Math.Round(AppTitleBar.ActualHeight * scale);
            var ncp = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            ncp.SetRegionRects(NonClientRegionKind.Caption, new[] { new RectInt32(0, 0, dragW, dragH) });
            SyncMaxRestoreGlyph();
        }
        catch { }
    }

    private void SyncMaxRestoreGlyph()
    {
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            BtnMaxIcon.Glyph = op.State == OverlappedPresenterState.Maximized ? "\uE923" : "\uE922";
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange || args.DidSizeChange)
            UpdateDragRegion();
    }

    private void OnTitleBarDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        OnMaximizeRestoreClick(sender, e);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is OverlappedPresenter op) op.Minimize();
    }

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            if (op.State == OverlappedPresenterState.Maximized) op.Restore();
            else op.Maximize();
            SyncMaxRestoreGlyph();
        }
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
    {
        _ = ConfirmAndExitAsync();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_confirmedExit) return;
        args.Cancel = true;
        _ = ConfirmAndExitAsync();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
            ClearAllMotionInputs();
    }

    private void ClearAllMotionInputs()
    {
        _heldKeys.Clear();
        _joystickVec = (0, 0);
        _canvasDragVec = (0, 0);
        _hw.StopMotion();
        if (_wifi.IsConnected)
            _wifi.SetJoystickNormalized(0, 0);
    }

    private void SaveSettingsDebounced()
    {
        _settingsDirty = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void FlushSettingsSave()
    {
        _saveTimer.Stop();
        if (!_settingsDirty || _skipSaveOnExit) return;
        _settingsDirty = false;
        _settings.Save();
    }

    private async Task ConfirmAndExitAsync()
    {
        if (_closeDialogOpen || _confirmedExit) return;
        ClearAllMotionInputs();
        if (Content.XamlRoot == null)
        {
            _confirmedExit = true;
            Close();
            return;
        }
        _closeDialogOpen = true;
        try
        {
            string msg = _recorder.IsRecording
                ? Loc.T("exit_msg_recording")
                : Loc.T("exit_msg_normal");
            var dlg = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = Loc.T("exit_title"),
                Content = new TextBlock
                {
                    Text = msg,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                },
                PrimaryButtonText = Loc.T("exit_confirm"),
                CloseButtonText = Loc.T("btn_cancel"),
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = ElementTheme.Dark,
            };
            var res = await DialogHelper.ShowSafeAsync(dlg, replaceExisting: true);
            if (res == ContentDialogResult.Primary)
            {
                _confirmedExit = true;
                Close();
            }
        }
        finally
        {
            _closeDialogOpen = false;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void ResizeForDpi(int logicalWidth, int logicalHeight)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int w = (int)Math.Round(logicalWidth * scale);
            int h = (int)Math.Round(logicalHeight * scale);
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            w = Math.Min(w, area.Width - 24);
            h = Math.Min(h, area.Height - 24);
            AppWindow.Resize(new SizeInt32(w, h));
        }
        catch
        {
            AppWindow.Resize(new SizeInt32(logicalWidth, logicalHeight));
        }
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMUTABLE_DARK_MODE
        }
        catch { }
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var tb = AppWindow.TitleBar;
                var fg = Color.FromArgb(255, 240, 244, 250);
                var fgMuted = Color.FromArgb(255, 140, 148, 162);
                tb.ButtonBackgroundColor = Color.FromArgb(0, 0, 0, 0);
                tb.ButtonInactiveBackgroundColor = Color.FromArgb(0, 0, 0, 0);
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveForegroundColor = fgMuted;
                tb.ButtonHoverBackgroundColor = Color.FromArgb(26, 255, 255, 255);
                tb.ButtonHoverForegroundColor = Color.FromArgb(255, 255, 255, 255);
                tb.ButtonPressedBackgroundColor = Color.FromArgb(18, 255, 255, 255);
            }
        }
        catch { }
    }

    private void InitializeControlsFromSettings()
    {
        _suppressUiEvents = true;

        // Sliders
        SlPan.Configure("平移 Pan", -35, 215, 0, v => $"{v}°", 0, customReset: true);
        SlTilt.Configure("俯仰 Tilt", -90, 90, 0, v => $"{v}°", 0, customReset: true);
        SlRoll.Configure("滚转 Roll", -30, 30, 0, v => $"{v}°", 0, customReset: true);
        SlZoom.Configure("变焦 Zoom", 100, 400, 100, v => $"{v / 100.0:F2}×", 100, customReset: true);
        SlZoom.WheelStepOverride = 30;
        SlSpeed.Configure("操控速度 (摇杆/按键)", 15, 160, (int)Math.Round(_settings.GimbalSpeed), v => $"{v}°/s", 65);

        SlLutInt.Configure("还原 / LUT 强度", 0, 100, (int)Math.Round(_settings.Color.LutIntensity * 100), v => $"{v}%", 100);
        SlEv.Configure("曝光补偿 EV", -20, 20, (int)Math.Round(_settings.Color.Ev * 10), v => $"{v / 10.0:+0.0;-0.0;0.0} EV", 0);
        SlBright.Configure("亮度", -50, 50, _settings.Color.Brightness, v => $"{v:+0;-0;0}", 0);
        SlContrast.Configure("对比度", -50, 50, _settings.Color.Contrast, v => $"{v:+0;-0;0}", 0);
        SlSat.Configure("饱和度", -100, 100, _settings.Color.Saturation, v => $"{v:+0;-0;0}", 0);
        SlGamma.Configure("Gamma", 50, 200, (int)Math.Round(_settings.Color.Gamma * 100), v => $"{v / 100.0:F2}", 100);
        SlTemp.Configure("色温（冷↔暖）", -100, 100, _settings.Color.Temperature, v => $"{v:+0;-0;0}", 0);
        SlTint.Configure("色调（绿↔品）", -100, 100, _settings.Color.Tint, v => $"{v:+0;-0;0}", 0);
        SlSharp.Configure("锐化", 0, 100, _settings.Color.Sharpness, v => $"{v}", 0);
        SlZebra.Configure("斑马纹阈值", 70, 100, _settings.Monitor.ZebraThreshold, v => $"{v}%", 95);

        SlTargetY.Configure("纵向目标位置（物体）", 20, 80, (int)Math.Round(_settings.Tracking.TargetY * 100), v => $"{v}%", 50);
        SlHeadroom.Configure("头顶位置（人脸）", 20, 55, (int)Math.Round(_settings.Tracking.Headroom * 100), v => $"{v}%", 36);
        SlTrackSens.Configure("追踪灵敏度", 30, 220, (int)Math.Round(_settings.Tracking.Sensitivity * 100), v => $"{v / 100.0:F2}×", 100);
        SlTrackDz.Configure("稳定死区", 2, 15, (int)Math.Round(_settings.Tracking.Deadzone * 100), v => $"{v}%", 6);

        SlAudioVol.Configure("系统输入音量", 0, 100, 90, v => $"{v}%", 90);
        SlBitrate.Configure("录像码率", 6, 50, _settings.Recording.VideoBitrateMbps, v => $"{v} Mbps", 16);

        // Combos are populated by ApplyLocalization() right after InitializeControlsFromSettings()

        // Restore persisted expander states across all sidebar tabs
        RestoreExpandedCards();

        // Drag controls
        ChkInvertX.IsChecked = _settings.InvertDragX;
        ChkInvertY.IsChecked = _settings.InvertDragY;
        BtnInvertDrag.IsChecked = _settings.InvertDragX && _settings.InvertDragY;
        ChkDragIndicator.IsOn = _settings.ShowDragIndicator;
        CanvasView.DragInverted = _settings.InvertDragX || _settings.InvertDragY;
        CanvasView.ShowDragIndicator = _settings.ShowDragIndicator;

        // Image/Monitor/Output
        SyncProfileButtons();
        LutLabel.Text = string.IsNullOrEmpty(_settings.Color.LutPath) ? "未加载 .cube LUT" : Path.GetFileName(_settings.Color.LutPath);
        ChkZebra.IsOn = _settings.Monitor.ZebraEnabled;
        ChkFalseColor.IsOn = _settings.Monitor.FalseColor;
        ChkPeaking.IsOn = _settings.Monitor.FocusPeaking;
        ChkHist.IsChecked = _settings.Monitor.ShowHistogram;
        ChkWave.IsChecked = _settings.Monitor.ShowWaveform;
        ChkHud.IsChecked = _settings.Monitor.ShowHud;
        InitHudPosCombo(HudPosStreamCombo, _settings.Monitor.HudPosStreamInfo);
        InitHudPosCombo(HudPosModeCombo, _settings.Monitor.HudPosModeSpec);
        InitHudPosCombo(HudPosCamParamsCombo, _settings.Monitor.HudPosCamParams);
        InitHudPosCombo(HudPosGimbalCombo, _settings.Monitor.HudPosGimbal);
        InitHudPosCombo(HudPosBatteryCombo, _settings.Monitor.HudPosBattery);
        InitHudPosCombo(HudPosStorageCombo, _settings.Monitor.HudPosStorage);
        InitHudPosCombo(HudPosTrackCombo, _settings.Monitor.HudPosTrack);
        UpdateHudOptionsPanelState();
        UpdateScopeStripVisibility();
        CanvasView.SetMonitorSettings(_settings.Monitor);

        BtnMirrorH.IsChecked = _settings.Color.MirrorH;
        PillMirror.IsChecked = _settings.Color.MirrorH;
        BtnFlipV.IsChecked = _settings.Color.FlipV;
        BtnRotate.Content = $"旋转 {_settings.Color.RotateDeg}°";

        SyncFramingButtons();
        ChkAutoZoom.IsOn = _settings.Tracking.AutoZoom;

        RecDirEdit.Text = _settings.Recording.RecordDir;
        SnapDirEdit.Text = _settings.Recording.SnapshotDir;
        ChkRecColor.IsOn = _settings.Recording.ApplyColorToRecord;
        ChkRecAudio.IsOn = _settings.Recording.RecordAudio;

        if (!ObsVirtualCamService.IsObsVirtualCamInstalled())
        {
            BtnVcam.Content = "未检测到 OBS Virtual Camera";
            BtnVcam.IsEnabled = false;
            PillVcam.IsEnabled = false;
        }

        RebuildPresetButtons();
        _suppressUiEvents = false;
    }

    private void WireEvents()
    {
        _hw.PoseUpdated += pose => DispatcherQueue.TryEnqueue(() => OnPoseUpdated(pose));
        _hw.AudioMeterUpdated += s => DispatcherQueue.TryEnqueue(() => AudioMeter.UpdateLevels(s.Left, s.Right, s.Muted));
        _hw.DeviceLost += msg => DispatcherQueue.TryEnqueue(() => OnDeviceLost(msg));
        _hw.AudioDeviceLost += msg => DispatcherQueue.TryEnqueue(() =>
        {
            _audioConnected = false;
            SetStatus($"音频设备已断开：{msg}", true);
        });

        _capture.FirstFrameReady += (w, h, c) => DispatcherQueue.TryEnqueue(() => OnFirstFrameReady(w, h, c));
        _capture.Retrying += (att, max, err) => DispatcherQueue.TryEnqueue(() => OnCaptureRetrying(att, max, err));
        _capture.StatsUpdated += stats => DispatcherQueue.TryEnqueue(() => OnStatsUpdated(stats));
        _capture.ErrorOccurred += err => DispatcherQueue.TryEnqueue(() => OnCaptureError(err));

        _recorder.StateChanged += (rec, path) => DispatcherQueue.TryEnqueue(() => OnRecorderStateChanged(rec, path));
        _recorder.WarningOccurred += msg => DispatcherQueue.TryEnqueue(() => SetStatus(msg, true));
        _recorder.ErrorOccurred += err => DispatcherQueue.TryEnqueue(() => SetStatus(err, true));

        BtnSnapshot.Clicked += TriggerSnapshotOrCancel;
        BtnRecord.Clicked += ToggleRecord;

        JoystickPad.VectorChanged += (x, y) => { _joystickVec = (x, y); UpdateCombinedVelocity(); };
        CanvasView.DragVectorChanged += (x, y) => { _canvasDragVec = (x, y); UpdateCombinedVelocity(); };
        CanvasView.ZoomWheelRequested += StepZoom;
        CanvasView.RoiSelected += OnRoiSelected;
        CanvasView.DoubleClickTarget += (nx, ny) => { if (_settings.Tracking.Enabled && _settings.Tracking.Mode == "face") _tracker.SetTargetPoint(nx, ny); };

        // Sliders -> hardware / settings
        void WireAxis(StudioSlider sl, string name)
        {
            sl.DragStateChanged += dragging => _userDraggingAxis[name] = dragging;
            sl.ValueChanged += v =>
            {
                if (_coopMode && name != "zoom") return;
                switch (name)
                {
                    case "pan": _hw.SetImmediate(pan: v); break;
                    case "tilt": _hw.SetImmediate(tilt: v); break;
                    case "roll": _hw.SetImmediate(roll: v); break;
                    case "zoom": _hw.SetImmediate(zoom: v); break;
                }
            };
            sl.ResetRequested += dv =>
            {
                if (_coopMode && name != "zoom") return;
                sl.SetValueSilent(dv);
                switch (name)
                {
                    case "pan":
                        _axesState = _axesState with { Pan = dv };
                        _hw.SetImmediate(pan: dv);
                        break;
                    case "tilt":
                        _axesState = _axesState with { Tilt = dv };
                        _hw.SetImmediate(tilt: dv);
                        break;
                    case "roll":
                        _axesState = _axesState with { Roll = dv };
                        _hw.SetImmediate(roll: dv);
                        break;
                    case "zoom":
                        _axesState = _axesState with { Zoom = dv };
                        _hw.SetImmediate(zoom: dv);
                        break;
                }
                UpdatePoseReadout(_axesState);
            };
        }
        WireAxis(SlPan, "pan");
        WireAxis(SlTilt, "tilt");
        WireAxis(SlRoll, "roll");
        WireAxis(SlZoom, "zoom");

        SlSpeed.ValueChanged += v => { _settings.GimbalSpeed = v; SaveSettingsDebounced(); };
        SlLutInt.ValueChanged += v => { _settings.Color.LutIntensity = v / 100.0; SaveSettingsDebounced(); };
        SlEv.ValueChanged += v => { _settings.Color.Ev = v / 10.0; SaveSettingsDebounced(); };
        SlBright.ValueChanged += v => { _settings.Color.Brightness = v; SaveSettingsDebounced(); };
        SlContrast.ValueChanged += v => { _settings.Color.Contrast = v; SaveSettingsDebounced(); };
        SlSat.ValueChanged += v => { _settings.Color.Saturation = v; SaveSettingsDebounced(); };
        SlGamma.ValueChanged += v => { _settings.Color.Gamma = v / 100.0; SaveSettingsDebounced(); };
        SlTemp.ValueChanged += v => { _settings.Color.Temperature = v; SaveSettingsDebounced(); };
        SlTint.ValueChanged += v => { _settings.Color.Tint = v; SaveSettingsDebounced(); };
        SlSharp.ValueChanged += v => { _settings.Color.Sharpness = v; SaveSettingsDebounced(); };
        SlZebra.ValueChanged += v => { _settings.Monitor.ZebraThreshold = v; SaveSettingsDebounced(); };

        SlTargetY.ValueChanged += v => { _settings.Tracking.TargetY = v / 100.0; SaveSettingsDebounced(); };
        SlHeadroom.ValueChanged += v => { _settings.Tracking.Headroom = v / 100.0; SaveSettingsDebounced(); };
        SlTrackSens.ValueChanged += v => { _settings.Tracking.Sensitivity = v / 100.0; SaveSettingsDebounced(); };
        SlTrackDz.ValueChanged += v => { _settings.Tracking.Deadzone = v / 100.0; SaveSettingsDebounced(); };

        SlAudioVol.ValueChanged += v => _hw.SetAudioVolume(v / 100f);
        SlBitrate.ValueChanged += v => { _settings.Recording.VideoBitrateMbps = v; SaveSettingsDebounced(); };

        Closed += OnWindowClosed;
    }

    private void Bootstrap()
    {
        SetStatus(Loc.T("st_scanning"));
        Task.Run(() =>
        {
            var (vid, aud) = _hw.ListDevices(includeFormats: true);
            DispatcherQueue.TryEnqueue(() => OnDevicesEnumerated(vid, aud));
        });
    }

    private void OnDevicesEnumerated(List<VideoDeviceInfo> vids, List<AudioDeviceInfo> auds)
    {
        _videoDevices = vids;
        _audioDevices = auds;
        PopulateAudioCombo();
        PopulateVideoDeviceCombo();

        // Priority: explicit preferred device > highest-priority DJI Pocket/Osmo device (4 Pro > 4 > 3 > 2 > DJI UVC)
        VideoDeviceInfo? chosen = null;
        if (!string.IsNullOrEmpty(_settings.PreferredVideoDevice))
        {
            chosen = vids.FirstOrDefault(v =>
                string.Equals(v.Name, _settings.PreferredVideoDevice, StringComparison.OrdinalIgnoreCase)
                || string.Equals(v.Path, _settings.PreferredVideoDevice, StringComparison.OrdinalIgnoreCase));
        }
        chosen ??= vids.Where(v => v.IsDjiDevice).OrderByDescending(v => v.Priority).FirstOrDefault();

        if (chosen == null)
        {
            SetConnectedUi(false, Loc.T("status_disconnected"));
            UpdateModelBadge();
            CanvasView.SetLoading(false);
            SetStatus(Loc.T("st_not_found"));
            _hotplugTimer.Start();
            return;
        }
        ConnectToDevice(chosen);
    }

    private void ConnectToDevice(VideoDeviceInfo dev)
    {
        _hotplugTimer.Stop();
        CanvasView.SetLoading(true, Loc.F("st_connecting", dev.ModelName), dev.Name);
        Task.Run(() =>
        {
            var probe = _hw.ConnectVideo(dev.Path, _settings.CameraProfileId);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!probe.Ok)
                {
                    SetConnectedUi(false, Loc.T("status_disconnected"));
                    UpdateModelBadge();
                    UpdateProtocolControlStates();
                    CanvasView.SetLoading(false);
                    SetStatus(probe.Error, true);
                    _hotplugTimer.Start();
                    return;
                }
                _probeData = probe;
                _connected = true;
                SetConnectedUi(true, Loc.T("status_connected"), $"{probe.ModelName} · {probe.Name}");
                UpdateModelBadge();
                UpdateModelProfileNote();
                ApplyAxisCapabilities(probe);
                UpdateProtocolControlStates();
                if (_wifi.IsConnected) UpdateWifiStatusPill(true);
                PopulateFormatTree(probe.Formats);
                _settings.PreferredVideoDevice = probe.Name;
                _settings.Save();
                PopulateVideoDeviceCombo();

                var cfg = ResolveInitialCaptureConfig(probe);
                StartCaptureWithOverlay(cfg, isSwitch: false);
            });
        });
    }

    private void ApplyAxisCapabilities(ProbeResult probe)
    {
        void Apply(string key, StudioSlider sl)
        {
            if (probe.Axes.TryGetValue(key, out var a) && a.Supported)
            {
                sl.IsEnabled = true;
                sl.SetRangeSilent(a.Min, a.Max);
                sl.SetDefaultValue(a.Default);
                sl.SetValueSilent(a.Current);
            }
            else sl.IsEnabled = false;
        }
        Apply("pan", SlPan);
        Apply("tilt", SlTilt);
        Apply("roll", SlRoll);
        Apply("zoom", SlZoom);
        UpdatePoseReadout(_hw.GetPose());
    }

    private void PopulateFormatTree(List<StreamFormatInfo> formats)
    {
        _formatTree.Clear();
        foreach (var f in formats)
        {
            var key = (f.Width, f.Height);
            if (!_formatTree.TryGetValue(key, out var fpsMap))
            {
                fpsMap = new Dictionary<int, List<string>>();
                _formatTree[key] = fpsMap;
            }
            var fpsCandidates = new HashSet<int> { (int)Math.Round(f.DefaultFps), (int)Math.Round(f.MaxFps) };
            if (f.MaxFps >= 60 && f.MinFps <= 60) fpsCandidates.Add(60);
            if (f.MaxFps >= 30 && f.MinFps <= 30) fpsCandidates.Add(30);
            if (f.MaxFps >= 25 && f.MinFps <= 25) fpsCandidates.Add(25);
            foreach (var fps in fpsCandidates.Where(x => x > 0))
            {
                if (!fpsMap.TryGetValue(fps, out var codecs)) { codecs = new List<string>(); fpsMap[fps] = codecs; }
                string c = f.Codec.ToUpperInvariant();
                if (!codecs.Contains(c)) codecs.Add(c);
            }
        }

        ResFlyout.Items.Clear();
        var landscape = _formatTree.Keys.Where(k => k.W >= k.H).OrderByDescending(k => k.W * k.H).ToList();
        var portrait = _formatTree.Keys.Where(k => k.H > k.W).OrderByDescending(k => k.W * k.H).ToList();

        var target = (_settings.PreferredWidth, _settings.PreferredHeight);
        if (!_formatTree.ContainsKey(target))
            target = landscape.FirstOrDefault() != default ? landscape[0] : portrait.FirstOrDefault();
        _selectedRes = target;

        void AddResItem(int w, int h, bool vertical)
        {
            string label = FormatResItemText(w, h, vertical);
            var item = new ToggleMenuFlyoutItem
            {
                Text = label,
                IsChecked = (w, h) == _selectedRes,
            };
            item.Click += (_, _) =>
            {
                if (!_connected) return;
                _selectedRes = (w, h);
                SyncResMenuChecks();
                PopulateFpsAndCodecForSelectedRes(_selectedFps, _selectedCodec);
                ApplySelectedFormat();
            };
            ResFlyout.Items.Add(item);
        }

        foreach (var (w, h) in landscape) AddResItem(w, h, false);
        if (landscape.Count > 0 && portrait.Count > 0)
            ResFlyout.Items.Add(new MenuFlyoutSeparator());
        foreach (var (w, h) in portrait) AddResItem(w, h, true);

        UpdateResButtonText();
        PopulateFpsAndCodecForSelectedRes(_settings.PreferredFps, _settings.PreferredCodec);
    }

    private static string FormatResItemText(int w, int h, bool vertical)
        => $"{FormatResTag(w, h)}  {w}×{h} ({(vertical ? Loc.T("orient_port_full") : Loc.T("orient_land_full"))})";

    private void SyncResMenuChecks()
    {
        string targetText = FormatResItemText(_selectedRes.W, _selectedRes.H, _selectedRes.H > _selectedRes.W);
        foreach (var mi in ResFlyout.Items.OfType<ToggleMenuFlyoutItem>())
            mi.IsChecked = mi.Text == targetText;
        UpdateResButtonText();
    }

    private void UpdateResButtonText()
    {
        ResBtn.Content = FormatResItemText(_selectedRes.W, _selectedRes.H, _selectedRes.H > _selectedRes.W);
    }

    private static string FormatResTag(int w, int h)
    {
        int longEdge = Math.Max(w, h);
        return longEdge >= 3800 ? "4K" : longEdge >= 2600 ? "2.7K" : longEdge >= 1900 ? "1080P" : "720P";
    }

    private void ApplyZoomCapForResolution(int w, int h)
    {
        if (_probeData == null || !_probeData.Axes.TryGetValue("zoom", out var zAxis) || !zAxis.Supported)
            return;
        var profile = GetActiveProfile();
        int maxZ = profile.ResolveZoomCap(w, h, zAxis.HwMax);
        var (mn, mx, cur, pose) = _hw.SetZoomMax(maxZ);
        SlZoom.SetRangeSilent(mn, mx);
        SlZoom.SetValueSilent(cur);
        SlZoom.SetTitle(Loc.T("sl_zoom"));
        UpdatePoseReadout(pose);
    }

    private void PopulateFpsAndCodecForSelectedRes(int preferFps, string preferCodec)
    {
        if (!_formatTree.TryGetValue(_selectedRes, out var fpsMap)) return;
        var fpsList = fpsMap.Keys.OrderByDescending(x => x).ToList();
        if (fpsList.Count == 0) return;
        _selectedFps = fpsList.Contains(preferFps) ? preferFps : fpsList[0];

        FpsFlyout.Items.Clear();
        foreach (var fps in fpsList)
        {
            int capturedFps = fps;
            var item = new ToggleMenuFlyoutItem
            {
                Text = $"{fps} fps",
                IsChecked = fps == _selectedFps,
            };
            item.Click += (_, _) =>
            {
                if (!_connected) return;
                _selectedFps = capturedFps;
                foreach (var mi in FpsFlyout.Items.OfType<ToggleMenuFlyoutItem>())
                    mi.IsChecked = mi.Text == $"{_selectedFps} fps";
                FpsBtn.Content = $"{_selectedFps} fps";
                PopulateCodecForSelectedFps(_selectedCodec);
                ApplySelectedFormat();
            };
            FpsFlyout.Items.Add(item);
        }
        FpsBtn.Content = $"{_selectedFps} fps";
        PopulateCodecForSelectedFps(preferCodec);
    }

    private void PopulateCodecForSelectedFps(string preferCodec)
    {
        if (!_formatTree.TryGetValue(_selectedRes, out var fpsMap) || !fpsMap.TryGetValue(_selectedFps, out var codecs) || codecs.Count == 0)
            return;
        _selectedCodec = codecs.FirstOrDefault(c => c.Equals(preferCodec, StringComparison.OrdinalIgnoreCase)) ?? codecs[0];

        CodecFlyout.Items.Clear();
        foreach (var c in codecs)
        {
            string capturedCodec = c;
            var item = new ToggleMenuFlyoutItem
            {
                Text = c,
                IsChecked = c.Equals(_selectedCodec, StringComparison.OrdinalIgnoreCase),
            };
            item.Click += (_, _) =>
            {
                if (!_connected) return;
                _selectedCodec = capturedCodec;
                foreach (var mi in CodecFlyout.Items.OfType<ToggleMenuFlyoutItem>())
                    mi.IsChecked = mi.Text == _selectedCodec;
                CodecBtn.Content = _selectedCodec;
                ApplySelectedFormat();
            };
            CodecFlyout.Items.Add(item);
        }
        CodecBtn.Content = _selectedCodec;
    }

    private CaptureConfig ResolveInitialCaptureConfig(ProbeResult probe)
    {
        return new CaptureConfig
        {
            DeviceName = probe.Name,
            DevicePath = probe.Path,
            Width = _selectedRes.W > 0 ? _selectedRes.W : 1920,
            Height = _selectedRes.H > 0 ? _selectedRes.H : 1080,
            Fps = _selectedFps > 0 ? _selectedFps : 30,
            Codec = !string.IsNullOrEmpty(_selectedCodec) ? _selectedCodec : "H264",
        };
    }

    private void StartCaptureWithOverlay(CaptureConfig cfg, bool isSwitch)
    {
        _switchingFormat = true;
        _pendingCfg = cfg;
        if (!isSwitch) _fallbackAttempted = false;
        string tag = $"{FormatResTag(cfg.Width, cfg.Height)} {cfg.Width}×{cfg.Height} · {cfg.Fps}fps · {cfg.Codec}";
        CanvasView.SetLoading(true, isSwitch ? Loc.T("st_switching") : Loc.T("st_opening_stream"), tag, 1, 4);
        SetStatus(isSwitch ? Loc.F("st_switching_to", tag) : Loc.F("st_opening_to", tag));
        _switchWatchdog.Stop();
        _switchWatchdog.Start();
        _capture.Start(cfg);
    }

    private void ApplySelectedFormat()
    {
        if (_probeData == null) return;
        var cfg = ResolveInitialCaptureConfig(_probeData);
        if (_pendingCfg != null && _pendingCfg.Equals(cfg) && _switchingFormat) return;
        _fallbackAttempted = false;
        StartCaptureWithOverlay(cfg, isSwitch: true);
    }

    private void OnFirstFrameReady(int w, int h, string codec)
    {
        _switchWatchdog.Stop();
        _switchingFormat = false;
        CanvasView.SetLoading(false);
        if (_pendingCfg != null)
        {
            _lastGoodCfg = _pendingCfg;
            _settings.PreferredWidth = _pendingCfg.Width;
            _settings.PreferredHeight = _pendingCfg.Height;
            _settings.PreferredFps = _pendingCfg.Fps;
            _settings.PreferredCodec = _pendingCfg.Codec;
            _settings.Save();
        }
        ApplyZoomCapForResolution(w, h);
        SetStatus(Loc.F("st_stream_ready", w, h, codec), true);
    }

    private void OnCaptureRetrying(int attempt, int max, string detail)
    {
        CanvasView.SetLoading(true, Loc.F("st_retrying", GetActiveProfile().ShortTag), Loc.F("st_retrying_detail", attempt, max, ShortErr(detail)), attempt, max);
    }

    private void OnCaptureError(string err)
    {
        _switchWatchdog.Stop();
        if (_switchingFormat && !_fallbackAttempted && _lastGoodCfg != null && _pendingCfg != null && !_lastGoodCfg.Equals(_pendingCfg))
        {
            _fallbackAttempted = true;
            SetStatus(Loc.F("st_switch_fallback", ShortErr(err)), true);
            StartCaptureWithOverlay(_lastGoodCfg, isSwitch: true);
            return;
        }
        _switchingFormat = false;
        CanvasView.SetLoading(false);
        SetStatus(Loc.F("st_stream_err", ShortErr(err)), true);
    }

    private void OnSwitchTimeout()
    {
        _switchWatchdog.Stop();
        if (!_switchingFormat) return;
        OnCaptureError(Loc.T("st_timeout"));
    }

    private void OnDeviceLost(string reason)
    {
        _connected = false;
        _capture.Stop();
        SetConnectedUi(false, Loc.T("status_disconnected"));
        UpdateModelBadge();
        UpdateProtocolControlStates();
        if (_wifi.IsConnected) UpdateWifiStatusPill(true);
        CanvasView.ClearFrame();
        CanvasView.SetLoading(false);
        SetStatus(Loc.F("st_device_lost", reason), true);
        _hotplugTimer.Start();
    }

    private void CheckHotplug()
    {
        if (_connected) { _hotplugTimer.Stop(); return; }
        Task.Run(() =>
        {
            var (vids, _) = _hw.ListDevices(includeFormats: false);
            if (vids.Any(v => v.IsDjiDevice || (!string.IsNullOrEmpty(_settings.PreferredVideoDevice)
                && string.Equals(v.Name, _settings.PreferredVideoDevice, StringComparison.OrdinalIgnoreCase))))
                DispatcherQueue.TryEnqueue(Bootstrap);
        });
    }

    private void SetConnectedUi(bool ok, string text, string tooltip = "")
    {
        StatusPillText.Text = text;
        if (ok)
        {
            StatusPill.Background = new SolidColorBrush(Color.FromArgb(32, 0, 212, 170));
            StatusPill.BorderBrush = new SolidColorBrush(Color.FromArgb(95, 0, 212, 170));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromArgb(255, 44, 230, 192));
        }
        else
        {
            StatusPill.Background = new SolidColorBrush(Color.FromArgb(28, 255, 107, 107));
            StatusPill.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 107, 107));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 138, 138));
        }
        ToolTipService.SetToolTip(StatusPill, tooltip);
    }

    private void OnPoseUpdated(AxisPose p)
    {
        _axesState = p;
        if (!_userDraggingAxis["pan"]) SlPan.SetValueSilent(p.Pan);
        if (!_userDraggingAxis["tilt"]) SlTilt.SetValueSilent(p.Tilt);
        if (!_userDraggingAxis["roll"]) SlRoll.SetValueSilent(p.Roll);
        if (!_userDraggingAxis["zoom"]) SlZoom.SetValueSilent(p.Zoom);
        UpdatePoseReadout(p);
    }

    private void UpdatePoseReadout(AxisPose p)
    {
        PoseReadout.Text = $"P:{p.Pan:+0;-0;0}°  T:{p.Tilt:+0;-0;0}°  R:{p.Roll:+0;-0;0}°  Z:{p.Zoom / 100.0:F2}×";
    }

    private void PopulateAudioCombo()
    {
        _suppressUiEvents = true;
        AudioCombo.Items.Clear();
        int choose = 0;
        bool hasExplicitOrDji = false;
        for (int i = 0; i < _audioDevices.Count; i++)
        {
            var a = _audioDevices[i];
            AudioCombo.Items.Add(new ComboBoxItem { Content = a.Name, Tag = a.Id });
            if (a.IsDjiAudio || (!string.IsNullOrEmpty(_settings.PreferredAudioDevice) && a.Name.Contains(_settings.PreferredAudioDevice, StringComparison.OrdinalIgnoreCase)))
            {
                choose = i;
                hasExplicitOrDji = true;
            }
        }
        if (_audioDevices.Count > 0)
        {
            AudioCombo.SelectedIndex = choose;
            var picked = _audioDevices[choose];
            _currentAudioName = picked.Name;
            _selectedAudioId = picked.Id;
            // Only activate mic on startup when a DJI mic or explicit user preference matches (avoid lighting the OS mic icon unprompted).
            if (hasExplicitOrDji && !_audioAutoConnectDone)
            {
                _audioAutoConnectDone = true;
                ConnectAudioAsync(picked.Id);
            }
        }
        _suppressUiEvents = false;
    }

    private void EnsureAudioConnectedIfNeeded()
    {
        if (!_audioConnected && !string.IsNullOrEmpty(_selectedAudioId))
            ConnectAudioAsync(_selectedAudioId);
    }

    private void ConnectAudioAsync(string id)
    {
        Task.Run(() =>
        {
            var r = _hw.ConnectAudio(id);
            if (!r.Ok) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                _audioConnected = true;
                _currentAudioName = r.Name;
                SlAudioVol.SetValueSilent((int)Math.Round(r.Volume * 100));
                SyncMuteButtons(r.Muted);
            });
        });
    }

    private void SetStatus(string msg, bool toast = false)
    {
        StatusText.Text = msg;
        if (toast) _toastUntil = DateTime.UtcNow.AddSeconds(4);
    }

    private static string ShortErr(string s) => s.Length > 80 ? s[..80] + "…" : s;

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _renderTimer.Stop();
        _hotplugTimer.Stop();
        _countdownTimer.Stop();
        _flashTimer.Stop();
        _switchWatchdog.Stop();
        _saveTimer.Stop();
        ClearAllMotionInputs();
        StopFramePipeline();
        _albumWin?.Close();
        _pip?.Close();
        _recorder.Dispose();
        _vcam.Dispose();
        _ble.Dispose();
        _wifi.Dispose();
        _capture.Dispose();
        _hw.Dispose();
        lock (_trackerLock) { _tracker.Dispose(); }
        _scopes.Dispose();
        _color.Dispose();
        lock (_rawFrameLock)
        {
            _lastRawFrame?.Dispose();
            _lastRawFrame = null;
        }
        if (!_skipSaveOnExit)
        {
            _settingsDirty = false;
            _settings.Save();
        }
    }
}
