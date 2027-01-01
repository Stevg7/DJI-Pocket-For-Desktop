using System.Net.NetworkInformation;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;
using Windows.Networking.Connectivity;
using Windows.Security.Credentials;

namespace OsmoMimo.Core.Hardware.Wifi;

public sealed record WirelessAdapterStatus(
    bool HasWifi,
    bool? WifiOn,
    bool HasBluetooth,
    bool? BluetoothOn,
    string? ConnectedSsid);

/// <summary>
/// Windows native BLE onboarding for DJI Osmo Pocket 3:
/// scan (service FFF0 / local name) -> GATT FFF4/FFF5 -> pair-arm [01 00] -> 00/2B [04 00]
/// -> 07/45 SetPairingPIN -> answer 00/81 & 07/46 requests -> 53/10 AP wake -> 07/07 SSID & 07/0E password.
/// Never logs or persists plaintext Wi-Fi passwords.
/// </summary>
public sealed class Pocket3BleService : IDisposable
{
    private static readonly Guid ServiceFff0 = Guid.Parse("0000fff0-0000-1000-8000-00805f9b34fb");
    private static readonly Guid CharFff4 = Guid.Parse("0000fff4-0000-1000-8000-00805f9b34fb");
    private static readonly Guid CharFff5 = Guid.Parse("0000fff5-0000-1000-8000-00805f9b34fb");

    public event Action<string>? StatusChanged;
    public event Action<string>? LogAdded;
    public event Action<string, string>? CredentialsReceived; // (ssid, password) in memory only

    private BluetoothLEAdvertisementWatcher? _watcher;
    private BluetoothLEDevice? _device;
    private GattDeviceService? _service;
    private GattCharacteristic? _fff4;
    private GattCharacteristic? _fff5;
    private Timer? _keepaliveTimer;
    private CancellationTokenSource? _cts;
    private TaskCompletionSource<bool>? _credsTcs;

    private readonly object _stateLock = new();
    private bool _connectingDevice;
    private bool _pairedFlowStarted;
    private int _lastPairStatus = -99;
    private string _ssid = "";
    private string _password = "";
    private string _pin = "osmo";

    public string LastSsid => _ssid;
    public bool HasCredentials => !string.IsNullOrEmpty(_ssid) && !string.IsNullOrEmpty(_password);
    public string? GetPasswordInMemory() => string.IsNullOrEmpty(_password) ? null : _password;

