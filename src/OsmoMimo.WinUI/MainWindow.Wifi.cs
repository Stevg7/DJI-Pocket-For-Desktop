using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OsmoMimo.Core.Hardware.Wifi;
using OsmoMimo.Core.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace OsmoMimo.WinUI;

public sealed partial class MainWindow
{
    private readonly Pocket3WifiService _wifi = new();
    private readonly Pocket3BleService _ble = new();
    private readonly List<string> _bleLogs = new();
    private OsmoMimo.WinUI.Windows.Pocket3AlbumWindow? _albumWin;
    private long _lastWifiFrameSeq = -1;
    private bool _useWifiVideo;
    private bool _suppressWifiUiEvents;
    private volatile bool _wifiLogDirty;
    private bool _wifiRecordingState;
    private bool _toolbarShowingWifi;
    private bool? _lastProReadback;
    private bool _hasWifi = true;
    private bool _hasBt = true;
    private bool _bleApJoined;
    private bool _bleWakeBusy;
    private bool _bleJoinBusy;
    private bool _wirelessCheckBusy;
    private string? _detectedWifiSsid;
    private byte _wifiTrackId = 1;
    private Pocket3WifiTelemetry _lastWifiTelemetry = new();
    private ToggleButton[] _wifiModeButtons = Array.Empty<ToggleButton>();

