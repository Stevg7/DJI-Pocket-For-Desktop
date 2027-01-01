using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OsmoMimo.Core.Hardware.Wifi;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Media;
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
    private byte? _lastIsoMaxReadback;
    private string? _lastAudioReadback;
    private bool? _lastShowcaseReadback;
    private int _lastShootingModeCode = -2;
    private bool _hasWifi = true;
    private bool _hasBt = true;
    private bool _bleApJoined;
    private bool _bleWakeBusy;
    private bool _bleJoinBusy;
    private bool _wifiConnectBusy;
    private bool _wirelessCheckBusy;
    private bool _wifiBannerDismissed;
    private bool _lastDualConnState;
    private bool _wifiShowcaseActive;
    private string? _wifiFocusModeCache;
    private string? _wifiColorCache;
    private string? _wifiCodecCache;
    private bool _wifiAwbActive;
    private string _wifiAudioMode = "";
    private long _lastGimbalCmdTs;
    private long _lastWifiZoomCmdTs;
    private long _lastWifiZoomSendTs;
    private double _wifiZoomTarget = 1.0;
    private int _wifiCountdownPending;
    private long _lastWifiCountdownCmdTs;
    private int _lastVideoCapCount = -1;
    private string _lastCapModeKey = "";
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
        WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = Loc.T("wifi_track_smart"), Tag = (byte)0x00 });
        WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = Loc.T("wifi_track_face"), Tag = (byte)0x01 });
        WifiTrackModeCombo.Items.Add(new ComboBoxItem { Content = Loc.T("wifi_track_smart_alt"), Tag = (byte)0x02 });
        WifiTrackModeCombo.SelectedIndex = 0; // default to Smart/Object tracking

        _suppressWifiUiEvents = true;
        PopulateWifiVideoResCombo();
        _suppressWifiUiEvents = false;

        _wifiModeButtons = new[]
        {
            BtnWifiModeVideo, BtnWifiModePhoto, BtnWifiModeSlowMo, BtnWifiModeLowLight,
            BtnWifiModeTimelapse, BtnWifiModeHyperlapse, BtnWifiModeMotionlapse, BtnWifiModePano,
        };

        _suppressWifiUiEvents = false;

        _wifi.ConnectionChanged += ok => DispatcherQueue.TryEnqueue(() => OnWifiConnectionChanged(ok));
        _wifi.TelemetryUpdated += t => DispatcherQueue.TryEnqueue(() => OnWifiTelemetryUpdated(t));
        _wifi.CommandReplied += (cmd, pl) => DispatcherQueue.TryEnqueue(() => OnWifiCommandReplied(cmd, pl));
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
        _ble.CredentialsReceived += (ssid, _) => DispatcherQueue.TryEnqueue(() =>
        {
            SetStatus($"BLE 已获取热点 \"{ssid}\"，请继续点击「② 加入相机热点」或「复制密码」", true);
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

    private void RestoreExpandedCards()
    {
        var map = _settings.ExpandedCards;
        JoystickExpander.IsExpanded = map.TryGetValue(JoystickExpander.Name, out bool j) ? j : _settings.JoystickExpanded;
        Expander[] cards =
        {
            UsbGimbalCard, UsbPresetsCard,
            ExpColorLut, ExpColorGrade, ExpMonitor, ExpTransform,
            UsbTrackCard, UsbCoopCard,
            ExpAudio, ExpRecord, ExpSnapshot, ExpVcam,
            ExpWifiConnect, WifiModeCard, WifiCamExpander, WifiTrackCard, WifiGimbalCard,
            UsbModelDeviceCard, ExpDiag, ExpGeneral,
        };
        foreach (var c in cards)
        {
            if (map.TryGetValue(c.Name, out bool exp))
                c.IsExpanded = exp;
        }
    }

    private void ShowFfmpegMissingBanner()
    {
        if (FfmpegMissingBanner == null) return;
        FfmpegMissingBanner.Title = Loc.T("ffmpeg_banner_title");
        FfmpegMissingBanner.Message = Loc.T("ffmpeg_banner_msg");
        FfmpegMissingBanner.IsOpen = true;
    }

    private void OnWifiBannerClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (args.Reason == InfoBarCloseReason.CloseButton)
            _wifiBannerDismissed = true;
    }

    private void OnWifiVideoResComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWifiUiEvents) return;
        if (WifiVideoResCombo.SelectedItem is ComboBoxItem ri && ri.Tag is byte resCode)
        {
            byte? curFps = WifiVideoFpsCombo.SelectedItem is ComboBoxItem fi && fi.Tag is byte fc ? fc : _lastWifiTelemetry.VideoFrameRateCode;
            _suppressWifiUiEvents = true;
            PopulateWifiVideoFpsCombo(resCode, curFps);
            _suppressWifiUiEvents = false;
            ApplySelectedWifiVideoFormat();
        }
    }

    private void OnWifiVideoFpsComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressWifiUiEvents) return;
        ApplySelectedWifiVideoFormat();
    }

    private List<(string Label, byte Code)> GetAvailableVideoResolutions()
    {
        if (_lastWifiTelemetry.SupportedVideoFormats is { Length: > 0 } caps)
        {
            var seen = new HashSet<byte>();
            var list = new List<(string Label, byte Code)>();
            foreach (var c in caps)
            {
                if (seen.Add(c.ResCode))
                    list.Add((Pocket3WifiCommands.VideoResolutionName(c.ResCode), c.ResCode));
            }
            if (list.Count > 0) return list;
        }
        return Pocket3WifiCommands.GetFallbackVideoResolutions(_lastWifiTelemetry.ShootingModeCode);
    }

    private List<(string Label, byte Code)> GetAvailableVideoFps(byte resCode)
    {
        if (_lastWifiTelemetry.SupportedVideoFormats is { Length: > 0 } caps)
        {
            var seen = new HashSet<byte>();
            var list = new List<(string Label, byte Code)>();
            foreach (var c in caps)
            {
                if (c.ResCode == resCode && seen.Add(c.FpsCode))
                    list.Add((Pocket3WifiCommands.VideoFrameRateName(c.FpsCode), c.FpsCode));
            }
            if (list.Count > 0) return list.OrderBy(x => x.Code).ToList();
        }
        return Pocket3WifiCommands.GetFallbackVideoFps(resCode, _lastWifiTelemetry.ShootingModeCode);
    }

    private void PopulateWifiVideoResCombo(byte? preferredRes = null, byte? preferredFps = null)
    {
        var resOpts = GetAvailableVideoResolutions();
        WifiVideoResCombo.Items.Clear();
        int selIdx = 0;
        for (int i = 0; i < resOpts.Count; i++)
        {
            WifiVideoResCombo.Items.Add(new ComboBoxItem { Content = resOpts[i].Label, Tag = resOpts[i].Code });
            if (preferredRes.HasValue && resOpts[i].Code == preferredRes.Value) selIdx = i;
        }
        if (resOpts.Count > 0)
        {
            WifiVideoResCombo.SelectedIndex = selIdx;
            PopulateWifiVideoFpsCombo(resOpts[selIdx].Code, preferredFps);
        }
    }

    private void PopulateWifiVideoFpsCombo(byte resCode, byte? preferredFps = null)
    {
        var fpsOpts = GetAvailableVideoFps(resCode);
        WifiVideoFpsCombo.Items.Clear();
        int selIdx = Math.Min(2, Math.Max(0, fpsOpts.Count - 1));
        for (int i = 0; i < fpsOpts.Count; i++)
        {
            WifiVideoFpsCombo.Items.Add(new ComboBoxItem { Content = fpsOpts[i].Label, Tag = fpsOpts[i].Code });
            if (preferredFps.HasValue && fpsOpts[i].Code == preferredFps.Value) selIdx = i;
        }
        if (fpsOpts.Count > 0) WifiVideoFpsCombo.SelectedIndex = selIdx;
    }

    private void SyncProToggleHighlights()
    {
        BtnWifiColorNormal.IsChecked = _wifiColorCache == "Normal";
        BtnWifiColorHlg.IsChecked = _wifiColorCache == "HLG";
        BtnWifiColorDlog.IsChecked = _wifiColorCache == "D-Log M";

        BtnWifiShowcase.IsChecked = _wifiShowcaseActive;
        BtnWifiAfS.IsChecked = !_wifiShowcaseActive && _wifiFocusModeCache == "AF-S";
        BtnWifiAfC.IsChecked = !_wifiShowcaseActive && _wifiFocusModeCache == "AF-C";

        BtnWifiH264.IsChecked = _wifiCodecCache == "H.264";
        BtnWifiHevc.IsChecked = _wifiCodecCache == "HEVC";

        BtnWifiAudioMono.IsChecked = _wifiAudioMode == "mono";
        BtnWifiAudioStereo.IsChecked = _wifiAudioMode == "stereo";
        BtnWifiAwb.IsChecked = _wifiAwbActive;
    }

    private static void SetChipActive(Border border, bool active)
    {
        if (active)
        {
            border.Background = new SolidColorBrush(Color.FromArgb(46, 0, 191, 160));
            border.BorderBrush = new SolidColorBrush(Color.FromArgb(170, 0, 214, 180));
        }
        else
        {
            border.Background = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
            border.BorderBrush = new SolidColorBrush(Color.FromArgb(32, 255, 255, 255));
        }
    }

    private static bool SelectComboByTagInt(ComboBox combo, int value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem ci && ci.Tag is int t && t == value)
            {
                if (combo.SelectedIndex != i) combo.SelectedIndex = i;
                return true;
            }
        }
        return false;
    }

    private static bool SelectComboByTagByte(ComboBox combo, byte value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem ci && ci.Tag is byte t && t == value)
            {
                if (combo.SelectedIndex != i) combo.SelectedIndex = i;
                return true;
            }
        }
        return false;
    }

    private static void SelectClosestIsoCombo(ComboBox combo, uint effectiveIso)
    {
        if (effectiveIso == 0) return;
        int bestIdx = -1;
        double bestDist = double.MaxValue;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem ci && int.TryParse(ci.Content?.ToString(), out int v) && v > 0)
            {
                double dist = Math.Abs(Math.Log(effectiveIso) - Math.Log(v));
                if (dist < bestDist) { bestDist = dist; bestIdx = i; }
            }
        }
        if (bestIdx >= 0 && combo.SelectedIndex != bestIdx) combo.SelectedIndex = bestIdx;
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
            Step1Badge.Text = Loc.T("wifi_badge_awake");
            Step1Badge.Foreground = tealBrush;
        }
        else if (!_hasBt)
        {
            Step1Badge.Text = Loc.T("wifi_badge_no_bt");
            Step1Badge.Foreground = amberBrush;
        }
        else if (activeStep == 1)
        {
            Step1Badge.Text = Loc.T("wifi_badge_next");
            Step1Badge.Foreground = tealBrush;
        }
        else
        {
            Step1Badge.Text = Loc.T("wifi_badge_not_started");
            Step1Badge.Foreground = mutedBrush;
        }

        if (onPocketAp)
        {
            Step2Badge.Text = Loc.T("wifi_badge_joined");
            Step2Badge.Foreground = tealBrush;
        }
        else if (!_hasWifi)
        {
            Step2Badge.Text = Loc.T("wifi_badge_no_wifi");
            Step2Badge.Foreground = amberBrush;
        }
        else if (activeStep == 2)
        {
            Step2Badge.Text = Loc.T("wifi_badge_next");
            Step2Badge.Foreground = tealBrush;
        }
        else if (hasCreds)
        {
            Step2Badge.Text = Loc.T("wifi_badge_can_join");
            Step2Badge.Foreground = secondaryBrush;
        }
        else
        {
            Step2Badge.Text = Loc.T("wifi_badge_wait_wake");
            Step2Badge.Foreground = mutedBrush;
        }

        if (connected)
        {
            Step3Badge.Text = Loc.T("wifi_badge_connected");
            Step3Badge.Foreground = tealBrush;
        }
        else if (connecting || _wifiConnectBusy)
        {
            Step3Badge.Text = Loc.T("wifi_badge_connecting");
            Step3Badge.Foreground = tealBrush;
        }
        else if (!_hasWifi)
        {
            Step3Badge.Text = Loc.T("wifi_badge_no_wifi");
            Step3Badge.Foreground = amberBrush;
        }
        else if (activeStep == 3)
        {
            Step3Badge.Text = Loc.T("wifi_badge_next");
            Step3Badge.Foreground = tealBrush;
        }
        else
        {
            Step3Badge.Text = Loc.T("wifi_badge_disconnected");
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
            Step2HintText.Text = Loc.T("wifi_step2_hint_default");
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
        if (_wifi.IsConnecting || _wifiConnectBusy) return;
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

        if (enableLv && !FfmpegLocator.IsAvailable())
            ShowFfmpegMissingBanner();
        else if (FfmpegMissingBanner != null)
            FfmpegMissingBanner.IsOpen = false;

        _wifiConnectBusy = true;
        BtnWifiConnect.IsEnabled = false;
        BtnWifiConnect.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new ProgressRing { IsActive = true, Width = 13, Height = 13 },
                new TextBlock { Text = Loc.T("wifi_btn_connecting"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center },
            },
        };
        WifiStatusText.Text = $"状态：正在连接 {ip} (TCP/7001 + UDP/9004)…";
        SetStatus("正在连接 Pocket Wi-Fi，请稍候…", true);
        if (!_connected)
            CanvasView.SetLoading(true, "正在连接 Pocket…", "正在握手并启动实时图传，通常需要 3–5 秒");
        WifiLogBox.Text = "";
        _wifiLogDirty = true;
        UpdateConnectionStepHighlights();

        bool ok = false;
        try
        {
            ok = await _wifi.ConnectAsync(ip, pin, enableLv);
            FlushWifiLogs();
        }
        finally
        {
            _wifiConnectBusy = false;
            BtnWifiConnect.Content = Loc.T("wifi_btn_connect");
            if (!_connected) CanvasView.SetLoading(false);
            UpdateConnectionStepHighlights();
        }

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
        BtnWifiDisconnect.Content = Loc.T("wifi_btn_disconnecting");
        Task.Run(() =>
        {
            _wifi.Disconnect();
            DispatcherQueue.TryEnqueue(FlushWifiLogs);
        });
    }

    private void OnWifiConnectionChanged(bool connected)
    {
        WifiCamConnBadge.Text = Loc.T(connected ? "wifi_badge_connected" : "wifi_badge_disconnected");
        WifiCamConnBadge.Foreground = new SolidColorBrush(connected
            ? Color.FromArgb(255, 44, 230, 192)
            : Color.FromArgb(255, 160, 170, 190));

        BtnWifiDisconnect.Content = Loc.T("wifi_btn_disconnect");
        if (connected)
        {
            // Release BLE GATT keepalive/link once Wi-Fi control plane is established
            _ble.StopKeepaliveAndLink();
            if (!_connected) CanvasView.SetLoading(false);
            _bleApJoined = true;
            _wifiBannerDismissed = false;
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
                Interlocked.Exchange(ref _lastWifiFrameSeq, -1);
                _suppressWifiUiEvents = true;
                ChkWifiUseVideo.IsOn = ChkWifiLiveView.IsOn;
                _suppressWifiUiEvents = false;
                _useWifiVideo = ChkWifiUseVideo.IsOn;
            }
            CanvasView.TapFocusMode = true;
            ChkWifiBoxActiveTrack.IsChecked = true;
            UpdateWifiStatusPill(true);
            SetStatus("Pocket Wi-Fi 已连接（已自动禁用 USB 专属功能，仅保留通用与 Wi-Fi 功能）", true);
        }
        else
        {
            _useWifiVideo = false;
            _wifiBannerDismissed = false;
            _wifiShowcaseActive = false;
            _wifiFocusModeCache = null;
            _wifiColorCache = null;
            _wifiCodecCache = null;
            _wifiAwbActive = false;
            _wifiAudioMode = "";
            _lastIsoMaxReadback = null;
            _lastAudioReadback = null;
            _lastShowcaseReadback = null;
            _lastShootingModeCode = -2;
            _lastGimbalCmdTs = 0;
            _lastWifiZoomCmdTs = 0;
            _lastWifiCountdownCmdTs = 0;
            _wifiCountdownPending = 0;
            _wifiZoomTarget = 1.0;
            _suppressWifiUiEvents = true;
            SlWifiZoom.Maximum = 40;
            SlWifiZoom.Value = 10;
            WifiZoomLabel.Text = "1.0×";
            _suppressWifiUiEvents = false;
            _lastVideoCapCount = -1;
            _lastCapModeKey = "";
            _suppressWifiUiEvents = true;
            ChkWifiUseVideo.IsOn = false;
            _suppressWifiUiEvents = false;
            CanvasView.TapFocusMode = false;
            ChkWifiBoxActiveTrack.IsChecked = false;
            BtnWifiGimbalLock.IsChecked = false;
            BtnWifiGimbalFollow.IsChecked = false;
            _lastProReadback = null;
            _suppressWifiUiEvents = true;
            ChkWifiPro.IsOn = false;
            _suppressWifiUiEvents = false;
            SyncProToggleHighlights();
            UpdateWifiStatusPill(false);
            if (!_connected && ChkWifiLiveView.IsOn) CanvasView.ClearFrame();
            WifiSlowMoRow.Visibility = Visibility.Collapsed;
            WifiPhotoPanel.Visibility = Visibility.Collapsed;
            WifiTimelapsePanel.Visibility = Visibility.Collapsed;
            WifiHyperlapsePanel.Visibility = Visibility.Collapsed;
            WifiMotionlapsePanel.Visibility = Visibility.Collapsed;
            WifiPanoPanel.Visibility = Visibility.Collapsed;
            AlbumOpenOverlay.Visibility = Visibility.Collapsed;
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
        bool albumOpen = _albumWin != null && wifi;
        if (AlbumOpenOverlay != null)
            AlbumOpenOverlay.Visibility = albumOpen ? Visibility.Visible : Visibility.Collapsed;
        SetControlsEnabled(!albumOpen, PillRecenter, PillFlip, PillBoxTrack, PillTimer);
        BtnSnapshot.IsHitTestVisible = !albumOpen;
        BtnSnapshot.Opacity = albumOpen ? 0.45 : 1.0;
        BtnRecord.IsHitTestVisible = !albumOpen;
        BtnRecord.Opacity = albumOpen ? 0.45 : 1.0;

        if (wifi && _coopMode)
        {
            _coopMode = false;
            BtnCoopToggle.IsChecked = false;
            CoopBanner.IsOpen = false;
        }

        bool dual = wifi && usb;
        if (dual != _lastDualConnState)
        {
            _lastDualConnState = dual;
            _wifiBannerDismissed = false;
        }
        WifiModeBanner.Severity = dual ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
        WifiModeBanner.Title = Loc.T(dual ? "wifi_dual_banner_title" : "wifi_banner_title");
        WifiModeBanner.Message = Loc.T(dual ? "wifi_dual_banner_msg" : "wifi_banner_msg");
        WifiModeBanner.IsOpen = wifi && !_wifiBannerDismissed;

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

        // TabGimbal: Wi-Fi DUML gimbal mode & digital zoom card
        double maxZoom = _lastWifiTelemetry.MaxZoomFactor;
        SetControlsEnabled(wifi, BtnWifiGimbalLock, BtnWifiGimbalFollow,
            SlWifiZoom, BtnWifiZoomOut, BtnWifiZoom1x, BtnWifiZoomIn);
        BtnWifiZoom2x.IsEnabled = wifi && maxZoom >= 1.95;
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
            WifiVideoResCombo, WifiVideoFpsCombo, BtnWifiSlowMo4x, BtnWifiSlowMo8x,
            BtnPhoto169, BtnPhoto11, BtnPhotoJpeg, BtnPhotoRaw, BtnPano180, BtnPano33,
            BtnMotLR, BtnMotRL, BtnMotCustom, BtnWifiOpenAlbum);
        WifiModeCard.Opacity = wifi ? 1.0 : 0.6;

        // TabWifi: Pro mode toggle always accessible when connected
        ChkWifiPro.IsEnabled = wifi;

        // TabWifi: advanced camera/audio/focus/codec controls require Pro mode enabled (matches Pocket)
        bool proOn = wifi && ChkWifiPro.IsOn;
        bool isStandardVideo = _lastWifiTelemetry.ShootingModeCode is 0x01 or null;
        SetControlsEnabled(proOn,
            BtnWifiExpAuto, BtnWifiExpManual,
            WifiIsoCombo, WifiIsoMaxCombo, WifiShutterCombo, WifiEvCombo,
            WifiWbCombo, BtnWifiAwb, BtnWifiColorNormal, BtnWifiColorHlg, BtnWifiColorDlog,
            BtnWifiAfS, BtnWifiAfC, BtnWifiH264, BtnWifiHevc,
            BtnWifiAudioMono, BtnWifiAudioStereo);
        // Product Showcase only works in standard Video mode (0x01) on Pocket 3 (other modes return pl=DF)
        bool showcaseEnabled = proOn && isStandardVideo;
        BtnWifiShowcase.IsEnabled = showcaseEnabled;
        ToolTipService.SetToolTip(BtnWifiShowcase, isStandardVideo
            ? null
            : Loc.T("wifi_showcase_tip"));
        if (!isStandardVideo && _wifiShowcaseActive)
        {
            _wifiShowcaseActive = false;
            SyncProToggleHighlights();
        }
        WifiProPanel.Opacity = proOn ? 1.0 : 0.45;
        if (!wifi)
        {
            WifiProHintText.Text = "";
            WifiProHintText.Visibility = Visibility.Collapsed;
        }
        else
        {
            WifiProHintText.Visibility = Visibility.Visible;
            WifiProHintText.Text = Loc.T(proOn ? "wifi_pro_hint_on" : "wifi_pro_hint_off");
        }

        // TabWifi: native ActiveTrack card
        SetControlsEnabled(wifi,
            ChkWifiBoxActiveTrack, WifiTrackModeCombo, BtnWifiBoxSelect, BtnWifiStopTrack);
        WifiTrackCard.Opacity = wifi ? 1.0 : 0.6;
        SyncTimerButton(_settings.Recording.SnapshotTimerSec);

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

        bool modeChanged = false;
        int modeInt = t.ShootingModeCode.HasValue ? t.ShootingModeCode.Value : -1;
        if (modeInt != _lastShootingModeCode)
        {
            _lastShootingModeCode = modeInt;
            modeChanged = true;
        }

        if (t.ProModeEnabled.HasValue && t.ProModeEnabled != _lastProReadback)
        {
            _lastProReadback = t.ProModeEnabled;
            _suppressWifiUiEvents = true;
            ChkWifiPro.IsOn = t.ProModeEnabled.Value;
            _suppressWifiUiEvents = false;
            modeChanged = true;
        }
        if (modeChanged) UpdateProtocolControlStates();

        if (t.IsoMaxCode.HasValue && t.IsoMaxCode != _lastIsoMaxReadback)
            _lastIsoMaxReadback = t.IsoMaxCode;
        if (!string.IsNullOrEmpty(t.AudioChannelMode) && t.AudioChannelMode != _lastAudioReadback)
        {
            _lastAudioReadback = t.AudioChannelMode;
            _wifiAudioMode = t.AudioChannelMode;
        }
        if (t.ProductShowcaseEnabled.HasValue && t.ProductShowcaseEnabled != _lastShowcaseReadback)
        {
            _lastShowcaseReadback = t.ProductShowcaseEnabled;
            _wifiShowcaseActive = t.ProductShowcaseEnabled.Value && t.ShootingModeCode is 0x01 or null;
        }

        if (t.ExposureMode is "AUTO" or "MANUAL")
        {
            BtnWifiExpAuto.IsChecked = t.ExposureMode == "AUTO";
            BtnWifiExpManual.IsChecked = t.ExposureMode == "MANUAL";
        }
        if (!string.IsNullOrEmpty(t.ColorProfile)) _wifiColorCache = t.ColorProfile;
        if (!string.IsNullOrEmpty(t.VideoCompression)) _wifiCodecCache = t.VideoCompression;
        if (!string.IsNullOrEmpty(t.FocusMode)) _wifiFocusModeCache = t.FocusMode;

        // Two-way sync for EV / ISO / ISO Max / White Balance without echoing writes back to Pocket
        _suppressWifiUiEvents = true;
        try
        {
            if (t.EvThirdStops.HasValue)
                SelectComboByTagInt(WifiEvCombo, t.EvThirdStops.Value);

            if (t.ExposureMode == "AUTO")
            {
                if (WifiIsoCombo.SelectedIndex != 0) WifiIsoCombo.SelectedIndex = 0;
            }
            else if (t.ExposureMode == "MANUAL" && t.EffectiveIso.HasValue)
            {
                SelectClosestIsoCombo(WifiIsoCombo, t.EffectiveIso.Value);
            }

            if (t.IsoMaxCode.HasValue)
                SelectComboByTagByte(WifiIsoMaxCombo, t.IsoMaxCode.Value);

            if (t.EffectiveShutterOptionIndex is int sIdx && sIdx >= 0 && sIdx < WifiShutterCombo.Items.Count)
            {
                if (WifiShutterCombo.SelectedIndex != sIdx)
                    WifiShutterCombo.SelectedIndex = sIdx;
            }

            if (t.WhiteBalance == "AWB")
            {
                _wifiAwbActive = true;
            }
            else if (!string.IsNullOrEmpty(t.WhiteBalance) && t.WhiteBalance.EndsWith('K')
                     && int.TryParse(t.WhiteBalance[..^1], out int wbKelvin))
            {
                _wifiAwbActive = false;
                SelectComboByTagInt(WifiWbCombo, wbKelvin);
            }
        }
        finally
        {
            _suppressWifiUiEvents = false;
        }
        SyncProToggleHighlights();

        // Sync gimbal mode toggles from 04/05 payload[6] (give recent manual click 2s priority; 0x60 is transient follow)
        if (t.GimbalModeByte.HasValue && (Environment.TickCount64 - _lastGimbalCmdTs > 2000))
        {
            if (t.GimbalModeByte.Value == 0x00)
            {
                BtnWifiGimbalLock.IsChecked = true;
                BtnWifiGimbalFollow.IsChecked = false;
            }
            else if ((t.GimbalModeByte.Value & 0x40) != 0)
            {
                BtnWifiGimbalLock.IsChecked = false;
                BtnWifiGimbalFollow.IsChecked = true;
            }
        }

        // Sync digital zoom slider & upper bound from cam_lens_state
        double zMax = Math.Max(1.0, Math.Round(t.MaxZoomFactor, 1));
        int zMaxTick = Math.Max(10, (int)Math.Round(zMax * 10));
        _suppressWifiUiEvents = true;
        try
        {
            if (Math.Abs(SlWifiZoom.Maximum - zMaxTick) > 0.1)
            {
                SlWifiZoom.Maximum = zMaxTick;
                BtnWifiZoom2x.IsEnabled = t.Connected && zMax >= 1.95;
            }
            if (t.ZoomFactor.HasValue && (Environment.TickCount64 - _lastWifiZoomCmdTs > 1800))
            {
                _wifiZoomTarget = Math.Clamp(t.ZoomFactor.Value, 1.0, zMax);
                SlWifiZoom.Value = Math.Clamp(Math.Round(_wifiZoomTarget * 10), 10, zMaxTick);
                WifiZoomLabel.Text = $"{_wifiZoomTarget:F1}×";
            }
        }
        finally
        {
            _suppressWifiUiEvents = false;
        }

        // Refresh resolution x fps dropdowns when camcap_video_format arrives or shooting mode changes
        int capCount = t.SupportedVideoFormats?.Length ?? 0;
        string modeKey = $"{t.ShootingModeCode?.ToString("X2") ?? "--"}:{capCount}";
        if (modeKey != _lastCapModeKey || capCount != _lastVideoCapCount)
        {
            _lastCapModeKey = modeKey;
            _lastVideoCapCount = capCount;
            _suppressWifiUiEvents = true;
            PopulateWifiVideoResCombo(t.VideoResolutionCode, t.VideoFrameRateCode);
            _suppressWifiUiEvents = false;
            if (_toolbarShowingWifi) PopulateWifiToolbarFormats();
        }

        if (_toolbarShowingWifi) SyncWifiToolbarFormats(t);
        SyncDockCaptureVisuals();
        if (_wifi.IsConnected) SyncTimerButton(_settings.Recording.SnapshotTimerSec);

        string bat = t.BatteryPercent.HasValue
            ? $"{t.BatteryPercent}%{(t.BatteryCharging == true ? " 充电" : "")}"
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
            $"Wi-Fi 状态：{health}\n" +
            $"心跳:{hb} · 滞后:{t.TxLagSlots}槽 · 电量:{bat} · SD:{sd}\n" +
            $"状态:{rec} ({Pocket3WifiCommands.ShootingModeName(t.ShootingModeCode)}) · 图传:{vidInfo}\n" +
            $"云台:{gim}";

        foreach (var mb in _wifiModeButtons)
        {
            if (mb.Tag is string hex && TryParseHexByte(hex, out byte code))
                mb.IsChecked = t.ShootingModeCode.HasValue && t.ShootingModeCode.Value == code;
        }

        // Dynamic mode-specific settings panel inside Shooting Mode card
        bool isVideoMode = t.ShootingModeCode is 0x01 or 0x00 or 0x28 or null;
        bool isSlowMo = t.ShootingModeCode == 0x00;
        WifiVideoSpecRow.Visibility = isVideoMode ? Visibility.Visible : Visibility.Collapsed;
        WifiSlowMoRow.Visibility = (t.Connected && isSlowMo) ? Visibility.Visible : Visibility.Collapsed;
        WifiPhotoPanel.Visibility = (t.Connected && t.ShootingModeCode == 0x05) ? Visibility.Visible : Visibility.Collapsed;
        WifiTimelapsePanel.Visibility = (t.Connected && t.ShootingModeCode == 0x02) ? Visibility.Visible : Visibility.Collapsed;
        WifiHyperlapsePanel.Visibility = (t.Connected && t.ShootingModeCode == 0x0A) ? Visibility.Visible : Visibility.Collapsed;
        WifiMotionlapsePanel.Visibility = (t.Connected && t.ShootingModeCode == 0x18) ? Visibility.Visible : Visibility.Collapsed;
        WifiPanoPanel.Visibility = (t.Connected && t.ShootingModeCode == 0x0C) ? Visibility.Visible : Visibility.Collapsed;

        switch (t.ShootingModeCode)
        {
            case 0x00: // Slow Motion
                WifiModeParamLabel.Text = Loc.T("wifi_param_slowmo");
                BtnWifiSlowMo4x.IsChecked = t.VideoFrameRateCode == 0x07;
                BtnWifiSlowMo8x.IsChecked = t.VideoFrameRateCode == 0x08;
                break;
            case 0x05: // Photo
                WifiModeParamLabel.Text = Loc.T("wifi_param_photo");
                BtnPhoto169.IsChecked = t.PhotoFrame == "16:9";
                BtnPhoto11.IsChecked = t.PhotoFrame == "1:1";
                BtnPhotoJpeg.IsChecked = t.PhotoFormat == "JPEG";
                BtnPhotoRaw.IsChecked = t.PhotoFormat == "JPEG+RAW";
                TxtPhotoMeta.Text = $"倒计 {(t.PhotoCountdownSec.HasValue ? $"{t.PhotoCountdownSec}s" : "--")} · 余 {(t.PhotosRemaining.HasValue ? $"{t.PhotosRemaining} 张" : "--")}";
                break;
            case 0x02: // Timelapse
                WifiModeParamLabel.Text = Loc.T("wifi_param_timelapse");
                SetChipActive(ChipLapseVid, t.TimelapseOutput == "视频");
                SetChipActive(ChipLapseJpeg, t.TimelapseOutput == "JPEG+视频");
                SetChipActive(ChipLapseRaw, t.TimelapseOutput == "RAW+视频");
                string iv = t.TimelapseIntervalTenths.HasValue ? $"{t.TimelapseIntervalTenths.Value / 10.0:F1}s" : "--";
                string dur = t.TimelapseDurationSec.HasValue ? (t.TimelapseDurationSec.Value == 0 ? "∞" : $"{t.TimelapseDurationSec.Value}s") : "--";
                TxtTimelapseMeta.Text = $"间隔 {iv} · 时长 {dur}（写入待抓包核对）";
                break;
            case 0x0A: // Hyperlapse
                WifiModeParamLabel.Text = Loc.T("wifi_param_hyperlapse");
                SetChipActive(ChipHypAuto, t.HyperlapseSpeed == 0);
                SetChipActive(ChipHyp2x, t.HyperlapseSpeed == 2);
                SetChipActive(ChipHyp5x, t.HyperlapseSpeed == 5);
                SetChipActive(ChipHyp10x, t.HyperlapseSpeed == 10);
                SetChipActive(ChipHyp15x, t.HyperlapseSpeed == 15);
                SetChipActive(ChipHyp30x, t.HyperlapseSpeed == 30);
                break;
            case 0x18: // Motionlapse
                WifiModeParamLabel.Text = Loc.T("wifi_param_motionlapse");
                BtnMotLR.IsChecked = t.MotionlapseDirection == "左→右";
                BtnMotRL.IsChecked = t.MotionlapseDirection == "右→左";
                BtnMotCustom.IsChecked = t.MotionlapseDirection == "自定义";
                TxtMotionlapseMeta.Text =
                    (t.MotionlapseWaypointCount.HasValue ? $"航点 {t.MotionlapseWaypointCount}/4" : "预设轨迹") +
                    (t.MotionlapsePreviewActive == true ? " · 预览中" : "");
                break;
            case 0x0C: // Panorama
                WifiModeParamLabel.Text = Loc.T("wifi_param_pano");
                BtnPano180.IsChecked = t.PanoramaType == "180°";
                BtnPano33.IsChecked = t.PanoramaType == "3×3";
                SetChipActive(ChipPanoJpeg, t.PanoramaFormat == "JPEG");
                SetChipActive(ChipPanoRaw, t.PanoramaFormat == "RAW");
                break;
            case 0x28:
                WifiModeParamLabel.Text = Loc.T("wifi_param_lowlight");
                break;
            default:
                WifiModeParamLabel.Text = Loc.T("wifi_param_video");
                break;
        }

        if (!_connected && t.Connected && t.HasGimbal)
        {
            string zTag = t.ZoomFactor.HasValue ? $"  Z:{t.ZoomFactor.Value:F2}×" : "";
            PoseReadout.Text = $"P:{t.PitchDeg:+0.0;-0.0;0.0}°  R:{t.RollDeg:+0.0;-0.0;0.0}°  Y:{t.YawContinuousDeg:+0.0;-0.0;0.0}°{zTag}";
        }

        FlushWifiLogs();
    }

    private void OnWifiCommandReplied(Pocket3WifiCommand cmd, byte[] payload)
    {
        if (payload.Length < 1 || payload[0] == 0x00) return;

        string reason = Pocket3WifiCommands.FormatDumlError(payload[0]);
        SetStatus(Loc.F("wifi_cmd_rejected", cmd.Label, reason), true);

        var t = _lastWifiTelemetry;
        _suppressWifiUiEvents = true;
        try
        {
            if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x4A)
            {
                _lastWifiCountdownCmdTs = 0;
                SyncTimerButton(_settings.Recording.SnapshotTimerSec);
            }
            else if (cmd.CmdSet == 0x04 && cmd.CmdId == 0x4C)
            {
                _lastGimbalCmdTs = 0;
                if (t.GimbalModeByte.HasValue)
                {
                    BtnWifiGimbalLock.IsChecked = t.GimbalModeByte.Value == 0x00;
                    BtnWifiGimbalFollow.IsChecked = (t.GimbalModeByte.Value & 0x40) != 0;
                }
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0xB8)
            {
                _lastWifiZoomCmdTs = 0;
                if (t.ZoomFactor.HasValue)
                {
                    _wifiZoomTarget = Math.Clamp(t.ZoomFactor.Value, 1.0, Math.Max(1.0, t.MaxZoomFactor));
                    SlWifiZoom.Value = Math.Clamp(Math.Round(_wifiZoomTarget * 10), SlWifiZoom.Minimum, SlWifiZoom.Maximum);
                    WifiZoomLabel.Text = $"{_wifiZoomTarget:F1}×";
                }
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x1E && t.ExposureMode is "AUTO" or "MANUAL")
            {
                BtnWifiExpAuto.IsChecked = t.ExposureMode == "AUTO";
                BtnWifiExpManual.IsChecked = t.ExposureMode == "MANUAL";
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x28 && t.EffectiveShutterOptionIndex is int sIdx && sIdx >= 0 && sIdx < WifiShutterCombo.Items.Count)
            {
                WifiShutterCombo.SelectedIndex = sIdx;
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x2A)
            {
                if (t.ExposureMode == "AUTO") WifiIsoCombo.SelectedIndex = 0;
                else if (t.EffectiveIso.HasValue) SelectClosestIsoCombo(WifiIsoCombo, t.EffectiveIso.Value);
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x2E && t.EvThirdStops.HasValue)
            {
                SelectComboByTagInt(WifiEvCombo, t.EvThirdStops.Value);
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x2C)
            {
                _wifiAwbActive = t.WhiteBalance == "AWB";
                if (!_wifiAwbActive && !string.IsNullOrEmpty(t.WhiteBalance) && t.WhiteBalance.EndsWith('K')
                    && int.TryParse(t.WhiteBalance[..^1], out int wbK))
                    SelectComboByTagInt(WifiWbCombo, wbK);
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x42)
            {
                _wifiColorCache = t.ColorProfile;
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x24)
            {
                _wifiFocusModeCache = t.FocusMode;
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0xAB)
            {
                _wifiCodecCache = t.VideoCompression;
            }
            else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x8E && cmd.Payload.Length >= 4 && cmd.Payload[0] == 0x01)
            {
                ushort pid = (ushort)(cmd.Payload[2] | (cmd.Payload[3] << 8));
                switch (pid)
                {
                    case 0x0000: // Pro mode
                        _lastProReadback = t.ProModeEnabled;
                        ChkWifiPro.IsOn = t.ProModeEnabled == true;
                        break;
                    case 0x000F: // ISO Max
                        if (t.IsoMaxCode.HasValue) SelectComboByTagByte(WifiIsoMaxCombo, t.IsoMaxCode.Value);
                        break;
                    case 0x0020: // Audio channel
                        _wifiAudioMode = _lastAudioReadback ?? "";
                        break;
                    case 0x003B: // Product showcase
                        _wifiShowcaseActive = _lastShowcaseReadback == true;
                        break;
                }
            }
        }
        finally
        {
            _suppressWifiUiEvents = false;
        }
        SyncProToggleHighlights();
        UpdateProtocolControlStates();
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
        Interlocked.Exchange(ref _lastWifiFrameSeq, -1);
        Interlocked.Exchange(ref _lastFrameSeq, -1);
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
        Interlocked.Exchange(ref _lastWifiFrameSeq, -1);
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
        SetStatus("已发送原始调试指令", true);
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
        foreach (var opt in GetAvailableVideoResolutions())
        {
            byte resCode = opt.Code;
            string resLbl = opt.Label;
            var item = new ToggleMenuFlyoutItem { Text = resLbl };
            item.Click += (_, _) =>
            {
                if (!_wifi.IsConnected) return;
                if (_wifiRecordingState) { SetStatus("录像中无法切换分辨率", true); return; }
                var validFps = GetAvailableVideoFps(resCode);
                byte fpsCode = _lastWifiTelemetry.VideoFrameRateCode ?? 0x03;
                if (validFps.Count > 0 && !validFps.Any(f => f.Code == fpsCode))
                    fpsCode = validFps.Last().Code;
                byte slowMo = _lastWifiTelemetry.ShootingModeCode == 0x00
                    ? (fpsCode == 0x08 ? (byte)0x08 : fpsCode == 0x07 ? (byte)0x04 : (byte)0x00)
                    : (byte)0x00;
                _wifi.QueueCommand(Pocket3WifiCommands.SetVideoFormat(resCode, fpsCode, slowMo, resLbl));
                SetStatus($"已切换机内分辨率：{resLbl}", true);
            };
            ResFlyout.Items.Add(item);
        }

        FpsFlyout.Items.Clear();
        byte activeRes = _lastWifiTelemetry.VideoResolutionCode ?? 0x0A;
        foreach (var opt in GetAvailableVideoFps(activeRes))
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
        _wifiAwbActive = false;
        SyncProToggleHighlights();
        _wifi.QueueCommand(Pocket3WifiCommands.WhiteBalanceKelvin(kelvin));
    }

    private void OnWifiAwbClick(object sender, RoutedEventArgs e)
    {
        _wifiAwbActive = true;
        SyncProToggleHighlights();
        _wifi.QueueCommand(Pocket3WifiCommands.WhiteBalanceAuto());
    }

    private void OnWifiColorClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton b || b.Tag is not string hex || !TryParseHexByte(hex, out byte code)) return;
        _wifiColorCache = b.Content?.ToString();
        SyncProToggleHighlights();
        _wifi.QueueCommand(Pocket3WifiCommands.ColorProfile(code, _wifiColorCache ?? hex));
    }

    private void OnWifiFocusModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton b || b.Tag is not string tag) return;
        if (tag == "showcase")
        {
            _wifiShowcaseActive = true;
            SyncProToggleHighlights();
            _wifi.QueueCommand(Pocket3WifiCommands.ProductShowcase(true));
        }
        else
        {
            bool afc = tag == "afc";
            _wifiShowcaseActive = false;
            _wifiFocusModeCache = afc ? "AF-C" : "AF-S";
            SyncProToggleHighlights();
            _wifi.QueueCommand(Pocket3WifiCommands.FocusMode(afc));
            _wifi.QueueCommand(Pocket3WifiCommands.ProductShowcase(false));
        }
    }

    private void OnWifiCodecClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton b || b.Tag is not string tag) return;
        bool hevc = tag == "hevc";
        _wifiCodecCache = hevc ? "HEVC" : "H.264";
        SyncProToggleHighlights();
        _wifi.QueueCommand(Pocket3WifiCommands.VideoCompression(hevc));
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

    private void OnWifiAudioClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton b || b.Tag is not string tag) return;
        _wifiAudioMode = tag;
        SyncProToggleHighlights();
        _wifi.QueueCommand(Pocket3WifiCommands.AudioChannel(tag == "stereo"));
    }

    private void OnWifiGimbalLockClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton b || b.Tag is not string tag) return;
        bool isLock = tag == "lock";
        _lastGimbalCmdTs = Environment.TickCount64;
        BtnWifiGimbalLock.IsChecked = isLock;
        BtnWifiGimbalFollow.IsChecked = !isLock;
        _wifi.QueueCommand(Pocket3WifiCommands.GimbalLock(isLock));
    }

    private void SendWifiZoomFactor(double factor, bool throttle = false)
    {
        if (!_wifi.IsConnected) return;
        double maxZ = _lastWifiTelemetry.MaxZoomFactor;
        double clamped = Math.Clamp(Math.Round(factor, 2), 1.0, maxZ);
        _wifiZoomTarget = clamped;
        _lastWifiZoomCmdTs = Environment.TickCount64;

        _suppressWifiUiEvents = true;
        SlWifiZoom.Value = Math.Clamp(Math.Round(clamped * 10), SlWifiZoom.Minimum, SlWifiZoom.Maximum);
        WifiZoomLabel.Text = $"{clamped:F1}×";
        _suppressWifiUiEvents = false;

        long now = Environment.TickCount64;
        if (throttle && now - _lastWifiZoomSendTs < 80) return;
        _lastWifiZoomSendTs = now;

        ushort minPos = _lastWifiTelemetry.ZoomMinPos is > 0 ? _lastWifiTelemetry.ZoomMinPos.Value : (ushort)217;
        ushort maxPos = _lastWifiTelemetry.ZoomMaxPos is > 0 ? _lastWifiTelemetry.ZoomMaxPos.Value : (ushort)Math.Round(minPos * maxZ);
        ushort pos = (ushort)Math.Clamp((int)Math.Round(minPos * clamped), minPos, maxPos);
        _wifi.QueueCommand(Pocket3WifiCommands.SetZoomAbsolute(pos, clamped));
    }

    private void StepWifiZoom(double delta) => SendWifiZoomFactor(_wifiZoomTarget + delta);

    private void OnWifiZoomSliderChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressWifiUiEvents || !_wifi.IsConnected) return;
        SendWifiZoomFactor(e.NewValue / 10.0, throttle: true);
    }

    private void OnWifiZoomStepClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            StepWifiZoom(d);
    }

    private void OnWifiZoomPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
            SendWifiZoomFactor(z);
    }

    private void OnWifiPhotoAspectClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected || sender is not ToggleButton tb || tb.Tag is not string tag) return;
        bool square = tag == "11";
        BtnPhoto169.IsChecked = !square;
        BtnPhoto11.IsChecked = square;
        _wifi.QueueCommand(Pocket3WifiCommands.SetPhotoAspect(square));
    }

    private void OnWifiPhotoFormatClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected || sender is not ToggleButton tb || tb.Tag is not string tag) return;
        bool raw = tag == "raw";
        BtnPhotoJpeg.IsChecked = !raw;
        BtnPhotoRaw.IsChecked = raw;
        _wifi.QueueCommand(Pocket3WifiCommands.SetPhotoFormat(raw));
    }

    private void OnWifiPanoTypeClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected || sender is not ToggleButton tb || tb.Tag is not string tag) return;
        bool grid = tag == "3x3";
        BtnPano180.IsChecked = !grid;
        BtnPano33.IsChecked = grid;
        _wifi.QueueCommand(Pocket3WifiCommands.SetPanoType(grid));
    }

    private void OnWifiMotionlapseDirClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected || sender is not ToggleButton tb || tb.Tag is not string hex || !TryParseHexByte(hex, out byte dir)) return;
        BtnMotLR.IsChecked = dir == 0x01;
        BtnMotRL.IsChecked = dir == 0x02;
        BtnMotCustom.IsChecked = dir == 0x00;
        _wifi.QueueCommand(Pocket3WifiCommands.SetMotionlapseDirection(dir));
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

    private void OnWifiSlowMoRatioClick(object sender, RoutedEventArgs e)
    {
        if (!_wifi.IsConnected || sender is not ToggleButton tb || tb.Tag is not string tag) return;
        if (_wifiRecordingState) { SetStatus("录像中无法切换慢动作倍率", true); return; }
        bool is8x = tag == "8x";
        byte resCode = is8x ? (byte)0x0A : (_lastWifiTelemetry.VideoResolutionCode ?? (byte)0x0A);
        byte fpsCode = is8x ? (byte)0x08 : (byte)0x07;
        byte slowMo = is8x ? (byte)0x08 : (byte)0x04;
        BtnWifiSlowMo4x.IsChecked = !is8x;
        BtnWifiSlowMo8x.IsChecked = is8x;
        string lbl = $"{Pocket3WifiCommands.VideoResolutionName(resCode)} {Pocket3WifiCommands.VideoFrameRateName(fpsCode)} {(is8x ? "8×" : "4×")}";
        _wifi.QueueCommand(Pocket3WifiCommands.SetVideoFormat(resCode, fpsCode, slowMo, lbl));
        SetStatus($"已切换慢动作倍率：{(is8x ? "8× (1080p 240fps)" : "4× (120fps)")}", true);
    }

    private void ApplySelectedWifiVideoFormat()
    {
        if (!_wifi.IsConnected) return;
        if (_wifiRecordingState) { SetStatus("录像中无法切换视频规格", true); return; }
        if (WifiVideoResCombo.SelectedItem is not ComboBoxItem ri || ri.Tag is not byte resCode) return;
        if (WifiVideoFpsCombo.SelectedItem is not ComboBoxItem fi || fi.Tag is not byte fpsCode) return;
        byte slowMo = _lastWifiTelemetry.ShootingModeCode == 0x00
            ? (fpsCode == 0x08 ? (byte)0x08 : fpsCode == 0x07 ? (byte)0x04 : (byte)0x00)
            : (byte)0x00;
        string lbl = $"{ri.Content} {fi.Content}{(slowMo > 0 ? $" {slowMo}×" : "")}";
        _wifi.QueueCommand(Pocket3WifiCommands.SetVideoFormat(resCode, fpsCode, slowMo, lbl));
        SetStatus("已切换视频规格", true);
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
        ClearAllMotionInputs();
        string dlDir = Path.Combine(_settings.Recording.RecordDir, "Pocket3_Album");
        _albumWin = new OsmoMimo.WinUI.Windows.Pocket3AlbumWindow(_wifi, dlDir);
        UpdateProtocolControlStates();
        _albumWin.AlbumClosed += () => DispatcherQueue.TryEnqueue(() =>
        {
            _albumWin = null;
            Interlocked.Exchange(ref _lastWifiFrameSeq, -1);
            UpdateProtocolControlStates();
            if (_wifi.IsConnected)
                _wifi.ExitAlbumAndResumeLiveView();
        });
        _albumWin.Activate();
    }

    private void OnFocusAlbumClick(object sender, RoutedEventArgs e) => _albumWin?.Activate();

    private void OnCloseAlbumClick(object sender, RoutedEventArgs e) => _albumWin?.Close();

    private byte GetSelectedWifiTrackTargetType() =>
        WifiTrackModeCombo.SelectedItem is ComboBoxItem ci && ci.Tag is byte m ? m : (byte)0x00;

    private void OnWifiStopTrackClick(object sender, RoutedEventArgs e)
    {
        _wifi.QueueCommand(Pocket3WifiCommands.ActiveTrackStop());
        Task.Delay(200).ContinueWith(_ => _wifi.QueueCommand(Pocket3WifiCommands.ActiveTrackPoll()));
    }

    private void OnCanvasTapFocus(double nx, double ny)
    {
        if (!_wifi.IsConnected) return;
        _wifi.QueueCommand(Pocket3WifiCommands.FocusAreaProbe(nx, ny));
        SetStatus("已发送点选对焦", true);
    }
}