    /// <summary>
    /// Passive wireless hardware check (no WiFiAdapter.RequestAccessAsync prompt).
    /// Reports Wi-Fi / Bluetooth presence, radio power state, and currently connected WLAN SSID when accessible.
    /// </summary>
    public static async Task<WirelessAdapterStatus> CheckWirelessAdaptersAsync()
    {
        bool hasWifiNic = false;
        bool wifiNicUp = false;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    hasWifiNic = true;
                    if (nic.OperationalStatus == OperationalStatus.Up)
                        wifiNicUp = true;
                }
            }
        }
        catch { }

        bool hasWifiRadio = false;
        bool? wifiOn = null;
        bool hasBtRadio = false;
        bool? btOn = null;
        try
        {
            var radios = await Radio.GetRadiosAsync();
            foreach (var r in radios)
            {
                if (r.Kind == RadioKind.WiFi)
                {
                    hasWifiRadio = true;
                    if (r.State == RadioState.On) wifiOn = true;
                    else wifiOn ??= false;
                }
                else if (r.Kind == RadioKind.Bluetooth)
                {
                    hasBtRadio = true;
                    if (r.State == RadioState.On) btOn = true;
                    else btOn ??= false;
                }
            }
        }
        catch { }

        bool hasBt = hasBtRadio;
        if (!hasBt)
        {
            try
            {
                var adapter = await BluetoothAdapter.GetDefaultAsync();
                if (adapter != null) hasBt = true;
            }
            catch { }
        }

        bool hasWifi = hasWifiNic || hasWifiRadio;
        if (hasWifi && wifiOn == null && wifiNicUp)
            wifiOn = true;

        string? connectedSsid = null;
        if (hasWifi)
        {
            try
            {
                foreach (var profile in Windows.Networking.Connectivity.NetworkInformation.GetConnectionProfiles())
                {
                    if (!profile.IsWlanConnectionProfile) continue;
                    if (profile.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.None) continue;
                    string? ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid();
                    if (string.IsNullOrEmpty(ssid)) continue;
                    connectedSsid = ssid;
                    if (ssid.StartsWith("OsmoPocket", StringComparison.OrdinalIgnoreCase))
                        break;
                }
            }
            catch { }
        }

        return new WirelessAdapterStatus(hasWifi, wifiOn, hasBt, btOn, connectedSsid);
    }

    public async Task WakeHotspotAndFetchCredentialsAsync(string pin = "osmo")
    {
        Stop();
        _pin = string.IsNullOrWhiteSpace(pin) ? "osmo" : pin.Trim();
        _ssid = "";
        _password = "";
        _pairedFlowStarted = false;
        _connectingDevice = false;
        _lastPairStatus = -99;
        _cts = new CancellationTokenSource();
        _credsTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = _cts.Token;
        var credsTcs = _credsTcs;

        EmitStatus("正在通过蓝牙扫描 Osmo Pocket…");
        EmitLog("BLE: 开始扫描 Pocket (无需 manufacturerData)");

        try
        {
            _watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active,
            };
            _watcher.Received += OnAdvertisementReceived;
            _watcher.Start();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(15000);
            var completed = await Task.WhenAny(credsTcs.Task, Task.Delay(Timeout.Infinite, timeoutCts.Token));
            if (completed == credsTcs.Task)
            {
                // Credentials arrived; return immediately so UI button unlocks.
                return;
            }
            if (!_connectingDevice && _device == null)
            {
                EmitStatus("15 秒内未扫描到 Pocket 蓝牙（确认相机已开机且靠近电脑蓝牙）");
                EmitLog("BLE: 扫描超时，未发现 Pocket");
                Stop();
            }
            else if (!HasCredentials)
            {
                EmitStatus("蓝牙配对或获取热点凭据超时，请确认已在机身点击「允许」后重试");
                EmitLog("BLE: 获取热点凭据超时");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            EmitStatus($"蓝牙扫描失败: {ex.Message}");
            EmitLog($"BLE: 异常 {ex.Message}");
            Stop();
        }
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        string name = args.Advertisement.LocalName ?? "";
        string norm = name.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        bool matchName = norm.Contains("pocket3", StringComparison.Ordinal) || norm.Contains("osmopocket", StringComparison.Ordinal);
        bool matchMfg = false;
        foreach (var sec in args.Advertisement.ManufacturerData)
        {
            // DJI company ID 0x08AA (little-endian AA 08), Pocket 3 model id 0x0020 in first 2 payload bytes
            if (sec.CompanyId == 0x08AA)
            {
                var bytes = sec.Data.ToArray();
                if (bytes.Length >= 2 && bytes[0] == 0x20 && bytes[1] == 0x00)
                    matchMfg = true;
            }
        }
        if (!matchName && !matchMfg) return;

        lock (_stateLock)
        {
            if (_connectingDevice) return;
            _connectingDevice = true;
        }

        try { sender.Stop(); } catch { }
        EmitLog($"BLE: 发现 Pocket addr=0x{args.BluetoothAddress:X12} rssi={args.RawSignalStrengthInDBm} name='{name}'");
        EmitStatus($"发现 {(string.IsNullOrEmpty(name) ? "Pocket" : name)}，正在建立 GATT…");
        _ = ConnectAndPairAsync(args.BluetoothAddress, _cts?.Token ?? CancellationToken.None);
    }

    private async Task ConnectAndPairAsync(ulong bluetoothAddress, CancellationToken ct)
    {
        try
        {
            _device = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress);
            if (_device == null)
            {
                EmitStatus("无法打开 Pocket 蓝牙连接");
                return;
            }
            _device.ConnectionStatusChanged += (_, _) =>
            {
                if (_device?.ConnectionStatus == BluetoothConnectionStatus.Disconnected && !HasCredentials)
                    EmitLog("BLE: 蓝牙连接已断开");
            };

            var svcRes = await _device.GetGattServicesForUuidAsync(ServiceFff0, BluetoothCacheMode.Uncached);
            if (svcRes.Status != GattCommunicationStatus.Success || svcRes.Services.Count == 0)
            {
                EmitStatus($"未找到 DJI BLE 服务 FFF0 ({svcRes.Status})");
                return;
            }
            _service = svcRes.Services[0];

            var chRes = await _service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
            if (chRes.Status != GattCommunicationStatus.Success)
            {
                EmitStatus($"枚举 BLE 特征失败 ({chRes.Status})");
                return;
            }
            _fff4 = chRes.Characteristics.FirstOrDefault(c => c.Uuid == CharFff4);
            _fff5 = chRes.Characteristics.FirstOrDefault(c => c.Uuid == CharFff5);
            if (_fff4 == null || _fff5 == null)
            {
                EmitStatus("缺少 FFF4/FFF5 特征");
                return;
            }

            // Subscribe FFF4 (required: all inbound DUML notifications) and FFF5 (best-effort)
            _fff4.ValueChanged += OnCharacteristicValueChanged;
            await _fff4.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
            if (_fff5.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
            {
                _fff5.ValueChanged += OnCharacteristicValueChanged;
                try { await _fff5.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify); } catch { }
            }

            // Pair-arm FFF4 <- 01 00
            var armBuf = new byte[] { 0x01, 0x00 }.AsBuffer();
            var armOpt = _fff4.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Write)
                ? GattWriteOption.WriteWithResponse
                : GattWriteOption.WriteWithoutResponse;
            await _fff4.WriteValueAsync(armBuf, armOpt);
            EmitLog("BLE: 已订阅 FFF4/FFF5 并发送 pair-arm [01 00]");

            // 1. 00/2B [04 00] session wake (target 0xF002)
            EmitStatus("正在唤醒 Pocket 蓝牙会话并请求配对…");
            var wakeFrame = DumlCodec.Encode(0xF002, 0x802B, 0x40, 0x00, 0x2B, new byte[] { 0x04, 0x00 });
            await WriteFff5Async(wakeFrame);
            EmitLog("BLE: 已发送 00/2B [04 00] session wake");

            await Task.Delay(120, ct);
            // 2. 07/45 SetPairingPIN
            var pairFrame = DjiPayloads.BuildSetPairingPinFrame(_pin);
            await WriteFff5Async(pairFrame);
            EmitLog($"BLE: 已发送 07/45 SetPairingPIN (pinLen={_pin.Length})");

            // Retry if no pairing reply (WriteWithoutResponse can occasionally drop)
            foreach (int delayMs in new[] { 2500, 2500 })
            {
                await Task.Delay(delayMs, ct);
                if (!_pairedFlowStarted && _lastPairStatus == -99 && _fff5 != null)
                {
                    await WriteFff5Async(DjiPayloads.BuildSetPairingPinFrame(_pin));
                    EmitLog("BLE: 未收到配对回复，重试 07/45 SetPairingPIN");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            EmitStatus($"BLE 配对流程异常: {ex.Message}");
            EmitLog($"BLE: 异常 {ex.Message}");
        }
    }

    private async Task WriteFff5Async(byte[] frame)
    {
        if (_fff5 == null) return;
        try
        {
            await _fff5.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse);
        }
        catch (Exception ex)
        {
            EmitLog($"BLE: fff5 写入失败 {ex.Message}");
        }
    }

    private void OnCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        byte[] raw;
        try { raw = args.CharacteristicValue.ToArray(); } catch { return; }
        foreach (var f in DumlCodec.Scan(raw))
        {
            // Device requests (flags == 0x40) MUST be mirrored back or device drops the link.
            if (f.Flags == 0x40)
            {
                ushort respTarget = (ushort)(((f.Route & 0xFF) << 8) | ((f.Route >> 8) & 0xFF));
                byte[] respPayload = (f.CommandSet == 0x00 && f.CommandId == 0x81)
                    ? DjiPayloads.AppDeviceInfo
                    : f.Payload;
                var resp = DumlCodec.Encode(respTarget, f.Id, 0xC0, f.CommandSet, f.CommandId, respPayload);
                _ = WriteFff5Async(resp);
                EmitLog($"BLE: 应答请求 {f.CommandSet:X2}/{f.CommandId:X2}");
                if (f.CommandSet == 0x07 && f.CommandId == 0x46)
                {
                    EmitLog("BLE: 机身已批准配对 (07/46)");
                    StartPostPairFlow();
                }
                continue;
            }

            if (f.CommandSet == 0x07)
            {
                switch (f.CommandId)
                {
                    case 0x45:
                        int status = f.Payload.Length >= 2 ? f.Payload[1] : -1;
                        _lastPairStatus = status;
                        if (status == 0x01)
                        {
                            EmitLog("BLE: 已配对 (07/45 status=0x01)");
                            StartPostPairFlow();
                        }
                        else if (status == 0x02)
                        {
                            EmitStatus("请在 Pocket 屏幕上点击「允许/同意」完成蓝牙配对！");
                            EmitLog("BLE: 等待机身屏幕确认配对 (07/45 status=0x02)");
                        }
                        else
                        {
                            EmitLog($"BLE: 07/45 status=0x{status:X2} pl={Convert.ToHexString(f.Payload)}");
                        }
                        break;
                    case 0x46:
                        EmitLog("BLE: 配对已批准 (07/46)");
                        StartPostPairFlow();
                        break;
                    case 0x07:
                        if (TryParseStatusPackString(f.Payload, out var ssid) && !string.IsNullOrWhiteSpace(ssid))
                        {
                            _ssid = ssid;
                            EmitLog($"BLE: 获取到热点 SSID: \"{ssid}\"");
                            CheckCredentialsComplete();
                        }
                        break;
                    case 0x0E:
                        if (TryParseStatusPackString(f.Payload, out var pwd) && !string.IsNullOrEmpty(pwd))
                        {
                            _password = pwd;
                            EmitLog($"BLE: 获取到热点密码 (长度 {pwd.Length}，不记录明文)");
                            CheckCredentialsComplete();
                        }
                        else
                        {
                            EmitLog("BLE: 07/0E 未返回密码");
                        }
                        break;
                    default:
                        EmitLog($"BLE: 07/{f.CommandId:X2} pl={Convert.ToHexString(f.Payload)}");
                        break;
                }
            }
            else if (f.CommandSet == 0x53 && f.CommandId == 0x10)
            {
                EmitLog($"BLE: 53/10 热点唤醒回复 {Convert.ToHexString(f.Payload)}");
            }
        }
    }

    private void StartPostPairFlow()
    {
        lock (_stateLock)
        {
            if (_pairedFlowStarted) return;
            _pairedFlowStarted = true;
        }
        EmitStatus("蓝牙已配对，正在唤醒 Pocket Wi-Fi 热点并获取密码…");

        var keepalive = DumlCodec.Encode(0xF002, 0x802B, 0x40, 0x00, 0x2B, new byte[] { 0x01, 0x01 });
        _keepaliveTimer = new Timer(_ => _ = WriteFff5Async(keepalive), null, 1000, 1000);

        var ct = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(100, ct);
                await WriteFff5Async(DumlCodec.Encode(0x1C02, 0x8053, 0x40, 0x53, 0x10, new byte[4]));
                EmitLog("BLE: 已发送 53/10 唤醒 Wi-Fi 热点");

                await Task.Delay(800, ct);
                await WriteFff5Async(DumlCodec.Encode(0x0702, 0x8007, 0x40, 0x07, 0x07, ReadOnlySpan<byte>.Empty));
                EmitLog("BLE: 已请求热点 SSID (07/07)");

                await Task.Delay(500, ct);
                await WriteFff5Async(DumlCodec.Encode(0x0702, 0x800E, 0x40, 0x07, 0x0E, ReadOnlySpan<byte>.Empty));
                EmitLog("BLE: 已请求热点密码 (07/0E)");

                await Task.Delay(5500, ct);
                if (!HasCredentials)
                    EmitStatus("已配对但未收到完整 SSID/密码（可在机身确认无线连接或重试）");
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    private void CheckCredentialsComplete()
    {
        if (!HasCredentials) return;
        EmitStatus($"热点已唤醒：{ _ssid }（密码 {_password.Length} 位，已就绪）");
        _credsTcs?.TrySetResult(true);
        CredentialsReceived?.Invoke(_ssid, _password);
    }

    /// <summary>Stops the 1 Hz BLE keepalive timer and releases the GATT link while keeping cached credentials in memory.</summary>
    public void StopKeepaliveAndLink()
    {
        try { _keepaliveTimer?.Dispose(); } catch { }
        _keepaliveTimer = null;
        try { if (_watcher != null) { _watcher.Received -= OnAdvertisementReceived; _watcher.Stop(); } } catch { }
        _watcher = null;
        try { if (_fff4 != null) _fff4.ValueChanged -= OnCharacteristicValueChanged; } catch { }
        try { if (_fff5 != null) _fff5.ValueChanged -= OnCharacteristicValueChanged; } catch { }
        _fff4 = null;
        _fff5 = null;
        try { _service?.Dispose(); } catch { }
        _service = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
        EmitLog("BLE: Wi-Fi 已连接，已停止蓝牙保活并释放 GATT 连接");
    }

    /// <summary>Best-effort in-memory Windows Wi-Fi join via WinRT WiFiAdapter (no plaintext XML written to disk).</summary>
    public async Task<(bool Ok, string Message)> TryJoinHotspotAsync(string ssid, string password)
    {
        try
        {
            var access = await WiFiAdapter.RequestAccessAsync();
            if (access != WiFiAccessStatus.Allowed)
                return (false, $"系统拒绝应用控制 Wi-Fi（{access}）。请点「复制密码」，手动在 Windows Wi-Fi 面板连接 \"{ssid}\"");

            var adapters = await WiFiAdapter.FindAllAdaptersAsync();
            if (adapters.Count == 0)
                return (false, "未找到无线网卡");

            var adapter = adapters[0];
            await adapter.ScanAsync();
            var net = adapter.NetworkReport.AvailableNetworks
                .OrderByDescending(n => n.SignalBars)
                .FirstOrDefault(n => string.Equals(n.Ssid, ssid, StringComparison.Ordinal));
            if (net == null)
                return (false, $"暂未扫到热点 \"{ssid}\"，请等待 2–3 秒后重试或手动连接");

            var cred = new PasswordCredential { Password = password };
            var res = await adapter.ConnectAsync(net, WiFiReconnectionKind.Manual, cred);
            return res.ConnectionStatus == WiFiConnectionStatus.Success
                ? (true, $"已连接到 Pocket 热点 \"{ssid}\"，请继续点击「③ 连接控制 / 图传」")
                : (false, $"连接热点返回 {res.ConnectionStatus}，请尝试手动连接");
        }
        catch (Exception ex)
        {
            return (false, $"自动连接热点失败（{ex.Message}）。请点「复制密码」后手动连接 \"{ssid}\"");
        }
    }

    private static bool TryParseStatusPackString(byte[] payload, out string value)
    {
        value = "";
        if (payload.Length < 2) return false;
        int len = payload[1];
        if (2 + len > payload.Length) return false;
        value = Encoding.UTF8.GetString(payload, 2, len);
        return true;
    }

    private void EmitStatus(string s) => StatusChanged?.Invoke(s);
    private void EmitLog(string s) => LogAdded?.Invoke($"[{DateTime.Now:HH:mm:ss.fff}] {s}");

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _keepaliveTimer?.Dispose(); } catch { }
        _keepaliveTimer = null;
        try
        {
            if (_watcher != null)
            {
                _watcher.Received -= OnAdvertisementReceived;
                _watcher.Stop();
            }
        }
        catch { }
        _watcher = null;
        try { if (_fff4 != null) _fff4.ValueChanged -= OnCharacteristicValueChanged; } catch { }
        try { if (_fff5 != null) _fff5.ValueChanged -= OnCharacteristicValueChanged; } catch { }
        _fff4 = null;
        _fff5 = null;
        try { _service?.Dispose(); } catch { }
        _service = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
    }

    public void Dispose() => Stop();
}