    private void InitWifiUi()
    {
        _suppressWifiUiEvents = true;

        WifiIpEdit.Text = string.IsNullOrWhiteSpace(_settings.WifiCameraIp)
            ? Pocket3WifiService.DefaultCameraIp
            : _settings.WifiCameraIp;
        ChkWifiLiveView.IsOn = _settings.WifiEnableLiveView;

        WifiIsoCombo.Items.Clear();
        foreach (var opt in Pocket3WifiCommands.IsoOptions)
            WifiIsoCombo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt.Code });
        WifiIsoCombo.SelectedIndex = 0;

        WifiIsoMaxCombo.Items.Clear();
        foreach (var opt in Pocket3WifiCommands.IsoMaxOptions)
            WifiIsoMaxCombo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt.Code });
        WifiIsoMaxCombo.SelectedIndex = 4; // 1600

        WifiShutterCombo.Items.Clear();
        for (int i = 0; i < Pocket3WifiCommands.ShutterOptions.Length; i++)
            WifiShutterCombo.Items.Add(new ComboBoxItem { Content = Pocket3WifiCommands.ShutterOptions[i].Label, Tag = i });
        WifiShutterCombo.SelectedIndex = 17; // 1/60

        WifiEvCombo.Items.Clear();
        for (int s = -9; s <= 9; s++)
            WifiEvCombo.Items.Add(new ComboBoxItem { Content = $"{s / 3.0:+0.0;-0.0;0.0}", Tag = s });
        WifiEvCombo.SelectedIndex = 9; // 0.0

        WifiWbCombo.Items.Clear();
        for (int k = 2000; k <= 10000; k += 100)
            WifiWbCombo.Items.Add(new ComboBoxItem { Content = $"{k}K", Tag = k });
        WifiWbCombo.SelectedIndex = 36; // 5600K

        WifiTrackModeCombo.Items.Clear();
        WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = "智能跟随（物体/框选）", Tag = (byte)0x00 });
        WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = "人脸跟随", Tag = (byte)0x01 });
        WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = "智能跟随（备选）", Tag = (byte)0x02 });
        WifiTrackModeCombo.SelectedIndex = 0; // default to Smart/Object tracking

        WifiVideoResCombo.Items.Clear();
        foreach (var opt in Pocket3WifiCommands.VideoResolutionOptions)
            WifiVideoResCombo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt.Code });
        WifiVideoResCombo.SelectedIndex = 0;

        WifiVideoFpsCombo.Items.Clear();
        foreach (var opt in Pocket3WifiCommands.VideoFrameRateOptions)
            WifiVideoFpsCombo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt.Code });
        WifiVideoFpsCombo.SelectedIndex = 2; // 30fps

        _wifiModeButtons = new[]
        {
            BtnWifiModeVideo, BtnWifiModePhoto, BtnWifiModeSlowMo, BtnWifiModeLowLight,
            BtnWifiModeTimelapse, BtnWifiModeHyperlapse, BtnWifiModeMotionlapse, BtnWifiModePano,
        };

        _suppressWifiUiEvents = false;

        _wifi.ConnectionChanged += ok => DispatcherQueue.TryEnqueue(() => OnWifiConnectionChanged(ok));
        _wifi.TelemetryUpdated += t => DispatcherQueue.TryEnqueue(() => OnWifiTelemetryUpdated(t));
        _wifi.LogAdded += _ => _wifiLogDirty = true;
        _wifi.VideoStatsUpdated += st => DispatcherQueue.TryEnqueue(() =>
        {
            if (_useWifiVideo && _wifi.IsConnected)
                OnStatsUpdated(st);
        });
        _ble.StatusChanged += msg => DispatcherQueue.TryEnqueue(() => BleStatusText.Text = $"蓝牙：{msg}");
        _ble.LogAdded += line => DispatcherQueue.TryEnqueue(() =>
        {
            _bleLogs.Add(line);
            if (_bleLogs.Count > 60) _bleLogs.RemoveAt(0);
            _wifiLogDirty = true;
            FlushWifiLogs();
        });
        _ble.CredentialsReceived += (ssid, pwd) => DispatcherQueue.TryEnqueue(() =>
        {
            SetStatus($"BLE 已获取热点 \"{ssid}\"（密码 {pwd.Length} 位），请继续点击「② 加入相机热点」或「复制密码」", true);
            UpdateConnectionStepHighlights();
        });
        CanvasView.PointClicked += OnCanvasTapFocus;
        AttachDockContextMenus();
        UpdateConnectionStepHighlights();
        UpdateProtocolControlStates();
        _ = RefreshWirelessStatusAsync();
    }

    private void AttachDockContextMenus()
    {
        var snapMenu = new MenuFlyout();
        var localSnap = new MenuFlyoutItem { Text = "本地截图（保存当前预览帧）" };
        localSnap.Click += (_, _) => SaveSnapshotNow();
        snapMenu.Items.Add(localSnap);
        BtnSnapshot.ContextFlyout = snapMenu;

        var recMenu = new MenuFlyout();
        var localRec = new MenuFlyoutItem { Text = "本地录屏（录制当前预览流）" };
        localRec.Click += (_, _) => ToggleLocalRecord();
        recMenu.Items.Add(localRec);
        BtnRecord.ContextFlyout = recMenu;
    }

    private async void OnRecheckWirelessClick(object sender, RoutedEventArgs e) =>
        await RefreshWirelessStatusAsync();

    private async Task RefreshWirelessStatusAsync()
    {
        if (_wirelessCheckBusy || WirelessCapBanner == null) return;
        _wirelessCheckBusy = true;
        try
        {
            var st = await Pocket3BleService.CheckWirelessAdaptersAsync();
            _hasWifi = st.HasWifi;
            _hasBt = st.HasBluetooth;
            _detectedWifiSsid = st.ConnectedSsid;

            if (!string.IsNullOrEmpty(st.ConnectedSsid))
                _bleApJoined = st.ConnectedSsid.StartsWith("OsmoPocket", StringComparison.OrdinalIgnoreCase);

            var notes = new List<string>();
            InfoBarSeverity severity = InfoBarSeverity.Informational;
            string title = "";

            if (!st.HasWifi)
            {
                severity = InfoBarSeverity.Error;
                title = "未检测到 Wi-Fi 模块";
                notes.Add("当前电脑没有可用的 Wi-Fi 无线网卡，无法通过 Wi-Fi 直连 Pocket。请改用 USB-C 数据线连接，或加装 USB Wi-Fi 网卡后再点击「重新检测」。");
            }
            else if (st.WifiOn == false)
            {
                severity = InfoBarSeverity.Warning;
                title = "Wi-Fi 开关已关闭";
                notes.Add("检测到无线网卡但 Wi-Fi 未开启，请先打开系统 Wi-Fi 后点击「重新检测」。");
            }

            if (!st.HasBluetooth)
            {
                if (string.IsNullOrEmpty(title))
                {
                    severity = InfoBarSeverity.Warning;
                    title = "未检测到蓝牙模块";
                    notes.Add("步骤 ① 自动唤醒热点需要蓝牙支持。若相机已开启热点，请在系统 Wi-Fi 手动连接后直接执行步骤 ③。");
                }
                else
                {
                    notes.Add("同时未检测到蓝牙模块，无法执行步骤 ① 自动唤醒热点。");
                }
            }
            else if (st.BluetoothOn == false)
            {
                if (string.IsNullOrEmpty(title))
                {
                    severity = InfoBarSeverity.Warning;
                    title = "蓝牙开关已关闭";
                    notes.Add("检测到蓝牙模块但未开启。请打开系统蓝牙后再使用步骤 ① 自动唤醒热点，或手动连热点后执行步骤 ③。");
                }
                else
                {
                    notes.Add("同时蓝牙开关已关闭，请开启系统蓝牙以使用步骤 ①。");
                }
            }

            if (notes.Count > 0)
            {
                WirelessCapBanner.Severity = severity;
                WirelessCapBanner.Title = title;
                WirelessCapBanner.Message = string.Join(" ", notes);
                WirelessCapBanner.IsOpen = true;
            }
            else
            {
                WirelessCapBanner.IsOpen = false;
            }

            UpdateConnectionStepHighlights();
        }
        finally
        {
            _wirelessCheckBusy = false;
        }
    }

    private void UpdateConnectionStepHighlights()
    {
        if (BtnBleWake == null || BtnBleJoinAp == null || BtnWifiConnect == null || Step1Badge == null) return;

        bool connected = _wifi.IsConnected;
        bool connecting = _wifi.IsConnecting;
        bool hasCreds = _ble.HasCredentials;
        bool onPocketAp = _bleApJoined || (_detectedWifiSsid?.StartsWith("OsmoPocket", StringComparison.OrdinalIgnoreCase) == true);

        int activeStep = 0;
        if (!connected && !connecting)
        {
            if (onPocketAp && _hasWifi) activeStep = 3;
            else if (hasCreds && _hasWifi) activeStep = 2;
            else if (_hasBt && _hasWifi) activeStep = 1;
        }

        BtnBleWake.IsEnabled = _hasBt && !_bleWakeBusy && !connected && !connecting;
        BtnBleJoinAp.IsEnabled = _hasWifi && hasCreds && !_bleJoinBusy && !connected && !connecting;
        BtnBleCopyPass.IsEnabled = hasCreds && !_bleWakeBusy;
        BtnWifiConnect.IsEnabled = _hasWifi && !connected && !connecting;
        BtnWifiDisconnect.IsEnabled = connected;

        ToolTipService.SetToolTip(BtnBleWake, !_hasBt ? "未检测到蓝牙模块，无法自动唤醒热点" : null);
        ToolTipService.SetToolTip(BtnBleJoinAp, !_hasWifi
            ? "未检测到 Wi-Fi 模块，无法加入相机热点"
            : !hasCreds
                ? "请先完成步骤 ① 蓝牙唤醒热点获取密码"
                : null);
        ToolTipService.SetToolTip(BtnWifiConnect, !_hasWifi
            ? "未检测到 Wi-Fi 模块，请改用 USB-C 连接或加装无线网卡"
            : "须先连上 Pocket Wi-Fi 热点，再点击开始控制与图传");

        SetStepButtonAccent(BtnBleWake, activeStep == 1);
        SetStepButtonAccent(BtnBleJoinAp, activeStep == 2);
        SetStepButtonAccent(BtnWifiConnect, activeStep == 3);

        var tealBrush = new SolidColorBrush(Color.FromArgb(255, 44, 230, 192));
        var amberBrush = new SolidColorBrush(Color.FromArgb(255, 245, 185, 80));
        var secondaryBrush = new SolidColorBrush(Color.FromArgb(255, 180, 190, 205));
        var mutedBrush = new SolidColorBrush(Color.FromArgb(255, 130, 140, 155));

        if (hasCreds)
        {
            Step1Badge.Text = "已唤醒";
            Step1Badge.Foreground = tealBrush;
        }
        else if (!_hasBt)
        {
            Step1Badge.Text = "无蓝牙";
            Step1Badge.Foreground = amberBrush;
        }
        else if (activeStep == 1)
        {
            Step1Badge.Text = "下一步";
            Step1Badge.Foreground = tealBrush;
        }
        else
        {
            Step1Badge.Text = "未开始";
            Step1Badge.Foreground = mutedBrush;
        }

        if (onPocketAp)
        {
            Step2Badge.Text = "已连热点";
            Step2Badge.Foreground = tealBrush;
        }
        else if (!_hasWifi)
        {
            Step2Badge.Text = "无 Wi-Fi";
            Step2Badge.Foreground = amberBrush;
        }
        else if (activeStep == 2)
        {
            Step2Badge.Text = "下一步";
            Step2Badge.Foreground = tealBrush;
        }
        else if (hasCreds)
        {
            Step2Badge.Text = "可加入";
            Step2Badge.Foreground = secondaryBrush;
        }
        else
        {
            Step2Badge.Text = "待唤醒";
            Step2Badge.Foreground = mutedBrush;
        }

        if (connected)
        {
            Step3Badge.Text = "已连接";
            Step3Badge.Foreground = tealBrush;
        }
        else if (connecting)
        {
            Step3Badge.Text = "连接中…";
            Step3Badge.Foreground = secondaryBrush;
        }
        else if (!_hasWifi)
        {
            Step3Badge.Text = "无 Wi-Fi";
            Step3Badge.Foreground = amberBrush;
        }
        else if (activeStep == 3)
        {
            Step3Badge.Text = "下一步";
            Step3Badge.Foreground = tealBrush;
        }
        else
        {
            Step3Badge.Text = "未连接";
            Step3Badge.Foreground = mutedBrush;
        }

        if (onPocketAp)
        {
            string apName = !string.IsNullOrEmpty(_detectedWifiSsid) ? _detectedWifiSsid : _ble.LastSsid;
            Step2HintText.Text = string.IsNullOrEmpty(apName)
                ? "✓ 已连接 Pocket 热点，请继续点击下方「③ 连接控制 / 图传」"
                : $"✓ 已连接热点 \"{apName}\"，请继续点击下方「③ 连接控制 / 图传」";
        }
        else if (hasCreds)
        {
            Step2HintText.Text = $"已获取热点 \"{_ble.LastSsid}\" 密码；点击「加入相机热点」（会暂断外网），或「复制密码」手动连接";
        }
        else
        {
            Step2HintText.Text = "加入热点会暂时断开外网；若自动加入失败，可点「复制密码」去系统 Wi-Fi 手动连接";
        }
    }

    private static void SetStepButtonAccent(Button btn, bool accented)
    {
        string key = accented ? "AccentButtonStyle" : "DefaultButtonStyle";
        if (Application.Current.Resources.TryGetValue(key, out var styleObj) && styleObj is Style style)
        {
            if (!ReferenceEquals(btn.Style, style))
                btn.Style = style;
        }
        else if (!accented)
        {
            btn.Style = null;
        }
    }

    private async void OnBleWakeClick(object sender, RoutedEventArgs e)
    {
        if (!_hasBt)
        {
            SetStatus("未检测到蓝牙模块，请开启蓝牙或手动连接热点后执行步骤 ③", true);
            return;
        }
        string pin = string.IsNullOrWhiteSpace(WifiPinEdit.Password) ? "osmo" : WifiPinEdit.Password.Trim();
        _bleWakeBusy = true;
        UpdateConnectionStepHighlights();
        try
        {
            await _ble.WakeHotspotAndFetchCredentialsAsync(pin);
        }
        finally
        {
            _bleWakeBusy = false;
            UpdateConnectionStepHighlights();
        }
    }

    private void OnBleCopyPassClick(object sender, RoutedEventArgs e)
    {
        var pwd = _ble.GetPasswordInMemory();
        if (string.IsNullOrEmpty(pwd)) return;
        var dp = new DataPackage();
        dp.SetText(pwd);
        Clipboard.SetContent(dp);
        SetStatus($"已复制热点 \"{_ble.LastSsid}\" 的密码到剪贴板（未写入任何日志）", true);
    }

    private async void OnBleJoinApClick(object sender, RoutedEventArgs e)
    {
        if (!_hasWifi)
        {
            SetStatus("未检测到 Wi-Fi 模块，无法加入相机热点", true);
            return;
        }
        var pwd = _ble.GetPasswordInMemory();
        if (string.IsNullOrEmpty(_ble.LastSsid) || string.IsNullOrEmpty(pwd)) return;
        _bleJoinBusy = true;
        UpdateConnectionStepHighlights();
        BleStatusText.Text = $"蓝牙：正在请求加入热点 \"{_ble.LastSsid}\"（将暂时断开外网）…";
        try
        {
            var (ok, msg) = await _ble.TryJoinHotspotAsync(_ble.LastSsid, pwd);
            if (ok)
            {
                _bleApJoined = true;
                _detectedWifiSsid = _ble.LastSsid;
            }
            BleStatusText.Text = $"蓝牙：{msg}";
            SetStatus(msg, true);
        }
        finally
        {
            _bleJoinBusy = false;
            UpdateConnectionStepHighlights();
        }
    }

    private async void OnWifiConnectClick(object sender, RoutedEventArgs e)
    {
        if (_wifi.IsConnecting) return;
        if (!_hasWifi)
        {
            SetStatus("未检测到 Wi-Fi 模块，请改用 USB-C 数据线连接或加装无线网卡", true);
            return;
        }
        string ip = string.IsNullOrWhiteSpace(WifiIpEdit.Text) ? Pocket3WifiService.DefaultCameraIp : WifiIpEdit.Text.Trim();
        string pin = string.IsNullOrWhiteSpace(WifiPinEdit.Password) ? "osmo" : WifiPinEdit.Password.Trim();
        bool enableLv = ChkWifiLiveView.IsOn;

        _settings.WifiCameraIp = ip;
        _settings.WifiEnableLiveView = enableLv;
        _settings.Save();

        WifiStatusText.Text = $"状态：正在连接 {ip} (TCP/7001 + UDP/9004)…";
        WifiLogBox.Text = "";
        _wifiLogDirty = true;
        UpdateConnectionStepHighlights();

        bool ok = await _wifi.ConnectAsync(ip, pin, enableLv);
        FlushWifiLogs();

        if (!ok)
        {
            var snap = _wifi.GetTelemetry();
            WifiStatusText.Text = $"状态：{snap.StatusMessage}";
            SetStatus($"Wi-Fi 连接失败：{snap.StatusMessage}（请确认已完成 ① ② 连上 Pocket 热点）", true);
            UpdateConnectionStepHighlights();
        }
    }

    private void OnWifiDisconnectClick(object sender, RoutedEventArgs e)
    {
        BtnWifiDisconnect.IsEnabled = false;
        Task.Run(() =>
        {
            _wifi.Disconnect();
            DispatcherQueue.TryEnqueue(FlushWifiLogs);
        });
    }

    private void OnWifiConnectionChanged(bool connected)
    {
        WifiCamConnBadge.Text = connected ? "已连接" : "未连接";
        WifiCamConnBadge.Foreground = new SolidColorBrush(connected
            ? Color.FromArgb(255, 44, 230, 192)
            : Color.FromArgb(255, 160, 170, 190));

        if (connected)
        {
            _bleApJoined = true;
            if (_settings.Tracking.Enabled) StopTracking();
            if (_coopMode)
            {
                _coopMode = false;
                BtnCoopToggle.IsChecked = false;
                CoopBanner.IsOpen = false;
            }
            WifiCamExpander.IsExpanded = true;
            if (!_connected)
            {
                _lastWifiFrameSeq = -1;
                _suppressWifiUiEvents = true;
                ChkWifiUseVideo.IsOn = ChkWifiLiveView.IsOn;
                _suppressWifiUiEvents = false;
                _useWifiVideo = ChkWifiUseVideo.IsOn;
            }
            ChkWifiBoxActiveTrack.IsChecked = true;
            UpdateWifiStatusPill(true);
            SetStatus("Pocket Wi-Fi 已连接（已自动禁用 USB 专属功能，仅保留通用与 Wi-Fi 功能）", true);
        }
        else
        {
            _useWifiVideo = false;
            _suppressWifiUiEvents = true;
            ChkWifiUseVideo.IsOn = false;
            _suppressWifiUiEvents = false;
            CanvasView.TapFocusMode = false;
            ChkWifiTapFocus.IsChecked = false;
            ChkWifiTapMeter.IsChecked = false;
            ChkWifiBoxActiveTrack.IsChecked = false;
            _lastProReadback = null;
            _suppressWifiUiEvents = true;
            ChkWifiPro.IsOn = false;
            _suppressWifiUiEvents = false;
            UpdateWifiStatusPill(false);
            if (!_connected && ChkWifiLiveView.IsOn) CanvasView.ClearFrame();
            WifiModeSummaryBorder.Visibility = Visibility.Collapsed;
            WifiSubModeReadbackBorder.Visibility = Visibility.Collapsed;
            WifiCamReadbackBorder.Visibility = Visibility.Collapsed;
            SetStatus("Pocket Wi-Fi 已断开", true);
            _ = RefreshWirelessStatusAsync();
        }
        FlushWifiLogs();
        UpdateConnectionStepHighlights();
        UpdateProtocolControlStates();
    }

    private void UpdateProtocolControlStates()
    {
        if (WifiModeBanner == null || ResBtn == null || BtnWifiGimbalLock == null || BtnWifiBoxSelect == null) return;

        bool usb = _connected;
        bool wifi = _wifi.IsConnected;

        if (wifi && _coopMode)
        {
            _coopMode = false;
            BtnCoopToggle.IsChecked = false;
            CoopBanner.IsOpen = false;
        }

        WifiModeBanner.IsOpen = wifi;

        // Toolbar: Wi-Fi takes over format dropdowns for in-camera SD specs; disable USB reconnect while on Wi-Fi
        ResBtn.IsEnabled = true;
        FpsBtn.IsEnabled = true;
        CodecBtn.IsEnabled = true;
        BtnReconnect.IsEnabled = !wifi;
        ToolTipService.SetToolTip(BtnReconnect, wifi
            ? "Wi-Fi 连接期间已禁用 USB 重连，断开 Wi-Fi 后恢复"
            : OsmoMimo.Core.Localization.Loc.T("tip_reconnect"));
        if (wifi)
        {
            if (!_toolbarShowingWifi) PopulateWifiToolbarFormats();
            SyncWifiToolbarFormats(_lastWifiTelemetry);
            ToolTipService.SetToolTip(ResBtn, "机内录像分辨率（SD 卡）");
            ToolTipService.SetToolTip(FpsBtn, "机内录像帧率（SD 卡）");
            ToolTipService.SetToolTip(CodecBtn, "机内视频编码（SD 卡）");
        }
        else
        {
            if (_toolbarShowingWifi) RestoreUsbToolbarFormats();
            ToolTipService.SetToolTip(ResBtn, OsmoMimo.Core.Localization.Loc.T("tip_res"));
            ToolTipService.SetToolTip(FpsBtn, OsmoMimo.Core.Localization.Loc.T("tip_fps"));
            ToolTipService.SetToolTip(CodecBtn, OsmoMimo.Core.Localization.Loc.T("tip_codec"));
        }

        // Dock capture buttons: route to in-camera SD photo/rec while on Wi-Fi (right-click for local)
        ToolTipService.SetToolTip(BtnSnapshot, wifi
            ? "机内拍照（SD 卡）· 右键可本地截图"
            : OsmoMimo.Core.Localization.Loc.T("tip_snapshot"));
        ToolTipService.SetToolTip(BtnRecord, wifi
            ? "机内录像（SD 卡）· 右键可本地录屏"
            : OsmoMimo.Core.Localization.Loc.T("tip_record"));
        SyncDockCaptureVisuals();

        // TabGimbal: shared joystick stays enabled on Wi-Fi, respects coop mode on USB
        JoystickPad.IsEnabled = wifi || !usb || !_coopMode;

        // TabGimbal: Wi-Fi DUML gimbal mode card
        SetControlsEnabled(wifi, BtnWifiGimbalLock, BtnWifiGimbalFollow);
        WifiGimbalCard.Opacity = wifi ? 1.0 : 0.6;

        // TabGimbal: USB UVC precision axes, roll zero, zoom & speed (disabled whenever Wi-Fi is connected)
        bool usbGimbalEnabled = !wifi;
        BtnGRoll0.IsEnabled = usbGimbalEnabled && (!usb || !_coopMode);
        BtnGZoom1.IsEnabled = usbGimbalEnabled;
        SlSpeed.IsEnabled = usbGimbalEnabled;
        if (wifi)
        {
            SlPan.IsEnabled = false;
            SlTilt.IsEnabled = false;
            SlRoll.IsEnabled = false;
            SlZoom.IsEnabled = false;
        }
        else if (usb && _probeData != null)
        {
            bool HasAxis(string k) => _probeData.Axes.TryGetValue(k, out var a) && a.Supported;
            SlPan.IsEnabled = HasAxis("pan") && !_coopMode;
            SlTilt.IsEnabled = HasAxis("tilt") && !_coopMode;
            SlRoll.IsEnabled = HasAxis("roll") && !_coopMode;
            SlZoom.IsEnabled = HasAxis("zoom");
        }
        else
        {
            SlPan.IsEnabled = !_coopMode;
            SlTilt.IsEnabled = !_coopMode;
            SlRoll.IsEnabled = !_coopMode;
            SlZoom.IsEnabled = true;
        }
        UsbGimbalCard.Opacity = wifi ? 0.55 : 1.0;
        UsbGimbalHint.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;

        // TabGimbal: USB presets
        BtnSavePreset.IsEnabled = !wifi;
        ApplyPresetButtonsEnabled();
        UsbPresetsCard.Opacity = wifi ? 0.55 : 1.0;

        // TabImage: Wi-Fi DUML shooting mode, format & album controls
        SetControlsEnabled(wifi,
            BtnWifiModeVideo, BtnWifiModePhoto, BtnWifiModeSlowMo, BtnWifiModeLowLight,
            BtnWifiModeTimelapse, BtnWifiModeHyperlapse, BtnWifiModeMotionlapse, BtnWifiModePano,
            WifiVideoResCombo, WifiVideoFpsCombo, BtnWifiApplyFormat, BtnWifiOpenAlbum);
        WifiModeCard.Opacity = wifi ? 1.0 : 0.6;

        // TabWifi: basic Wi-Fi controls always available when connected
        SetControlsEnabled(wifi, BtnWifiRec, BtnWifiPhoto, BtnWifiH264, BtnWifiHevc, ChkWifiShowcase, ChkWifiPro);

        // TabWifi: advanced camera/audio controls require Pro mode enabled (matches Pocket)
        bool proOn = wifi && ChkWifiPro.IsOn;
        SetControlsEnabled(proOn,
            BtnWifiExpAuto, BtnWifiExpManual,
            WifiIsoCombo, WifiIsoMaxCombo, WifiShutterCombo, WifiEvCombo,
            WifiWbCombo, BtnWifiAwb, BtnWifiColorNormal, BtnWifiColorHlg, BtnWifiColorDlog,
            BtnWifiAfS, BtnWifiAfC, BtnWifiAudioMono, BtnWifiAudioStereo);
        WifiProPanel.Opacity = proOn ? 1.0 : 0.45;
        if (!wifi)
        {
            WifiProHintText.Text = "";
            WifiProHintText.Visibility = Visibility.Collapsed;
        }
        else
        {
            WifiProHintText.Visibility = Visibility.Visible;
            WifiProHintText.Text = proOn
                ? "Pro 模式已开启，可自由调整高级画面与音频参数"
                : "请先开启上方「Pro 模式」以解锁曝光、ISO、快门、EV、色温、色彩、对焦与声道";
        }

        // TabTracking: Wi-Fi DUML ActiveTrack & tap focus card
        SetControlsEnabled(wifi,
            ChkWifiBoxActiveTrack, WifiTrackModeCombo, BtnWifiBoxSelect,
            BtnWifiStopTrack, BtnWifiPollTrack, ChkWifiTapFocus, ChkWifiTapMeter);
        WifiTrackCard.Opacity = wifi ? 1.0 : 0.6;

        // TabTracking: USB PC-side tracker & coop cards (disabled whenever Wi-Fi is connected)
        SetControlsEnabled(!wifi,
            BtnBoxSelect, BtnTrackFace, BtnStopTrack, AlgoCombo,
            FrameLeft, FrameCenter, FrameRight,
            SlTargetY, SlHeadroom, SlTrackSens, SlTrackDz, ChkAutoZoom);
        UsbTrackCard.Opacity = wifi ? 0.55 : 1.0;

        SetControlsEnabled(!wifi, BtnCoopToggle, BtnSyncPose);
        UsbCoopCard.Opacity = wifi ? 0.55 : 1.0;

        // TabOutput: show contextual captions whenever Wi-Fi is connected
        WifiOutputAudioNote.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
        WifiOutputRecNote.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;

        // TabSettings: runtime Wi-Fi commands require Wi-Fi; USB/UVC device controls are disabled on Wi-Fi
        BtnWifiRestartLv.IsEnabled = wifi;
        BtnWifiSendRaw.IsEnabled = wifi;
        SetControlsEnabled(!wifi, ModelProfileCombo, VideoDeviceCombo, BtnRefreshDevices, BtnRescanSettings);
        BtnCaps.IsEnabled = usb && !wifi;
        UsbModelDeviceCard.Opacity = wifi ? 0.55 : 1.0;
        UsbModelDeviceHint.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(BtnCaps, wifi
            ? "Wi-Fi 连接期间已禁用 USB/UVC 能力自检"
            : usb ? null : "仅在连接 USB/UVC 设备时可读取硬件能力矩阵");
    }

    private static void SetControlsEnabled(bool enabled, params Control[] controls)
    {
        foreach (var c in controls)
            c.IsEnabled = enabled;
    }

    private void ApplyPresetButtonsEnabled()
    {
        bool enabled = !_wifi.IsConnected;
        foreach (var child in PresetGrid.Children)
        {
            if (child is Button b) b.IsEnabled = enabled;
        }
    }

    private void UpdateWifiStatusPill(bool wifiOn)
    {
        if (wifiOn)
        {
            StatusPillText.Text = "● Wi-Fi";
            StatusPill.Background = new SolidColorBrush(Color.FromArgb(32, 0, 190, 220));
            StatusPill.BorderBrush = new SolidColorBrush(Color.FromArgb(95, 0, 190, 220));
            StatusPillText.Foreground = new SolidColorBrush(Color.FromArgb(255, 92, 225, 245));
            ModelBadgeText.Text = "Pocket · Wi-Fi";
        }
        else if (_connected)
        {
            SetConnectedUi(true, OsmoMimo.Core.Localization.Loc.T("status_connected"), _probeData != null ? $"{_probeData.ModelName} · {_probeData.Name}" : "");
            UpdateModelBadge();
        }
        else
        {
            SetConnectedUi(false, OsmoMimo.Core.Localization.Loc.T("status_disconnected"));
            UpdateModelBadge();
        }
    }

    private void OnWifiTelemetryUpdated(Pocket3WifiTelemetry t)
    {
        _lastWifiTelemetry = t;
        _wifiRecordingState = t.Recording == true;
        BtnWifiRec.Content = _wifiRecordingState ? "停止录像 (机内)" : "开始录像 (机内)";

        if (t.ProModeEnabled.HasValue && t.ProModeEnabled != _lastProReadback)
        {
            _lastProReadback = t.ProModeEnabled;
            _suppressWifiUiEvents = true;
            ChkWifiPro.IsOn = t.ProModeEnabled.Value;
            _suppressWifiUiEvents = false;
            UpdateProtocolControlStates();
        }
        if (t.ExposureMode is "AUTO" or "MANUAL")
        {
            BtnWifiExpAuto.IsChecked = t.ExposureMode == "AUTO";
            BtnWifiExpManual.IsChecked = t.ExposureMode == "MANUAL";
        }
        if (_toolbarShowingWifi) SyncWifiToolbarFormats(t);
        SyncDockCaptureVisuals();

        string bat = t.BatteryPercent.HasValue
            ? $"{t.BatteryPercent}%{(t.BatteryCharging == true ? "⚡" : "")}"
            : "--";
        string sd = t.StorageFreeMiB.HasValue && t.StorageTotalMiB.HasValue
            ? $"{t.StorageFreeMiB.Value / 1024.0:F1}/{t.StorageTotalMiB.Value / 1024.0:F1} GB"
            : "--";
        string gim = t.HasGimbal
            ? $"P:{t.PitchDeg:F1}° R:{t.RollDeg:F1}° Y:{t.YawContinuousDeg:F1}°"
            : "--";
        string rec = t.Recording == true ? $"REC {t.ElapsedRecordSec ?? 0}s" : "待机";
        string hb = t.HeartbeatAgeMs >= 0 ? $"{t.HeartbeatAgeMs}ms" : "无";
        string health = t.Connected && (t.HeartbeatAgeMs > 3500 || t.TxLagSlots >= 8)
            ? $"{t.StatusMessage} [⚠ 链路卡顿，建议重启相机无线]"
            : t.StatusMessage;

        string vidInfo = t.VideoWidth > 0 && t.VideoHeight > 0
            ? $"{t.VideoWidth}×{t.VideoHeight} · {t.VideoBitrateMbps:F1}Mbps · {t.VideoFramesDecoded}帧 ({t.VideoPackets}包)"
            : $"{t.VideoFramesDecoded}帧 ({t.VideoPackets}包)";

        WifiStatusText.Text =
            $"{health}\n" +
            $"心跳:{hb} · 滞后:{t.TxLagSlots}槽 · 电量:{bat} · SD:{sd}\n" +
            $"状态:{rec} ({Pocket3WifiCommands.ShootingModeName(t.ShootingModeCode)}) · 图传:{vidInfo}\n" +
            $"云台:{gim}";

        string mode = Pocket3WifiCommands.ShootingModeName(t.ShootingModeCode);
        string res = $"{t.VideoResolution ?? "--"} {t.VideoFrameRate ?? ""} {t.VideoCompression ?? ""}".Trim();
        string ev = t.EvThirdStops.HasValue ? $"EV {t.EvThirdStops.Value / 3.0:+0.0;-0.0;0.0}" : "EV --";
        string iso = t.EffectiveIso.HasValue ? $"ISO {t.EffectiveIso}" : "ISO --";
        string at = t.HasActiveTrackBox ? $" | 跟随:{t.ActiveTrackState}({t.TrackCx:F2},{t.TrackCy:F2})" : "";
        WifiCamReadbackText.Text =
            $"{mode} | {res} | {t.SensorOrientation ?? "--"}\n" +
            $"{t.ExposureMode ?? "--"} | {iso} | {ev} | {t.WhiteBalance ?? "--"} | {t.ColorProfile ?? "--"} | {t.FocusMode ?? "--"}{at}";

        WifiCamReadbackBorder.Visibility = t.Connected ? Visibility.Visible : Visibility.Collapsed;
        WifiModeSummaryBorder.Visibility = t.Connected ? Visibility.Visible : Visibility.Collapsed;
        WifiSubModeReadbackBorder.Visibility = t.Connected ? Visibility.Visible : Visibility.Collapsed;

        string pbTag = t.InPlaybackMode ? " [回放中]" : "";
        WifiModeSummaryText.Text = $"当前：{mode}{pbTag} · {res} · {t.SensorOrientation ?? "--"}";
        foreach (var mb in _wifiModeButtons)
        {
            if (mb.Tag is string hex && TryParseHexByte(hex, out byte code))
                mb.IsChecked = t.ShootingModeCode.HasValue && t.ShootingModeCode.Value == code;
        }

        string photoPart = $"拍照:{t.PhotoFrame ?? "--"}/{t.PhotoFormat ?? "--"}/倒计{(t.PhotoCountdownSec.HasValue ? $"{t.PhotoCountdownSec}s" : "--")}{(t.PhotosRemaining.HasValue && t.ShootingModeCode == 0x05 ? $" 余{t.PhotosRemaining}张" : "")}";
        string intervalStr = t.TimelapseIntervalTenths.HasValue ? $"{t.TimelapseIntervalTenths.Value / 10.0:F1}s" : "--";
        string durStr = t.TimelapseDurationSec.HasValue ? (t.TimelapseDurationSec.Value == 0 ? "∞" : $"{t.TimelapseDurationSec.Value}s") : "--";
        string hlStr = t.HyperlapseSpeed.HasValue ? (t.HyperlapseSpeed.Value == 0 ? "Auto" : $"{t.HyperlapseSpeed.Value}×") : "--";
        string lapsePart = $"延时:{t.TimelapseOutput ?? "--"} 间隔{intervalStr} 时长{durStr} · 移延{hlStr}";
        string mlPart = $"轨迹:{t.MotionlapseDirection ?? "--"}{(t.MotionlapseWaypointCount.HasValue ? $" {t.MotionlapseWaypointCount}/4点" : "")}{(t.MotionlapsePreviewActive == true ? "(预览中)" : "")}";
        string panoPart = $"全景:{t.PanoramaType ?? "--"}/{t.PanoramaFormat ?? "--"} · 云台smart={t.SmartGimbalModeHex ?? "--"}";
        WifiSubModeReadbackText.Text = $"{photoPart}\n{lapsePart}\n{mlPart} | {panoPart}";

        if (!_connected && t.Connected && t.HasGimbal)
        {
            PoseReadout.Text = $"P:{t.PitchDeg:+0.0;-0.0;0.0}°  R:{t.RollDeg:+0.0;-0.0;0.0}°  Y:{t.YawContinuousDeg:+0.0;-0.0;0.0}°";
        }

        FlushWifiLogs();
    }

    private void FlushWifiLogs()
    {
        if (!_wifiLogDirty) return;
        _wifiLogDirty = false;
        var wifiText = _wifi.GetRecentLogsText();
        string text = _bleLogs.Count == 0
            ? wifiText
            : string.Join(Environment.NewLine, _bleLogs) + (string.IsNullOrEmpty(wifiText) ? "" : Environment.NewLine + wifiText);
        WifiLogBox.Text = text;
        WifiLogBox.SelectionStart = text.Length;
    }

    private void OnWifiLiveViewOptionToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressWifiUiEvents || _settings == null || ChkWifiLiveView == null) return;
        _settings.WifiEnableLiveView = ChkWifiLiveView.IsOn;
        _settings.Save();
    }

    private void OnWifiUseVideoToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressWifiUiEvents) return;
        _useWifiVideo = ChkWifiUseVideo.IsOn;
        _lastWifiFrameSeq = -1;
        _lastFrameSeq = -1;
        if (_useWifiVideo && !_wifi.IsConnected)
            SetStatus("已开启 Wi-Fi 画面预览（连接 Wi-Fi 后开始显示）", true);
    }

    private void OnWifiCopyLogClick(object sender, RoutedEventArgs e)
    {
        var wifiText = _wifi.GetRecentLogsText();
        string text = _bleLogs.Count == 0
            ? wifiText
            : string.Join(Environment.NewLine, _bleLogs) + (string.IsNullOrEmpty(wifiText) ? "" : Environment.NewLine + wifiText);
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
        SetStatus("已复制 BLE + Wi-Fi 验证日志到剪贴板", true);
    }

    private void OnWifiOpenLogClick(object sender, RoutedEventArgs e)
    {
        var cfgDir = Path.GetDirectoryName(AppSettings.ResolveConfigFile()) ?? AppContext.BaseDirectory;
        OpenFolder(Path.Combine(cfgDir, "logs"));
    }

    private void OnWifiRestartLvClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected) { SetStatus("请先连接 Pocket Wi-Fi", true); return; }
        _lastWifiFrameSeq = -1;
        _wifi.QueueLiveViewRestart();
        SetStatus("已重新发送图传启动请求", true);
    }

    private void OnWifiSendRawClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected) { SetStatus("请先连接 Pocket Wi-Fi", true); return; }
        if (!TryParseHexByte(RawSetBox.Text, out byte cmdSet)
            || !TryParseHexByte(RawCmdBox.Text, out byte cmdId)
            || !TryParseHexByte(RawRecvTypeBox.Text, out byte recvType)
            || !TryParseHexByte(RawRecvIdBox.Text, out byte recvId)
            || !byte.TryParse(RawCmdTypeBox.Text.Trim(), out byte cmdType)
            || cmdType > 7)
        {
            SetStatus("原始 DUML 参数格式有误（Set/Cmd/RType/RId 为 2 位十六进制，CType 为 0-7）", true);
            return;
        }
        byte[] payload;
        try
        {
            var hex = new string((RawPayloadBox.Text ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-' && c != ':').ToArray());
            if (hex.Length % 2 != 0) throw new FormatException("Hex 长度必须为偶数");
            payload = hex.Length == 0 ? Array.Empty<byte>() : Convert.FromHexString(hex);
        }
        catch (Exception ex)
        {
            SetStatus($"Payload Hex 解析失败：{ex.Message}", true);
            return;
        }

        _wifi.QueueCommand(new Pocket3WifiCommand(
            cmdSet, cmdId, payload, recvType, recvId, cmdType,
            Label: $"[RAW] {cmdSet:X2}/{cmdId:X2}"), watchReply: true);
        _wifiLogDirty = true;
        FlushWifiLogs();
        SetStatus($"已入队原始指令 {cmdSet:X2}/{cmdId:X2} ({payload.Length} B)", true);
    }

    private static bool TryParseHexByte(string? s, out byte val)
    {
        val = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        string t = s.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        return byte.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
    }

    // ---- Camera Parameter Handlers ----
    private void OnWifiRecClick(object sender, RoutedEventArgs e) => ToggleWifiRecord();
    private void OnWifiPhotoClick(object sender, RoutedEventArgs e) => TriggerWifiPhoto();

    private void ToggleWifiRecord()
    {
        if (!_wifi.IsConnected) { SetStatus("请先连接 Pocket Wi-Fi", true); return; }
        bool start = !_wifiRecordingState;
        _wifi.QueueCommand(Pocket3WifiCommands.Record(start));
        SetStatus(start ? "已发送机内开始录像请求" : "已发送机内停止录像请求", true);
    }

    private void TriggerWifiPhoto()
    {
        if (!_wifi.IsConnected) { SetStatus("请先连接 Pocket Wi-Fi", true); return; }
        if (_wifiRecordingState) { SetStatus("相机正在录像中，请先停止录像再拍照", true); return; }
        _wifi.QueueCommand(Pocket3WifiCommands.ShootPhoto());
        _flashAlpha = 0.7;
        CanvasView.SetFlashAlpha(_flashAlpha);
        _flashTimer.Start();
        SetStatus("已发送机内拍照请求", true);
    }

    private void SyncDockCaptureVisuals()
    {
        if (_recorder.IsRecording) return;
        if (_wifi.IsConnected && _wifiRecordingState)
        {
            BtnRecord.IsRecording = true;
            int sec = _lastWifiTelemetry.ElapsedRecordSec ?? 0;
            RecTopText.Text = $"● SD REC {sec / 60:00}:{sec % 60:00}";
            RecTopBadge.Visibility = Visibility.Visible;
        }
        else
        {
            BtnRecord.IsRecording = false;
            RecTopBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void PopulateWifiToolbarFormats()
    {
        _toolbarShowingWifi = true;

        ResFlyout.Items.Clear();
        foreach (var opt in Pocket3WifiCommands.VideoResolutionOptions)
        {
            byte resCode = opt.Code;
            string resLbl = opt.Label;
            var item = new ToggleMenuFlyoutItem { Text = resLbl };
            item.Click += (_, _) =>
            {
                if (!_wifi.IsConnected) return;
                if (_wifiRecordingState) { SetStatus("录像中无法切换分辨率", true); return; }
                byte fpsCode = _lastWifiTelemetry.VideoFrameRateCode ?? 0x03;
                byte slowMo = _lastWifiTelemetry.ShootingModeCode == 0x00
                    ? (fpsCode == 0x08 ? (byte)0x08 : fpsCode == 0x07 ? (byte)0x04 : (byte)0x00)
                    : (byte)0x00;
                _wifi.QueueCommand(Pocket3WifiCommands.SetVideoFormat(resCode, fpsCode, slowMo, resLbl));
                SetStatus($"已切换机内分辨率：{resLbl}", true);
            };
            ResFlyout.Items.Add(item);
        }

        FpsFlyout.Items.Clear();
        foreach (var opt in Pocket3WifiCommands.VideoFrameRateOptions)
        {
            byte fpsCode = opt.Code;
            string fpsLbl = opt.Label;
            var item = new ToggleMenuFlyoutItem { Text = fpsLbl };
            item.Click += (_, _) =>
            {
                if (!_wifi.IsConnected) return;
                if (_wifiRecordingState) { SetStatus("录像中无法切换帧率", true); return; }
                byte resCode = _lastWifiTelemetry.VideoResolutionCode ?? 0x0A;
                byte slowMo = _lastWifiTelemetry.ShootingModeCode == 0x00
                    ? (fpsCode == 0x08 ? (byte)0x08 : fpsCode == 0x07 ? (byte)0x04 : (byte)0x00)
                    : (byte)0x00;
                _wifi.QueueCommand(Pocket3WifiCommands.SetVideoFormat(resCode, fpsCode, slowMo, fpsLbl));
                SetStatus($"已切换机内帧率：{fpsLbl}", true);
            };
            FpsFlyout.Items.Add(item);
        }

        CodecFlyout.Items.Clear();
        foreach (var (label, hevc) in new[] { ("H.264", false), ("HEVC", true) })
        {
            var item = new ToggleMenuFlyoutItem { Text = label };
            item.Click += (_, _) =>
            {
                if (!_wifi.IsConnected) return;
                if (_wifiRecordingState) { SetStatus("录像中无法切换编码", true); return; }
                _wifi.QueueCommand(Pocket3WifiCommands.VideoCompression(hevc));
                SetStatus($"已切换机内编码：{label}", true);
            };
            CodecFlyout.Items.Add(item);
        }
    }

    private void SyncWifiToolbarFormats(Pocket3WifiTelemetry t)
    {
        if (!_toolbarShowingWifi) return;
        string res = t.VideoResolution ?? "机内规格";
        string fps = t.VideoFrameRate ?? "-- fps";
        string codec = t.VideoCompression ?? "--";
        ResBtn.Content = res;
        FpsBtn.Content = fps;
        CodecBtn.Content = codec;
        foreach (var mi in ResFlyout.Items.OfType<ToggleMenuFlyoutItem>())
            mi.IsChecked = mi.Text == t.VideoResolution;
        foreach (var mi in FpsFlyout.Items.OfType<ToggleMenuFlyoutItem>())
            mi.IsChecked = mi.Text == t.VideoFrameRate;
        foreach (var mi in CodecFlyout.Items.OfType<ToggleMenuFlyoutItem>())
            mi.IsChecked = mi.Text == t.VideoCompression;
    }

    private void RestoreUsbToolbarFormats()
    {
        _toolbarShowingWifi = false;
        if (_connected && _formatTree.Count > 0 && _probeData != null)
        {
            PopulateFormatTree(_probeData.Formats);
        }
        else
        {
            ResFlyout.Items.Clear();
            FpsFlyout.Items.Clear();
            CodecFlyout.Items.Clear();
            ResBtn.Content = OsmoMimo.Core.Localization.Loc.T("res_placeholder");
            FpsBtn.Content = "-- fps";
            CodecBtn.Content = "--";
        }
    }

    private void OnWifiExpModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb || tb.Tag is not string tag) return;
        bool manual = tag == "manual";
        BtnWifiExpAuto.IsChecked = !manual;
        BtnWifiExpManual.IsChecked = manual;
        _wifi.QueueCommand(Pocket3WifiCommands.ExposureMode(manual));
    }

    private void OnWifiIsoChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWifiUiEvents || !_wifi.IsConnected || WifiIsoCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not byte code) return;
        _wifi.QueueCommand(Pocket3WifiCommands.ManualIso(code, ci.Content?.ToString() ?? ""));
    }

    private void OnWifiIsoMaxChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWifiUiEvents || !_wifi.IsConnected || WifiIsoMaxCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not byte code) return;
        _wifi.QueueCommand(Pocket3WifiCommands.IsoMax(code, ci.Content?.ToString() ?? ""));
    }

    private void OnWifiShutterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWifiUiEvents || !_wifi.IsConnected || WifiShutterCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not int idx) return;
        if (idx < 0 || idx >= Pocket3WifiCommands.ShutterOptions.Length) return;
        var opt = Pocket3WifiCommands.ShutterOptions[idx];
        _wifi.QueueCommand(Pocket3WifiCommands.Shutter(opt.Payload, opt.Label));
    }

    private void OnWifiEvChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWifiUiEvents || !_wifi.IsConnected || WifiEvCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not int thirds) return;
        _wifi.QueueCommand(Pocket3WifiCommands.AutoEv(thirds));
    }

    private void OnWifiWbChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWifiUiEvents || !_wifi.IsConnected || WifiWbCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not int kelvin) return;
        _wifi.QueueCommand(Pocket3WifiCommands.WhiteBalanceKelvin(kelvin));
    }

    private void OnWifiAwbClick(object sender, RoutedEventArgs e) =>
        _wifi.QueueCommand(Pocket3WifiCommands.WhiteBalanceAuto());

    private void OnWifiColorClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string hex || !TryParseHexByte(hex, out byte code)) return;
        _wifi.QueueCommand(Pocket3WifiCommands.ColorProfile(code, b.Content?.ToString() ?? hex));
    }

    private void OnWifiFocusModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        _wifi.QueueCommand(Pocket3WifiCommands.FocusMode(tag == "afc"));
    }

    private void OnWifiCodecClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        _wifi.QueueCommand(Pocket3WifiCommands.VideoCompression(tag == "hevc"));
    }

    private void OnWifiProToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressWifiUiEvents) return;
        bool on = ChkWifiPro.IsOn;
        _lastProReadback = on;
        UpdateProtocolControlStates();
        if (_wifi.IsConnected)
            _wifi.QueueCommand(Pocket3WifiCommands.ProEnabled(on));
    }

    private void OnWifiShowcaseToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressWifiUiEvents || !_wifi.IsConnected) return;
        _wifi.QueueCommand(Pocket3WifiCommands.ProductShowcase(ChkWifiShowcase.IsOn));
    }

    private void OnWifiAudioClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        _wifi.QueueCommand(Pocket3WifiCommands.AudioChannel(tag == "stereo"));
    }

    private void OnWifiGimbalLockClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string tag) return;
        _wifi.QueueCommand(Pocket3WifiCommands.GimbalLock(tag == "lock"));
    }

    private void OnWifiModeClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected || sender is not ToggleButton tb || tb.Tag is not string hex || !TryParseHexByte(hex, out byte code)) return;
        if (_lastWifiTelemetry.Recording == true)
        {
            SetStatus("录像中无法切换拍摄模式，请先停止录像", true);
            return;
        }
        _wifi.QueueCommand(Pocket3WifiCommands.SetShootingMode(code));
        SetStatus($"已切换拍摄模式：{Pocket3WifiCommands.ShootingModeName(code)}", true);
    }

    private void OnWifiApplyFormatClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected) return;
        if (WifiVideoResCombo.SelectedItem is not ComboBoxItem ri || ri.Tag is not byte resCode) return;
        if (WifiVideoFpsCombo.SelectedItem is not ComboBoxItem fi || fi.Tag is not byte fpsCode) return;
        byte slowMo = _lastWifiTelemetry.ShootingModeCode == 0x00
            ? (fpsCode == 0x08 ? (byte)0x08 : fpsCode == 0x07 ? (byte)0x04 : (byte)0x00)
            : (byte)0x00;
        string lbl = $"{ri.Content} {fi.Content}{(slowMo > 0 ? $" {slowMo}×" : "")}";
        _wifi.QueueCommand(Pocket3WifiCommands.SetVideoFormat(resCode, fpsCode, slowMo, lbl));
        SetStatus($"已设置视频规格：{lbl}", true);
    }

    private void OnWifiOpenAlbumClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected)
        {
            SetStatus("请先连接 Pocket Wi-Fi 再打开机内相册", true);
            return;
        }
        if (_lastWifiTelemetry.Recording == true)
        {
            SetStatus("相机正在录像中，请先停止录像再进入机内相册", true);
            return;
        }
        if (_albumWin != null)
        {
            _albumWin.Activate();
            return;
        }
        string dlDir = Path.Combine(_settings.Recording.RecordDir, "Pocket3_Album");
        _albumWin = new OsmoMimo.WinUI.Windows.Pocket3AlbumWindow(_wifi, dlDir);
        _albumWin.AlbumClosed += () => DispatcherQueue.TryEnqueue(() =>
        {
            _albumWin = null;
            _lastWifiFrameSeq = -1;
            if (_wifi.IsConnected)
                _wifi.ExitAlbumAndResumeLiveView();
        });
        _albumWin.Activate();
    }

    private byte GetSelectedWifiTrackTargetType() =>
        WifiTrackModeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is byte m ? m : (byte)0x00;

    private void OnWifiStopTrackClick(object sender, RoutedEventArgs e)
    {
        _wifi.QueueCommand(Pocket3WifiCommands.ActiveTrackStop());
        Task.Delay(200).ContinueWith(_ => _wifi.QueueCommand(Pocket3WifiCommands.ActiveTrackPoll()));
    }

    private void OnWifiPollTrackClick(object sender, RoutedEventArgs e) =>
        _wifi.QueueCommand(Pocket3WifiCommands.ActiveTrackPoll());

    private void OnWifiTapProbeToggled(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, ChkWifiTapFocus) && ChkWifiTapFocus.IsChecked == true)
            ChkWifiTapMeter.IsChecked = false;
        else if (ReferenceEquals(sender, ChkWifiTapMeter) && ChkWifiTapMeter.IsChecked == true)
            ChkWifiTapFocus.IsChecked = false;

        CanvasView.TapFocusMode = ChkWifiTapFocus.IsChecked == true || ChkWifiTapMeter.IsChecked == true;
    }

    private void OnCanvasTapFocus(double nx, double ny)
    {
        if (!_wifi.IsConnected)
        {
            SetStatus("请先连接 Pocket Wi-Fi 再使用机内点选探针", true);
            return;
        }
        if (ChkWifiTapFocus.IsChecked == true)
        {
            _wifi.QueueCommand(Pocket3WifiCommands.FocusAreaProbe(nx, ny));
            SetStatus($"已发送点选对焦 ({nx:F2}, {ny:F2})", true);
        }
        else if (ChkWifiTapMeter.IsChecked == true)
        {
            _wifi.QueueCommand(Pocket3WifiCommands.SpotMeteringProbe(nx, ny));
            SetStatus($"已发送区域对焦 ({nx:F2}, {ny:F2})", true);
        }
    }
}
