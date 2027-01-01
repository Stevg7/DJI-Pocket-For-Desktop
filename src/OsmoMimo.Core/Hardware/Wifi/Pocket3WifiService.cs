using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenCvSharp;
using OsmoMimo.Core.Models;

namespace OsmoMimo.Core.Hardware.Wifi;

/// <summary>
/// Single-owner serialized UDP/9004 DUML client for DJI Osmo Pocket 3 SoftAP Wi-Fi mode.
/// Handles TCP/7001 pairing poke, UDP handshake, sliding ACK window, 1 Hz presence/heartbeat,
/// 20 Hz virtual joystick, 00/99 readback bus, verified camera/gimbal commands, live H.264 stream,
/// and experimental focus/tracking/raw DUML probes with full file logging.
/// </summary>
public sealed class Pocket3WifiService : IDisposable
{
    public const string DefaultCameraIp = "192.168.2.1";
    public const int TcpPokePort = 7001;
    public const int UdpPort = 9004;

    public event Action<Pocket3WifiTelemetry>? TelemetryUpdated;
    public event Action<string>? LogAdded;
    public event Action<bool>? ConnectionChanged;
    public event Action<FrameStats>? VideoStatsUpdated;
    public event Action<Pocket3WifiCommand, byte[]>? CommandReplied;

    private readonly Pocket3WifiMediaStream _media;
    private readonly ConcurrentQueue<Pocket3WifiCommand> _cmdQueue = new();
    private readonly ConcurrentQueue<AlbumJob> _albumJobs = new();
    private readonly Dictionary<ushort, (Pocket3WifiCommand Cmd, long Ts)> _pendingReplies = new();
    private readonly List<string> _recentLogs = new();
    private readonly object _logLock = new();
    private readonly object _stateLock = new();
    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _connectCts;
    private readonly Pocket3WifiTelemetry _state = new();
    private readonly Dictionary<string, byte[]> _lastPropBytes = new();
    private readonly Dictionary<ushort, int> _inboundDumlCounts = new();
    private readonly ConcurrentDictionary<ushort, byte> _watchedReplyKeys = new();
    private readonly int[] _inboundPktCounts = new int[256];
    private int _inboundDatagrams5s;
    private int _linkLostTriggered;
    private const double LinkLossTimeoutSec = 8.0;
    private const double InitialInboundTimeoutSec = 15.0;
    private const int MaxLogFiles = 30;

    private sealed class AlbumJob
    {
        public string Kind = ""; // "enter_list" | "page" | "exit" | "delete"
        public uint Cursor;
        public uint DeleteHandle;
        public string FileName = "";
        public TaskCompletionSource<Pocket3MediaPage> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<(bool Ok, bool NeedsVerify, string Message)>? DeleteTcs;
    }

    private volatile bool _albumMode;
    private volatile bool _liveViewEnabled;
    private volatile bool _collectingManifest;
    private List<byte[]>? _manifestPayloads;
    private volatile bool _waitingDeleteReply;
    private byte[]? _deleteReplyPayload;
    private uint _deleteCounter = 1;
    private int _last020CReply = -1;
    private string _cameraIp = DefaultCameraIp;

    private StreamWriter? _logWriter;
    private string _logFilePath = "";

    private UdpClient? _udp;
    private IPEndPoint? _peer;
    private Thread? _pumpThread;
    private volatile bool _running;
    private volatile bool _connected;
    private volatile bool _connecting;

    // Transport window state (owned strictly by connect/pump thread)
    private ushort _sessionId;
    private ushort _baseSeq;
    private ushort _camChannel;
    private ushort _udpSeq;
    private ushort _dumlSeq = 0xA000;
    private int _cmdCounter;
    private ushort _rxType2Seq;
    private ushort _rxType3Seq;
    private ushort _peerAckedTxSeq;
    private ushort _lastTxSeq;
    private bool _seenType2;
    private bool _seenType3;
    private uint _propTxId = 0x0000_C900;
    private long _lastHbReplyTs;
    private long _lastInboundTs;
    private long _lastTrackBoxTs;
    private int _loggedTrackBoxCount;
    private int _loggedSendErrCount;
    private int _logged0081Count;
    private int _lastGimbalModeByte = -1;
    private int _lastZoomPos = -1;
    private int _lastZoomMaxPos = -1;

    // Continuous yaw unwrapper
    private bool _hasLastYaw;
    private double _lastRawYaw;
    private double _yawContinuous;

    // Joystick control (normalized -1..1 -> +/-330 around 1024)
    private volatile int _stickPitch = Pocket3WifiCommands.NeutralStick;
    private volatile int _stickYaw = Pocket3WifiCommands.NeutralStick;
    private volatile bool _stickActive;

    public bool IsConnected => _connected;
    public bool IsConnecting => _connecting;
    public bool IsInAlbumMode => _albumMode;
    public bool IsLiveViewDecoderAvailable => _media.IsFfmpegAvailable;
    public string CameraIp => _cameraIp;
    public string LogFilePath => _logFilePath;

    public Pocket3WifiService()
    {
        _media = new Pocket3WifiMediaStream(Log);
        _media.StatsUpdated += st => VideoStatsUpdated?.Invoke(st);
    }

    public Pocket3WifiTelemetry GetTelemetry()
    {
        lock (_stateLock) return _state.Snapshot();
    }

    public string GetRecentLogsText()
    {
        lock (_logLock) return string.Join(Environment.NewLine, _recentLogs);
    }

    public bool TryAcquireLatestFrame(ref long lastSeq, out Mat? mat) =>
        _media.TryAcquireLatestFrame(ref lastSeq, out mat);

    public async Task<bool> ConnectAsync(string ip = DefaultCameraIp, string pin = "osmo", bool enableLiveView = true, CancellationToken externalCt = default)
    {
        if (_connecting) return false;
        _connecting = true;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        lock (_lifecycleLock)
        {
            _connectCts?.Cancel();
            _connectCts?.Dispose();
            _connectCts = cts;
        }
        try
        {
            return await Task.Run(() => ConnectCore(ip.Trim(), string.IsNullOrWhiteSpace(pin) ? "osmo" : pin.Trim(), enableLiveView, cts.Token));
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_connectCts, cts)) _connectCts = null;
            }
            cts.Dispose();
            _connecting = false;
        }
    }

    private bool ConnectCore(string ip, string pin, bool enableLiveView, CancellationToken ct)
    {
        lock (_lifecycleLock)
        {
            if (ct.IsCancellationRequested) return false;
            DisconnectCoreLocked(fast: true);
            if (ct.IsCancellationRequested) return false;

            _cameraIp = ip;
            _liveViewEnabled = enableLiveView;
            _albumMode = false;
            _collectingManifest = false;
            _manifestPayloads = null;
            _last020CReply = -1;
            _linkLostTriggered = 0;
            _pendingReplies.Clear();
            OpenLogFile();
            Log($"=== Pocket Wi-Fi 连接测试开始 ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
            Log($"自检向量: {DumlCodec.RunSelfTest()}");
            Log($"目标: {ip} (TCP/{TcpPokePort} + UDP/{UdpPort}), liveView={enableLiveView}");

            UpdateState(s =>
            {
                s.Connected = false;
                s.Endpoint = $"{ip}:{UdpPort}";
                s.StatusMessage = "正在 TCP/7001 握手…";
                s.LogFilePath = _logFilePath;
            });

            // 1. TCP/7001 pairing poke
            try
            {
                using var tcp = new TcpClient();
                var connTask = tcp.ConnectAsync(ip, TcpPokePort);
                if (!connTask.Wait(1500, ct))
                {
                    // Observe SocketException (995) when Dispose aborts the pending connect
                    _ = connTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw new TimeoutException("TCP/7001 连接超时（请确认电脑已连接到 Pocket Wi-Fi 热点）");
                }
                var ns = tcp.GetStream();
                var pairFrame = DjiPayloads.BuildSetPairingPinFrame(pin);
                ns.Write(pairFrame, 0, pairFrame.Length);
                ns.Flush();
                Log($"TCP/7001 已发送配对包 ({pairFrame.Length} B, pinLen={pin.Length})");
                if (ct.WaitHandle.WaitOne(400)) { Fail("连接已取消"); return false; }
            }
            catch (OperationCanceledException)
            {
                Fail("连接已取消");
                return false;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) { Fail("连接已取消"); return false; }
                Log($"TCP/7001 提示/失败（继续尝试 UDP/9004）: {ex.Message}");
            }

            // 2. Open UDP/9004
            try
            {
                _peer = new IPEndPoint(IPAddress.Parse(ip), UdpPort);
                _udp = new UdpClient(0);
                _udp.Client.ReceiveTimeout = 200;
                _udp.Client.ReceiveBufferSize = 4 * 1024 * 1024;
                // Prevent Windows WSAECONNRESET (10054) ICMP port-unreachable from disrupting UDP receive loop
                try { _udp.Client.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch { }
            }
            catch (Exception ex)
            {
                Fail($"UDP socket 初始化失败: {ex.Message}");
                return false;
            }

            _sessionId = (ushort)Random.Shared.Next(0x1000, 0xFFFE);
            _baseSeq = (ushort)(Random.Shared.Next(0x1000, 0xF000) & 0xFFF8);
            _camChannel = _baseSeq;
            _udpSeq = 0;
            _dumlSeq = 0xA000;
            _cmdCounter = 0;
            _rxType2Seq = _baseSeq;
            _rxType3Seq = _baseSeq;
            _peerAckedTxSeq = _baseSeq;
            _lastTxSeq = _baseSeq;
            _seenType2 = false;
            _seenType3 = false;
            _hasLastYaw = false;
            _lastHbReplyTs = 0;
            _lastInboundTs = Stopwatch.GetTimestamp();
            _lastTrackBoxTs = 0;
            _loggedTrackBoxCount = 0;
            _loggedSendErrCount = 0;
            _logged0081Count = 0;
            _lastPropBytes.Clear();
            while (_cmdQueue.TryDequeue(out _)) { }

            UpdateState(s => s.StatusMessage = "正在 UDP/9004 握手…");

            // 3. pktType 0x00 handshake
            var hsPayload = DjiPayloads.BuildHandshakePayload(_baseSeq);
            byte[]? hsReply = null;
            for (int attempt = 1; attempt <= 20; attempt++)
            {
                if (ct.IsCancellationRequested) { Fail("连接已取消"); return false; }
                SendRaw(0x00, hsPayload);
                var rx = RecvAll(350);
                hsReply = rx.FirstOrDefault(r => r.Length >= 8 && r[6] == 0x00);
                if (hsReply != null) break;
            }
            if (hsReply == null)
            {
                Fail($"UDP/9004 握手无响应（检查防火墙或确认 Wi-Fi 已连接 Pocket 热点 {ip}）");
                return false;
            }
            Log($"UDP/9004 握手成功! reply={Convert.ToHexString(hsReply)}");

            // 4. Drain + ACK × 5 then sync to camera channel
            for (int i = 0; i < 5; i++)
            {
                if (ct.IsCancellationRequested) { Fail("连接已取消"); return false; }
                RecvAll(350);
                SendAck();
            }
            _udpSeq = (ushort)((_camChannel + 8) & 0xFFFF);
            _lastTxSeq = _camChannel;
            _peerAckedTxSeq = _camChannel;
            Log($"通道同步完成: session=0x{_sessionId:X4} base=0x{_baseSeq:X4} camCh=0x{_camChannel:X4} nextTx=0x{_udpSeq:X4}");

            // 5. Minimal registration sequence
            SendDuml(0x00, 0x81, DjiPayloads.AppDeviceInfo, receiverType: 0x08, receiverId: 2, cmdType: 4);
            RecvAll(350); SendAck();
            Log("已发送 00/81 APP device-info");

            SendDuml(0x00, 0x88, DjiPayloads.AppPresence, receiverType: 0x08, receiverId: 1, cmdType: 2);
            RecvAll(350); SendAck();
            Log("已发送 00/88 APP presence");

            SendDuml(0x03, 0xDA, DjiPayloads.GimbalInit, receiverType: 0x03, receiverId: 0, cmdType: 2);
            RecvAll(350); SendAck();
            Log("已发送 03/DA gimbal init");

            if (ct.IsCancellationRequested) { Fail("连接已取消"); return false; }

            // 6. Readiness probe: 04/50 gimbal heartbeat
            SendDuml(0x04, 0x50, DjiPayloads.GimbalHeartbeat, receiverType: 0x04, receiverId: 0, cmdType: 2);
            var hbReplies = RecvAll(700);
            SendAck();
            var hb = DumlCodec.FindReply(hbReplies, 0x04, 0x50);
            if (hb == null)
            {
                Log("警告: 04/50 云台心跳暂未收到回复，仍尝试继续启动监听与日志（可能首次配对需在机身屏幕确认）");
            }
            else
            {
                _lastHbReplyTs = Stopwatch.GetTimestamp();
                Log($"04/50 云台心跳回复正常: {Convert.ToHexString(hb)}");
            }

            if (ct.IsCancellationRequested) { Fail("连接已取消"); return false; }

            // 7. Live view startup sequence (capture-verified safe order)
            if (enableLiveView)
            {
                var logDir = Path.GetDirectoryName(_logFilePath);
                _media.Start(logDir);
                foreach (var (cmd, delayMs) in Pocket3WifiCommands.LiveViewStartupSequence())
                {
                    SendDuml(cmd.CmdSet, cmd.CmdId, cmd.Payload, cmd.ReceiverType, cmd.ReceiverId, cmd.CmdType);
                    if (delayMs > 0) Thread.Sleep(delayMs);
                }
                Log("已发送 H.264 实时图传启动序列 (01/01 + 09/A8)");
            }

            // 8. Queue 00/99 readback subscriptions + one-shot 02/8E GET queries (never polled)
            foreach (var prop in Pocket3WifiCommands.CoreReadbackProperties)
                _cmdQueue.Enqueue(Pocket3WifiCommands.SubscribeProperty(prop, _propTxId++));
            _cmdQueue.Enqueue(Pocket3WifiCommands.QueryKeyedParam(0x0000, "Pro 状态"));
            _cmdQueue.Enqueue(Pocket3WifiCommands.QueryKeyedParam(0x000F, "ISO 上限"));
            _cmdQueue.Enqueue(Pocket3WifiCommands.QueryKeyedParam(0x0020, "声道"));
            _cmdQueue.Enqueue(Pocket3WifiCommands.QueryKeyedParam(0x003B, "产品展示"));
            Log($"已入队 {Pocket3WifiCommands.CoreReadbackProperties.Length} 个 00/99 参数订阅 + 4 次 02/8E 单次状态查询");

            _lastInboundTs = Stopwatch.GetTimestamp();
            _connected = true;
            _running = true;
            _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "Pocket3WifiUdpPump" };
            _pumpThread.Start();

            UpdateState(s =>
            {
                s.Connected = true;
                s.StatusMessage = hb != null ? "已连接（心跳正常）" : "已连接（等待授权/心跳）";
            });
            ConnectionChanged?.Invoke(true);
            return true;
        }
    }

    public void QueueCommand(Pocket3WifiCommand cmd, bool watchReply = false)
    {
        if (!_connected)
        {
            Log($"命令未发送（未连接）: {cmd.Label}");
            return;
        }
        if (watchReply)
            _watchedReplyKeys[(ushort)((cmd.CmdSet << 8) | cmd.CmdId)] = 1;
        _cmdQueue.Enqueue(cmd);
        Log($"[TX-Q] {cmd.Label} ({cmd.CmdSet:X2}/{cmd.CmdId:X2} pl={Convert.ToHexString(cmd.Payload)})");
    }

    public void SetJoystickNormalized(double x, double y)
    {
        const double maxOffset = 330.0; // LINEAR verified range
        double cx = Math.Clamp(x, -1.0, 1.0);
        double cy = Math.Clamp(y, -1.0, 1.0);
        if (Math.Abs(cx) < 0.02 && Math.Abs(cy) < 0.02)
        {
            _stickPitch = Pocket3WifiCommands.NeutralStick;
            _stickYaw = Pocket3WifiCommands.NeutralStick;
            _stickActive = false;
            return;
        }
        _stickYaw = Math.Clamp((int)Math.Round(Pocket3WifiCommands.NeutralStick + cx * maxOffset), 600, 1450);
        _stickPitch = Math.Clamp((int)Math.Round(Pocket3WifiCommands.NeutralStick + cy * maxOffset), 600, 1450);
        _stickActive = true;
    }

    public void QueueLiveViewRestart()
    {
        if (!_connected) return;
        foreach (var (cmd, _) in Pocket3WifiCommands.LiveViewStartupSequence())
            _cmdQueue.Enqueue(cmd);
        Log("[TX-Q] 已重新入队图传启动序列 (01/01 + 09/A8)");
    }

    public Task<Pocket3MediaPage> EnterAlbumAndListAsync()
    {
        if (!_connected)
            return Task.FromResult(new Pocket3MediaPage(new List<Pocket3MediaItem>(), false, null, "未连接 Pocket 3 Wi-Fi"));
        var job = new AlbumJob { Kind = "enter_list", Cursor = 0x00000001u };
        _albumJobs.Enqueue(job);
        Log("[ALBUM] 已入队进入相册并拉取列表");
        return job.Tcs.Task;
    }

    public Task<Pocket3MediaPage> FetchAlbumPageAsync(uint sdCursor)
    {
        if (!_connected)
            return Task.FromResult(new Pocket3MediaPage(new List<Pocket3MediaItem>(), false, null, "未连接 Pocket 3 Wi-Fi"));
        var job = new AlbumJob { Kind = "page", Cursor = sdCursor };
        _albumJobs.Enqueue(job);
        Log($"[ALBUM] 已入队加载更多 cur=0x{sdCursor:X8}");
        return job.Tcs.Task;
    }

    public void ExitAlbumAndResumeLiveView()
    {
        if (!_connected) return;
        var job = new AlbumJob { Kind = "exit" };
        _albumJobs.Enqueue(job);
        Log("[ALBUM] 已入队退出相册并恢复图传");
    }

    public void Disconnect(bool fast = false)
    {
        try { _connectCts?.Cancel(); } catch { }
        lock (_lifecycleLock) DisconnectCoreLocked(fast);
    }

    private void DisconnectCoreLocked(bool fast = false)
    {
        bool wasConnected = _connected || _running;
        _stickActive = false;
        _stickPitch = Pocket3WifiCommands.NeutralStick;
        _stickYaw = Pocket3WifiCommands.NeutralStick;
        _albumMode = false;
        _collectingManifest = false;
        _running = false;
        _connected = false;
        while (_albumJobs.TryDequeue(out var pending))
        {
            pending.Tcs.TrySetResult(new Pocket3MediaPage(new List<Pocket3MediaItem>(), false, null, "已断开连接"));
            pending.DeleteTcs?.TrySetResult((false, false, "已断开连接"));
        }
        if (_pumpThread != null && Thread.CurrentThread != _pumpThread)
        {
            try { _pumpThread.Join(fast ? 500 : 1500); } catch { }
        }
        _pumpThread = null;
        _pendingReplies.Clear();

        if (_udp != null && _peer != null)
        {
            try
            {
                SendGimbalVelocity(Pocket3WifiCommands.NeutralStick, Pocket3WifiCommands.NeutralStick);
                foreach (var (cmd, delayMs) in Pocket3WifiCommands.LiveViewShutdownSequence())
                {
                    SendDuml(cmd.CmdSet, cmd.CmdId, cmd.Payload, cmd.ReceiverType, cmd.ReceiverId, cmd.CmdType);
                    if (delayMs > 0) Thread.Sleep(delayMs);
                }
                long drainEnd = Stopwatch.GetTimestamp() + (long)((fast ? 0.15 : 0.6) * Stopwatch.Frequency);
                while (Stopwatch.GetTimestamp() < drainEnd)
                {
                    RecvBurst(12, 4);
                    SendAck();
                }
                Log("安全关停完成 (LIVE_IDLE × 8 + ACK drain)");
            }
            catch { }
        }

        _media.Stop();
        try { _udp?.Close(); _udp?.Dispose(); } catch { }
        _udp = null;
        _peer = null;

        UpdateState(s =>
        {
            s.Connected = false;
            s.ProModeEnabled = null;
            s.StatusMessage = wasConnected ? "已断开（保留上次遥测）" : "未连接";
        });
        if (wasConnected) ConnectionChanged?.Invoke(false);
        CloseLogFile();
    }

    private void PumpLoop()
    {
        long freq = Stopwatch.Frequency;
        long nextAck = Stopwatch.GetTimestamp() + freq / 4;
        long nextHb = Stopwatch.GetTimestamp() + (long)(freq * 0.7);
        long nextPresence = Stopwatch.GetTimestamp() + (long)(freq * 0.9);
        long nextStick = Stopwatch.GetTimestamp();
        long nextDiag = Stopwatch.GetTimestamp() + freq * 5;
        long nextUiEmit = Stopwatch.GetTimestamp();
        bool wasSticking = false;

        try
        {
            while (_running && _udp != null)
            {
                var rx = RecvBurst(12, 4);
                long now = Stopwatch.GetTimestamp();
                ProcessInbound(rx, now);

                if (rx.Count > 0 || now >= nextAck)
                {
                    SendAck();
                    nextAck = now + freq / 4;
                }

                if (now >= nextHb)
                {
                    SendDuml(0x04, 0x50, DjiPayloads.GimbalHeartbeat, receiverType: 0x04, receiverId: 0, cmdType: 2);
                    nextHb = now + freq;
                }
                if (now >= nextPresence)
                {
                    SendDuml(0x00, 0x88, DjiPayloads.AppPresence, receiverType: 0x08, receiverId: 1, cmdType: 2);
                    nextPresence = now + freq;
                }

                while (_cmdQueue.TryDequeue(out var cmd))
                {
                    ushort msgId = SendDuml(cmd.CmdSet, cmd.CmdId, cmd.Payload, cmd.ReceiverType, cmd.ReceiverId, cmd.CmdType);
                    if (ShouldTrackCommandReply(cmd))
                        _pendingReplies[msgId] = (cmd, now);
                    Log($"[TX] {cmd.Label} ({cmd.CmdSet:X2}/{cmd.CmdId:X2})");
                    if (cmd.CmdSet == 0x04 && cmd.CmdId == 0x4C && cmd.Payload.Length == 2 && cmd.Payload[1] == 0x00)
                    {
                        UpdateState(s => s.GimbalLocked = cmd.Payload[0] == 0x00);
                    }
                    else if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x8E && cmd.Payload.Length == 6
                        && cmd.Payload[0] == 0x01 && cmd.Payload[1] == 0x01
                        && cmd.Payload[2] == 0x00 && cmd.Payload[3] == 0x00 && cmd.Payload[4] == 0x01)
                    {
                        UpdateState(s => s.ProModeEnabled = cmd.Payload[5] == 0x01);
                    }
                }

                while (_albumJobs.TryDequeue(out var job))
                {
                    ExecuteAlbumJobOnPump(job, freq);
                    now = Stopwatch.GetTimestamp();
                    nextAck = now + freq / 4;
                    nextPresence = now + freq;
                }

                bool stick = _stickActive && !_albumMode;
                if (stick && now >= nextStick)
                {
                    SendGimbalVelocity((ushort)_stickPitch, (ushort)_stickYaw);
                    wasSticking = true;
                    nextStick = now + freq / 20; // 20 Hz
                }
                else if (!stick && wasSticking)
                {
                    SendGimbalVelocity(Pocket3WifiCommands.NeutralStick, Pocket3WifiCommands.NeutralStick);
                    wasSticking = false;
                }

                if (now >= nextUiEmit)
                {
                    int hbAge = _lastHbReplyTs == 0 ? -1 : (int)((now - _lastHbReplyTs) * 1000.0 / freq);
                    int txLag = ((_lastTxSeq - _peerAckedTxSeq) & 0xFFFF) / 8;
                    Pocket3WifiTelemetry snap;
                    lock (_stateLock)
                    {
                        _state.HeartbeatAgeMs = hbAge;
                        _state.TxLagSlots = txLag;
                        _state.VideoPackets = _media.VideoPackets;
                        _state.VideoFramesDecoded = _media.DecodedFrames;
                        _state.VideoWidth = _media.CurrentWidth;
                        _state.VideoHeight = _media.CurrentHeight;
                        _state.VideoBitrateMbps = _media.BitrateMbps;
                        if (_lastTrackBoxTs != 0 && (now - _lastTrackBoxTs) * 1000.0 / freq > 600)
                        {
                            _state.HasActiveTrackBox = false;
                            _lastTrackBoxTs = 0;
                        }
                        snap = _state.Snapshot();
                    }
                    TelemetryUpdated?.Invoke(snap);
                    nextUiEmit = now + freq / 10; // 10 Hz
                }

                if (now >= nextDiag)
                {
                    LogDiag5s(now, freq);
                    PrunePendingReplies(now, freq);
                    nextDiag = now + freq * 5;
                }

                // Auto-disconnect if the camera stopped answering (sleeping, powered off, or Wi-Fi switched back to a router).
                double inboundAgeSec = (now - _lastInboundTs) / (double)freq;
                double hbTimeoutSec = _lastHbReplyTs == 0 ? InitialInboundTimeoutSec : LinkLossTimeoutSec;
                if (_running && inboundAgeSec >= hbTimeoutSec)
                {
                    if (Interlocked.CompareExchange(ref _linkLostTriggered, 1, 0) == 0)
                    {
                        Log($"检测到链路超时（连续 {inboundAgeSec:F1}s 无入站数据），自动断开 Wi-Fi 会话");
                        UpdateState(s => s.StatusMessage = "连接超时，已自动断开");
                        _running = false;
                        _ = Task.Run(() => Disconnect(fast: true));
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (_running) Log($"UDP 泵线程异常: {ex.Message}");
        }
    }

    private static bool ShouldTrackCommandReply(Pocket3WifiCommand cmd)
    {
        if (cmd.CmdSet == 0x00 && cmd.CmdId is 0x99 or 0x88 or 0x81) return false;
        if (cmd.CmdSet == 0x04 && cmd.CmdId == 0x50) return false;
        if (cmd.CmdSet == 0x01 && cmd.CmdId == 0x01) return false;
        if (cmd.CmdSet == 0x09 && cmd.CmdId == 0xA8) return false;
        if (cmd.CmdSet == 0x02 && cmd.CmdId == 0xA5) return false;
        if (cmd.CmdSet == 0x02 && cmd.CmdId == 0x8E && cmd.Payload.Length >= 2 && cmd.Payload[0] == 0x00 && cmd.Payload[1] == 0x01)
            return false; // one-shot GET query
        return cmd.CmdType == 2;
    }

    private void PrunePendingReplies(long now, long freq)
    {
        if (_pendingReplies.Count == 0) return;
        var stale = new List<ushort>();
        foreach (var kv in _pendingReplies)
        {
            if ((now - kv.Value.Ts) > freq * 10)
                stale.Add(kv.Key);
        }
        foreach (var k in stale) _pendingReplies.Remove(k);
    }

    private void ExecuteAlbumJobOnPump(AlbumJob job, long freq)
    {
        try
        {
            if (job.Kind == "delete")
            {
                ExecuteDeleteOnPump(job, freq);
                return;
            }
            if (job.Kind == "exit")
            {
                _albumMode = false;
                var leave = Pocket3WifiCommands.PlaybackLegacyExit();
                SendDuml(leave.CmdSet, leave.CmdId, leave.Payload, leave.ReceiverType, leave.ReceiverId, leave.CmdType);
                DrainAndAckOnPump(250, freq);
                if (_liveViewEnabled)
                {
                    var logDir = Path.GetDirectoryName(_logFilePath);
                    _media.Start(logDir);
                    foreach (var (cmd, delayMs) in Pocket3WifiCommands.LiveViewStartupSequence())
                    {
                        SendDuml(cmd.CmdSet, cmd.CmdId, cmd.Payload, cmd.ReceiverType, cmd.ReceiverId, cmd.CmdType);
                        if (delayMs > 0) Thread.Sleep(delayMs);
                    }
                    Log("[ALBUM] 已退出回放模式并重新发送图传启动序列");
                }
                else
                {
                    // Pocket 3 ignores 02/0C (returns E0); send LIVE_START briefly to leave playback mode, then LIVE_IDLE to stay idle.
                    var lvSeq = Pocket3WifiCommands.LiveViewStartupSequence();
                    var startCmd = lvSeq.FirstOrDefault(x => x.Cmd.Label == "LV START").Cmd;
                    if (startCmd != null)
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            SendDuml(startCmd.CmdSet, startCmd.CmdId, startCmd.Payload, startCmd.ReceiverType, startCmd.ReceiverId, startCmd.CmdType);
                            Thread.Sleep(20);
                        }
                        DrainAndAckOnPump(250, freq);
                    }
                    foreach (var (cmd, delayMs) in Pocket3WifiCommands.LiveViewShutdownSequence())
                    {
                        SendDuml(cmd.CmdSet, cmd.CmdId, cmd.Payload, cmd.ReceiverType, cmd.ReceiverId, cmd.CmdType);
                        if (delayMs > 0) Thread.Sleep(delayMs);
                    }
                    Log("[ALBUM] 已退出回放模式并回到待机（未开启图传）");
                }
                job.Tcs.TrySetResult(new Pocket3MediaPage(new List<Pocket3MediaItem>(), false, null, "已退出相册"));
                return;
            }

            if (job.Kind == "enter_list")
            {
                _albumMode = true;
                _stickActive = false;
                _media.Stop();
                bool entered = EnsurePlaybackModeOnPump(freq);
                Log($"[ALBUM] 进入回放模式完成: bit30Confirmed={entered}");
                // Allow SD card to mount cleanly after playback transition (avoids d8 empty transfer)
                DrainAndAckOnPump(1400, freq);

                var page = CollectMediaPageOnPump(counter: 1, cursor: 0x00000001u, freq);
                if (page.Items.Count == 0 && _running)
                {
                    Log("[ALBUM] 首次 SD 列表为空，等待 1s 后重试一次");
                    DrainAndAckOnPump(1000, freq);
                    page = CollectMediaPageOnPump(counter: 1, cursor: 0x00000001u, freq);
                }
                job.Tcs.TrySetResult(page);
                return;
            }

            if (job.Kind == "page")
            {
                var page = CollectMediaPageOnPump(counter: 1, cursor: job.Cursor, freq);
                job.Tcs.TrySetResult(page);
            }
        }
        catch (Exception ex)
        {
            Log($"[ALBUM] 任务异常 ({job.Kind}): {ex.Message}");
            job.Tcs.TrySetResult(new Pocket3MediaPage(new List<Pocket3MediaItem>(), false, null, $"相册读取失败：{ex.Message}"));
        }
    }

    private bool EnsurePlaybackModeOnPump(long freq)
    {
        if (GetTelemetry().InPlaybackMode) return true;

        // Try 02/0C first (returns e0 on Pocket 3, which immediately triggers the 01/01 route below)
        _last020CReply = -1;
        var legacy = Pocket3WifiCommands.PlaybackLegacyEnter();
        SendDuml(legacy.CmdSet, legacy.CmdId, legacy.Payload, legacy.ReceiverType, legacy.ReceiverId, legacy.CmdType);
        long wait020C = Stopwatch.GetTimestamp() + (long)(freq * 0.9);
        while (_running && Stopwatch.GetTimestamp() < wait020C)
        {
            var rx = RecvBurst(80, 10);
            ProcessInbound(rx, Stopwatch.GetTimestamp());
            SendAck();
            if (GetTelemetry().InPlaybackMode) return true;
            if (_last020CReply > 0)
            {
                Log($"[ALBUM] 02/0C 返回 0x{_last020CReply:X2}，切换 Pocket 3 专用 01/01 回放入口");
                break;
            }
        }

        // Pocket 3 hardware-verified entry: 6x prelude then enter payload at ~20 Hz until 02/80 bit 30 sets
        long deadline = Stopwatch.GetTimestamp() + (long)(freq * 2.6);
        int sent = 0, silent = 0;
        while (_running && Stopwatch.GetTimestamp() < deadline)
        {
            var pl = sent < 6 ? Pocket3WifiCommands.PlaybackPreludePayload : Pocket3WifiCommands.PlaybackEnterPayload;
            SendDuml(0x01, 0x01, pl, receiverType: 0x01, receiverId: 0, cmdType: 0);
            sent++;
            var rx = RecvBurst(50, 10);
            ProcessInbound(rx, Stopwatch.GetTimestamp());
            SendAck();
            if (GetTelemetry().InPlaybackMode)
            {
                Log($"[ALBUM] 01/01 成功进入回放模式 (sent={sent})");
                return true;
            }
            silent = rx.Count == 0 ? silent + 1 : 0;
            if (silent >= 10)
            {
                Log($"[ALBUM] 01/01 期间相机无响应，提前停止 (sent={sent})");
                return false;
            }
        }
        Log($"[ALBUM] 已发送 01/01 ×{sent}，暂未见 02/80 bit30=1（仍尝试拉取列表）");
        return false;
    }

    private Pocket3MediaPage CollectMediaPageOnPump(byte counter, uint cursor, long freq)
    {
        var payloads = new List<byte[]>();
        _manifestPayloads = payloads;
        _collectingManifest = true;

        var req = Pocket3WifiCommands.MediaListRequest(counter, cursor, pageSize: 45);
        SendDuml(req.CmdSet, req.CmdId, req.Payload, req.ReceiverType, req.ReceiverId, req.CmdType);
        Log($"[ALBUM] TX {req.Label}");

        long start = Stopwatch.GetTimestamp();
        long deadline = start + freq * 10;
        long nextBeat = start + (long)(freq * 0.85);
        long lastDataTs = start;
        int lastPayloadCount = 0;
        bool proceeded = false;
        bool released = false;
        var finalState = Pocket3MediaManifest.StreamAnswer.Silent;

        try
        {
            while (_running && Stopwatch.GetTimestamp() < deadline)
            {
                var rx = RecvBurst(120, 15);
                long now = Stopwatch.GetTimestamp();
                ProcessInbound(rx, now);
                SendAck();

                if (now >= nextBeat)
                {
                    SendDuml(0x00, 0x88, DjiPayloads.AppPresence, receiverType: 0x08, receiverId: 1, cmdType: 2);
                    nextBeat = now + (long)(freq * 0.9);
                }

                if (payloads.Count != lastPayloadCount)
                {
                    lastPayloadCount = payloads.Count;
                    lastDataTs = now;
                }

                finalState = Pocket3MediaManifest.EvaluateAnswer(payloads, counter);
                if (finalState == Pocket3MediaManifest.StreamAnswer.Waiting && !proceeded)
                {
                    proceeded = true;
                    var go = Pocket3WifiCommands.MediaListProceed(counter);
                    SendDuml(go.CmdSet, go.CmdId, go.Payload, go.ReceiverType, go.ReceiverId, go.CmdType);
                    Log($"[ALBUM] 收到 4A 03 等待帧，已发送 {go.Label}");
                }
                else if (finalState == Pocket3MediaManifest.StreamAnswer.Done)
                {
                    break;
                }
                else if (finalState == Pocket3MediaManifest.StreamAnswer.Empty && (now - start) > freq)
                {
                    break;
                }
                else if (finalState == Pocket3MediaManifest.StreamAnswer.Streaming && (now - lastDataTs) > (long)(freq * 1.6))
                {
                    break;
                }
                else if (finalState == Pocket3MediaManifest.StreamAnswer.Silent && (now - start) > freq * 5)
                {
                    break;
                }
            }

            var rel = Pocket3WifiCommands.MediaListRelease(counter);
            SendDuml(rel.CmdSet, rel.CmdId, rel.Payload, rel.ReceiverType, rel.ReceiverId, rel.CmdType);
            released = true;
            DrainAndAckOnPump(200, freq);
        }
        finally
        {
            _collectingManifest = false;
            _manifestPayloads = null;
        }

        byte[] manifest = Pocket3MediaManifest.ReassembleChunks(payloads, counter);
        var items = Pocket3MediaManifest.Decode(manifest, storage: 0);
        bool endMarker = Pocket3MediaManifest.HasEndMarker(manifest);
        bool hasMore = !endMarker && items.Count >= 45;
        uint? nextCursor = null;
        if (hasMore)
        {
            var validHandles = items.Where(x => x.Handle > 0).Select(x => x.Handle).ToList();
            if (validHandles.Count > 0)
            {
                uint minH = validHandles.Min();
                if (cursor == 0x00000001u || minH < cursor)
                    nextCursor = minH;
                else
                    hasMore = false;
            }
            else
            {
                hasMore = false;
            }
        }

        string summary = $"state={finalState} frames={payloads.Count} manifestB={manifest.Length} items={items.Count} end={endMarker} rel={released}";
        Log($"[ALBUM] 列表解码完成: {summary}");
        if (items.Count == 0 && manifest.Length > 0)
            Log($"[ALBUM] manifest head(256B): {Convert.ToHexString(manifest.AsSpan(0, Math.Min(256, manifest.Length)))}");

        return new Pocket3MediaPage(items, hasMore, nextCursor, summary);
    }

    private void DrainAndAckOnPump(int durationMs, long freq)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(freq * (durationMs / 1000.0));
        long nextBeat = Stopwatch.GetTimestamp() + (long)(freq * 0.85);
        while (_running && Stopwatch.GetTimestamp() < deadline)
        {
            var rx = RecvBurst(80, 15);
            long now = Stopwatch.GetTimestamp();
            ProcessInbound(rx, now);
            SendAck();
            if (now >= nextBeat)
            {
                SendDuml(0x00, 0x88, DjiPayloads.AppPresence, receiverType: 0x08, receiverId: 1, cmdType: 2);
                nextBeat = now + (long)(freq * 0.9);
            }
        }
    }

    private void ProcessInbound(List<byte[]> datagrams, long nowTs)
    {
        if (datagrams.Count > 0) _lastInboundTs = nowTs;
        foreach (var d in datagrams)
        {
            _inboundDatagrams5s++;
            if (d.Length >= 7)
            {
                byte pt = d[6];
                _inboundPktCounts[pt]++;
                if (pt == 0x02)
                {
                    _media.FeedDatagram(d);
                    continue; // Skip byte-by-byte DUML scan on high-rate media fragments
                }
            }

            foreach (var f in DumlCodec.Scan(d))
            {
                ushort key = (ushort)((f.CommandSet << 8) | f.CommandId);
                _inboundDumlCounts[key] = _inboundDumlCounts.GetValueOrDefault(key) + 1;

                if ((f.Flags & 0x80) != 0 && _pendingReplies.Remove(f.Id, out var pendingCmd))
                {
                    CommandReplied?.Invoke(pendingCmd.Cmd, f.Payload);
                }

                if (f.CommandSet == 0x04 && f.CommandId == 0x50)
                {
                    _lastHbReplyTs = nowTs;
                }
                else if (f.CommandSet == 0x00 && f.CommandId == 0x81)
                {
                    if (_logged0081Count < 3)
                    {
                        _logged0081Count++;
                        Log($"[RX-00/81#{_logged0081Count}] fl=0x{f.Flags:X2} route=0x{f.Route:X4} id=0x{f.Id:X4} len={f.Payload.Length}");
                    }
                    if (f.Flags == 0x40)
                    {
                        // Answer camera's device-info request so it keeps treating us as an active app
                        SendRawDumlFrame(0x00, 0x81, DjiPayloads.AppDeviceInfo,
                            (ushort)(((f.Route & 0xFF) << 8) | ((f.Route >> 8) & 0xFF)), f.Id, 0xC0);
                    }
                }
                else if (f.CommandSet == 0x00 && f.CommandId == 0x99)
                {
                    if (Pocket3WifiCommands.TryParsePropertyPush(f.Payload, out var name, out var val))
                    {
                        bool firstSeen = !_lastPropBytes.TryGetValue(name, out var prev);
                        bool changed = firstSeen || !prev!.AsSpan().SequenceEqual(val);
                        if (changed)
                        {
                            _lastPropBytes[name] = val;
                            lock (_stateLock) Pocket3WifiCommands.ApplyProperty(_state, name, val);
                            // High-frequency VU/timecode/lens noise pushes would drown out [TX]/[RX] logs; log first sighting only.
                            bool noisy = name is "cam_audio_status_v2" or "timecode_info" or "cam_lens_state";
                            if (firstSeen || !noisy)
                                Log($"[00/99] {name} = {Convert.ToHexString(val)}");
                            if (name == "cam_lens_state" && val.Length >= 16)
                            {
                                ushort zMin = BinaryPrimitives.ReadUInt16LittleEndian(val.AsSpan(10, 2));
                                ushort zMax = BinaryPrimitives.ReadUInt16LittleEndian(val.AsSpan(12, 2));
                                ushort zCur = BinaryPrimitives.ReadUInt16LittleEndian(val.AsSpan(14, 2));
                                if (zMin > 0 && (Math.Abs(zCur - _lastZoomPos) >= 2 || zMax != _lastZoomMaxPos))
                                {
                                    _lastZoomPos = zCur;
                                    _lastZoomMaxPos = zMax;
                                    Log($"[ZOOM] pos={zCur} min={zMin} max={zMax} ({zCur / (double)zMin:F2}× / max {zMax / (double)zMin:F2}×)");
                                }
                            }
                        }
                    }
                }
                else if (f.CommandSet == 0x00 && f.CommandId == 0x27)
                {
                    if (_collectingManifest && _manifestPayloads != null)
                        _manifestPayloads.Add(f.Payload);
                }
                else if (f.CommandSet == 0x00 && f.CommandId == 0x28)
                {
                    if (_waitingDeleteReply) _deleteReplyPayload = f.Payload;
                    Log($"[RX] 00/28 fl=0x{f.Flags:X2} id=0x{f.Id:X4} pl={Convert.ToHexString(f.Payload)}");
                }
                else if (f.CommandSet == 0x02 && f.CommandId == 0x0C)
                {
                    if (f.Payload.Length >= 1) _last020CReply = f.Payload[0];
                    Log($"[RX] 02/0C fl=0x{f.Flags:X2} pl={Convert.ToHexString(f.Payload)}");
                }
                else if (f.CommandSet == 0x02 && f.CommandId == 0x80 && f.Payload.Length >= 1)
                {
                    byte sb = f.Payload[0];
                    lock (_stateLock)
                    {
                        _state.Recording = (sb & 0x80) != 0;
                        _state.RecordingTransition = (sb & 0x40) != 0;
                        if (f.Payload.Length >= 4)
                        {
                            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(0, 4));
                            _state.InPlaybackMode = (flags & 0x4000_0000u) != 0;
                        }
                        if (f.Payload.Length >= 58)
                        {
                            _state.StorageTotalMiB = BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(5, 4));
                            _state.StorageFreeMiB = BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(9, 4));
                            _state.PhotosRemaining = BinaryPrimitives.ReadUInt16LittleEndian(f.Payload.AsSpan(13, 2));
                            _state.RemainRecordSec = BinaryPrimitives.ReadUInt16LittleEndian(f.Payload.AsSpan(17, 2));
                            _state.ElapsedRecordSec = BinaryPrimitives.ReadUInt16LittleEndian(f.Payload.AsSpan(29, 2));
                            _state.ShootingModeCode = f.Payload[57];
                        }
                    }
                }
                else if (f.CommandSet == 0x02 && f.CommandId == 0xDC && f.Payload.Length >= 14)
                {
                    lock (_stateLock)
                    {
                        _state.StorageTotalMiB = BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(6, 4));
                        _state.StorageFreeMiB = BinaryPrimitives.ReadUInt32LittleEndian(f.Payload.AsSpan(10, 4));
                    }
                }
                else if (f.CommandSet == 0x0D && f.CommandId == 0x02 && f.Payload.Length >= 33)
                {
                    byte pct = f.Payload[20];
                    byte chg = f.Payload[32];
                    if (pct <= 100)
                    {
                        lock (_stateLock)
                        {
                            _state.BatteryPercent = pct;
                            _state.BatteryCharging = chg == 0x01 ? true : chg == 0x00 ? false : null;
                        }
                    }
                }
                else if (f.CommandSet == 0x04 && f.CommandId == 0x05 && f.Payload.Length >= 6)
                {
                    double pitch = BinaryPrimitives.ReadInt16LittleEndian(f.Payload.AsSpan(0, 2)) / 10.0;
                    double roll = BinaryPrimitives.ReadInt16LittleEndian(f.Payload.AsSpan(2, 2)) / 10.0;
                    double yaw = BinaryPrimitives.ReadInt16LittleEndian(f.Payload.AsSpan(4, 2)) / 10.0;
                    if (!_hasLastYaw) { _yawContinuous = yaw; _hasLastYaw = true; }
                    else
                    {
                        double dYaw = yaw - _lastRawYaw;
                        while (dYaw > 180.0) dYaw -= 360.0;
                        while (dYaw <= -180.0) dYaw += 360.0;
                        _yawContinuous += dYaw;
                    }
                    _lastRawYaw = yaw;
                    lock (_stateLock)
                    {
                        _state.HasGimbal = true;
                        _state.PitchDeg = pitch;
                        _state.RollDeg = roll;
                        _state.YawDeg = yaw;
                        _state.YawContinuousDeg = _yawContinuous;
                        if (f.Payload.Length > 6)
                        {
                            byte gm = f.Payload[6];
                            _state.GimbalModeByte = gm;
                            if (gm != _lastGimbalModeByte)
                            {
                                int prevGm = _lastGimbalModeByte;
                                _lastGimbalModeByte = gm;
                                byte lf = f.Payload.Length > 10 ? f.Payload[10] : (byte)0;
                                Log($"[04/05] gimbalModeByte {(prevGm < 0 ? "init" : $"0x{prevGm:X2}")} -> 0x{gm:X2} (limitFlags=0x{lf:X2})");
                            }
                        }
                        if (f.Payload.Length > 10) _state.GimbalLimitFlags = f.Payload[10];
                    }
                }
                else if (f.CommandSet == 0x02 && f.CommandId == 0x89 && f.Payload.Length >= 23)
                {
                    if (_loggedTrackBoxCount < 5)
                    {
                        _loggedTrackBoxCount++;
                        Log($"[02/89#{_loggedTrackBoxCount}] len={f.Payload.Length} pl={Convert.ToHexString(f.Payload)}");
                    }
                    float cx = BinaryPrimitives.ReadSingleLittleEndian(f.Payload.AsSpan(7, 4));
                    float cy = BinaryPrimitives.ReadSingleLittleEndian(f.Payload.AsSpan(11, 4));
                    float w = BinaryPrimitives.ReadSingleLittleEndian(f.Payload.AsSpan(15, 4));
                    float h = BinaryPrimitives.ReadSingleLittleEndian(f.Payload.AsSpan(19, 4));
                    if (float.IsFinite(cx) && float.IsFinite(cy) && float.IsFinite(w) && float.IsFinite(h)
                        && cx is >= -0.05f and <= 1.05f && cy is >= -0.05f and <= 1.05f
                        && w is >= 0.005f and <= 1.05f && h is >= 0.005f and <= 1.05f)
                    {
                        _lastTrackBoxTs = nowTs;
                        lock (_stateLock)
                        {
                            _state.HasActiveTrackBox = true;
                            _state.TrackType = f.Payload[0];
                            _state.TrackCx = Math.Clamp(cx, 0f, 1f);
                            _state.TrackCy = Math.Clamp(cy, 0f, 1f);
                            _state.TrackW = Math.Clamp(w, 0.01f, 1f);
                            _state.TrackH = Math.Clamp(h, 0.01f, 1f);
                            _state.ActiveTrackState = "tracking";
                        }
                    }
                }
                else if (f.CommandSet == 0x02 && f.CommandId == 0xA5)
                {
                    string st = f.Payload.Length >= 4
                        ? (f.Payload[0], f.Payload[1]) switch
                        {
                            (0x03, 0x00) => $"待命 (m=0x{f.Payload[2]:X2})",
                            (0x00, 0x01) => $"跟随中 (m=0x{f.Payload[2]:X2} id={f.Payload[3]})",
                            (0x00, 0x00) => $"已停止 (m=0x{f.Payload[2]:X2} id={f.Payload[3]})",
                            (0x02, 0x00) => $"已停止 (m=0x{f.Payload[2]:X2})",
                            _ => Convert.ToHexString(f.Payload),
                        }
                        : Convert.ToHexString(f.Payload);
                    lock (_stateLock) _state.ActiveTrackState = st;
                    Log($"[RX] 02/A5 state={st} pl={Convert.ToHexString(f.Payload)}");
                }
                else if (f.CommandSet == 0x02 && f.CommandId == 0x8E && f.Payload.Length >= 7
                    && f.Payload[0] == 0x00 && f.Payload[1] == 0x00 && f.Payload[2] == 0x01)
                {
                    ushort pid = BinaryPrimitives.ReadUInt16LittleEndian(f.Payload.AsSpan(3, 2));
                    byte vlen = f.Payload[5];
                    string rawHex = Convert.ToHexString(f.Payload);
                    if (pid == 0x0000 && vlen >= 1)
                    {
                        bool proOn = f.Payload[6] == 0x01;
                        lock (_stateLock) _state.ProModeEnabled = proOn;
                        Log($"[RX] 02/8E Pro 状态 = {(proOn ? "开" : "关")} pl={rawHex}");
                    }
                    else if (pid == 0x000F && vlen >= 1)
                    {
                        byte code = f.Payload[6];
                        lock (_stateLock) _state.IsoMaxCode = code;
                        Log($"[RX] 02/8E ISO 上限 = 0x{code:X2} pl={rawHex}");
                    }
                    else if (pid == 0x0020 && vlen >= 1)
                    {
                        string? mode = f.Payload[6] switch { 0x01 => "mono", 0x02 => "stereo", _ => null };
                        if (mode != null) lock (_stateLock) _state.AudioChannelMode = mode;
                        Log($"[RX] 02/8E 声道 = {mode ?? $"0x{f.Payload[6]:X2}"} pl={rawHex}");
                    }
                    else if (pid == 0x003B && vlen >= 1)
                    {
                        bool on = (vlen >= 2 && f.Payload.Length >= 8 ? f.Payload[7] : f.Payload[6]) == 0x01;
                        lock (_stateLock) _state.ProductShowcaseEnabled = on;
                        Log($"[RX] 02/8E 产品展示 = {(on ? "开" : "关")} pl={rawHex}");
                    }
                    else
                    {
                        Log($"[RX] 02/8E GET pid=0x{pid:X4} pl={rawHex}");
                    }
                }
                else if ((f.CommandSet == 0x02 && f.CommandId is 0x01 or 0x02 or 0x12 or 0x16 or 0x18 or 0x1E or 0x24 or 0x28 or 0x2A or 0x2C or 0x2E or 0x30 or 0x32 or 0x42 or 0x4A or 0x6C or 0x6E or 0x8E or 0x9F or 0xA6 or 0xAB or 0xB8 or 0xE1 or 0xE7)
                    || (f.CommandSet == 0x09 && f.CommandId == 0xA8)
                    || (f.CommandSet == 0x0A && f.CommandId == 0xE1)
                    || _watchedReplyKeys.ContainsKey(key))
                {
                    // Log command replies & experimental/raw probe responses verbatim!
                    Log($"[RX] {f.CommandSet:X2}/{f.CommandId:X2} fl=0x{f.Flags:X2} id=0x{f.Id:X4} pl={Convert.ToHexString(f.Payload)}");
                }
                else if (f.CommandSet == 0x04 && f.CommandId == 0x4C)
                {
                    Log($"[RX] 04/4C fl=0x{f.Flags:X2} pl={Convert.ToHexString(f.Payload)}");
                }
                else if (f.CommandSet == 0x07 && f.CommandId is 0x45 or 0x46)
                {
                    Log($"[RX-AUTH] {f.CommandSet:X2}/{f.CommandId:X2} fl=0x{f.Flags:X2} pl={Convert.ToHexString(f.Payload)}");
                }
            }
        }
    }

    private void LogDiag5s(long now, long freq)
    {
        int hbAge = _lastHbReplyTs == 0 ? -1 : (int)((now - _lastHbReplyTs) * 1000.0 / freq);
        int txLag = ((_lastTxSeq - _peerAckedTxSeq) & 0xFFFF) / 8;
        var pkts = string.Join(" ", Enumerable.Range(0, 256).Where(i => _inboundPktCounts[i] > 0).Select(i => $"{i:X2}={_inboundPktCounts[i]}"));
        var dumls = string.Join(" ", _inboundDumlCounts.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key >> 8:X2}/{kv.Key & 0xFF:X2}={kv.Value}"));
        Log($"[diag/5s] hbAge={hbAge}ms lag={txLag} lastTx=0x{_lastTxSeq:X4} ackTx=0x{_peerAckedTxSeq:X4} rx={_inboundDatagrams5s} vidPkt={_media.VideoPackets} cpl={_media.CompletedMessages} drp={_media.DroppedPartial} mal={_media.MalformedPackets} mid={_media.JoinedMid} wrB={_media.BytesWritten} vidFrm={_media.DecodedFrames} pkt=[{pkts}] duml=[{dumls}]");
        _inboundDumlCounts.Clear();
        Array.Clear(_inboundPktCounts);
        _inboundDatagrams5s = 0;
    }

    private void SendGimbalVelocity(ushort pitch, ushort yaw)
    {
        SendDuml(0x04, 0x01, Pocket3WifiCommands.GimbalVelocityPayload(pitch, yaw), receiverType: 0x04, receiverId: 0, cmdType: 0);
    }

    private ushort SendDuml(byte cmdSet, byte cmdId, byte[] payload, byte receiverType, byte receiverId, byte cmdType)
    {
        _cmdCounter++;
        ushort msgId = _dumlSeq++;
        var rt = DumlRoutingHeader.Encode(_udpSeq, _peerAckedTxSeq, _cmdCounter, drone: false);
        var duml = DumlCodec.EncodeCommand(cmdSet, cmdId, payload, receiverType, receiverId, cmdType, msgId);
        var body = new byte[rt.Length + duml.Length];
        Buffer.BlockCopy(rt, 0, body, 0, rt.Length);
        Buffer.BlockCopy(duml, 0, body, rt.Length, duml.Length);
        SendRaw(0x05, body);
        return msgId;
    }

    private void SendRawDumlFrame(byte cmdSet, byte cmdId, byte[] payload, ushort target, ushort msgId, byte flags)
    {
        _cmdCounter++;
        var rt = DumlRoutingHeader.Encode(_udpSeq, _peerAckedTxSeq, _cmdCounter, drone: false);
        var duml = DumlCodec.Encode(target, msgId, flags, cmdSet, cmdId, payload);
        var body = new byte[rt.Length + duml.Length];
        Buffer.BlockCopy(rt, 0, body, 0, rt.Length);
        Buffer.BlockCopy(duml, 0, body, rt.Length, duml.Length);
        SendRaw(0x05, body);
    }

    private void SendRaw(byte pktType, byte[] payload)
    {
        if (_udp == null || _peer == null) return;
        ushort sentSeq = _udpSeq;
        var hdr = DumlTransportHeader.Encode(pktType, payload.Length, _sessionId, _udpSeq);
        var pkt = new byte[hdr.Length + payload.Length];
        Buffer.BlockCopy(hdr, 0, pkt, 0, hdr.Length);
        Buffer.BlockCopy(payload, 0, pkt, hdr.Length, payload.Length);
        try
        {
            _udp.Send(pkt, pkt.Length, _peer);
            if (pktType != 0x00) _lastTxSeq = sentSeq;
            _udpSeq = (ushort)((_udpSeq + 8) & 0xFFFF);
        }
        catch (Exception ex)
        {
            if (_loggedSendErrCount < 5)
            {
                _loggedSendErrCount++;
                Log($"UDP Send 异常 (pkt=0x{pktType:X2}): {ex.Message}");
            }
        }
    }

    private void SendAck()
    {
        if (_udp == null || _peer == null) return;
        var payload = DumlAckWindow.Encode(_rxType2Seq, _rxType3Seq, _peerAckedTxSeq, _lastTxSeq);
        var hdr = DumlTransportHeader.Encode(0x04, payload.Length, _sessionId, 0);
        var pkt = new byte[hdr.Length + payload.Length];
        Buffer.BlockCopy(hdr, 0, pkt, 0, hdr.Length);
        Buffer.BlockCopy(payload, 0, pkt, hdr.Length, payload.Length);
        try { _udp.Send(pkt, pkt.Length, _peer); } catch { }
    }

    private void ObserveTransport(byte[] data)
    {
        if (!DumlTransportHeader.TryDecode(data, out var hdr)) return;
        if (data.Length >= 10)
        {
            ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8, 2));
            if (ch != 0) _camChannel = ch;
        }
        if (hdr.Sequence != 0)
        {
            if (hdr.PacketType == 0x02) { _rxType2Seq = hdr.Sequence; _seenType2 = true; }
            else if (hdr.PacketType == 0x03) { _rxType3Seq = hdr.Sequence; _seenType3 = true; }
        }
        if (hdr.PacketType == 0x01 && data.Length >= 34)
        {
            ushort s2 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10, 2));
            ushort s3 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18, 2));
            ushort ackTx = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(24, 2));
            if (!_seenType2 && s2 != 0) _rxType2Seq = s2;
            if (!_seenType3 && s3 != 0) _rxType3Seq = s3;
            if (ackTx != 0) _peerAckedTxSeq = ackTx;
        }
    }

    private List<byte[]> RecvAll(int durationMs) => RecvBurst(durationMs, 100);

    private List<byte[]> RecvBurst(int durationMs, int perRecvTimeoutMs)
    {
        var list = new List<byte[]>();
        if (_udp == null) return list;
        long deadline = Stopwatch.GetTimestamp() + (long)(durationMs * (Stopwatch.Frequency / 1000.0));
        _udp.Client.ReceiveTimeout = Math.Max(1, perRecvTimeoutMs);
        var ep = new IPEndPoint(IPAddress.Any, 0);
        while (Stopwatch.GetTimestamp() < deadline && _udp != null)
        {
            try
            {
                var data = _udp.Receive(ref ep);
                if (data.Length > 0 && (_peer == null || ep.Address.Equals(_peer.Address)))
                {
                    ObserveTransport(data);
                    list.Add(data);
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { break; }
            catch { break; }
        }
        return list;
    }

    private void UpdateState(Action<Pocket3WifiTelemetry> mutate)
    {
        Pocket3WifiTelemetry snap;
        lock (_stateLock)
        {
            mutate(_state);
            snap = _state.Snapshot();
        }
        TelemetryUpdated?.Invoke(snap);
    }

    private void Fail(string msg)
    {
        Log($"连接失败: {msg}");
        UpdateState(s => { s.Connected = false; s.StatusMessage = msg; });
        try { _udp?.Close(); _udp?.Dispose(); } catch { }
        _udp = null;
        _peer = null;
        CloseLogFile();
    }

    private void OpenLogFile()
    {
        CloseLogFile();
        try
        {
            var cfgDir = Path.GetDirectoryName(AppSettings.ResolveConfigFile()) ?? AppContext.BaseDirectory;
            var logDir = Path.Combine(cfgDir, "logs");
            Directory.CreateDirectory(logDir);
            PruneOldLogs(logDir);
            _logFilePath = Path.Combine(logDir, $"wifi_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            _logWriter = new StreamWriter(_logFilePath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch { _logWriter = null; }
    }

    private static void PruneOldLogs(string logDir)
    {
        try
        {
            var files = new DirectoryInfo(logDir)
                .GetFiles("wifi_*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxLogFiles - 1);
            foreach (var f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }

    private void CloseLogFile()
    {
        try { _logWriter?.Dispose(); } catch { }
        _logWriter = null;
    }

    public void WriteExternalLog(string msg) => Log(msg);

    /// <summary>
    /// Deletes a single media item on the camera SD card using capture-verified DUML 00/28.
    /// Single-shot only: never auto-retries on timeout to prevent deleting a reused file handle.
    /// </summary>
    public Task<(bool Ok, bool NeedsVerify, string Message)> DeleteMediaAsync(Pocket3MediaItem item)
    {
        if (!_connected)
            return Task.FromResult((false, false, "Pocket Wi-Fi 未连接，无法删除文件"));
        if (!_albumMode)
            return Task.FromResult((false, false, "当前不在回放模式，请先打开或刷新机内相册"));
        if (item.Handle == 0)
            return Task.FromResult((false, false, "未获取到有效文件句柄，已拒绝删除请求"));

        var job = new AlbumJob
        {
            Kind = "delete",
            DeleteHandle = item.Handle,
            FileName = item.FileName,
            DeleteTcs = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        _albumJobs.Enqueue(job);
        Log($"[ALBUM] 已入队删除请求: {item.FileName} handle=0x{item.Handle:X8}");
        return job.DeleteTcs.Task;
    }

    private void ExecuteDeleteOnPump(AlbumJob job, long freq)
    {
        var tcs = job.DeleteTcs!;
        try
        {
            uint ctr = _deleteCounter++;
            var cmd = Pocket3WifiCommands.MediaDeleteRequest(job.DeleteHandle, ctr);
            _deleteReplyPayload = null;
            _waitingDeleteReply = true;
            SendDuml(cmd.CmdSet, cmd.CmdId, cmd.Payload, cmd.ReceiverType, cmd.ReceiverId, cmd.CmdType);
            Log($"[ALBUM] TX {cmd.Label} pl={Convert.ToHexString(cmd.Payload)}");

            long deadline = Stopwatch.GetTimestamp() + freq * 10; // camera can take up to ~7s
            long nextBeat = Stopwatch.GetTimestamp() + (long)(freq * 0.9);
            while (_running && Stopwatch.GetTimestamp() < deadline && _deleteReplyPayload == null)
            {
                var rx = RecvBurst(80, 15);
                long now = Stopwatch.GetTimestamp();
                ProcessInbound(rx, now);
                SendAck();
                if (now >= nextBeat)
                {
                    SendDuml(0x00, 0x88, DjiPayloads.AppPresence, receiverType: 0x08, receiverId: 1, cmdType: 2);
                    nextBeat = now + (long)(freq * 0.9);
                }
            }

            var reply = _deleteReplyPayload;
            if (reply == null)
            {
                Log($"[ALBUM] DELETE 10s 未收到应答（禁止自动重发）: {job.FileName} handle=0x{job.DeleteHandle:X8}");
                tcs.TrySetResult((false, true, "10 秒内未收到删除应答（操作可能已生效，未自动重发），正在刷新列表核对…"));
                return;
            }

            ushort status = reply.Length >= 2
                ? BinaryPrimitives.ReadUInt16LittleEndian(reply.AsSpan(0, 2))
                : (reply.Length == 1 ? reply[0] : (ushort)0xFFFF);
            if (status == 0x0000)
            {
                Log($"[ALBUM] DELETE 成功 (0x0000): {job.FileName} handle=0x{job.DeleteHandle:X8}");
                tcs.TrySetResult((true, false, $"已从 SD 卡删除：{job.FileName}"));
            }
            else if (status == 0x00D6)
            {
                Log($"[ALBUM] DELETE 返回句柄不存在 (0x00D6): {job.FileName} handle=0x{job.DeleteHandle:X8}");
                tcs.TrySetResult((false, true, "相机返回句柄不存在 (0x00D6)，正在刷新列表核对…"));
            }
            else
            {
                Log($"[ALBUM] DELETE 失败 (0x{status:X4}): {job.FileName} handle=0x{job.DeleteHandle:X8}");
                tcs.TrySetResult((false, false, $"删除失败，相机返回 0x{status:X4}"));
            }
        }
        catch (Exception ex)
        {
            Log($"[ALBUM] DELETE 异常: {ex.Message}");
            tcs.TrySetResult((false, false, $"删除异常：{ex.Message}"));
        }
        finally
        {
            _waitingDeleteReply = false;
            _deleteReplyPayload = null;
        }
    }

    private void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
        lock (_logLock)
        {
            _recentLogs.Add(line);
            if (_recentLogs.Count > 240) _recentLogs.RemoveAt(0);
            try { _logWriter?.WriteLine(line); } catch { }
        }
        LogAdded?.Invoke(line);
    }

    public void Dispose()
    {
        Disconnect(fast: true);
        _media.Dispose();
    }
}
