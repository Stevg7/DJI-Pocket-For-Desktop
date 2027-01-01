using System.Buffers.Binary;
using System.Text;

namespace OsmoMimo.Core.Hardware.Wifi;

public sealed record Pocket3WifiCommand(
    byte CmdSet,
    byte CmdId,
    byte[] Payload,
    byte ReceiverType = 0x01,
    byte ReceiverId = 0,
    byte CmdType = 2,
    string Label = "");

public sealed class Pocket3WifiTelemetry
{
    public bool Connected { get; set; }
    public string StatusMessage { get; set; } = "未连接";
    public string Endpoint { get; set; } = "";

    // Gimbal (04/05)
    public bool HasGimbal { get; set; }
    public double PitchDeg { get; set; }
    public double RollDeg { get; set; }
    public double YawDeg { get; set; }
    public double YawContinuousDeg { get; set; }
    public byte? GimbalModeByte { get; set; }
    public byte? GimbalLimitFlags { get; set; }
    public bool GimbalLocked { get; set; }

    // Battery (0D/02)
    public int? BatteryPercent { get; set; }
    public bool? BatteryCharging { get; set; }

    // Camera status (02/80 + 02/DC)
    public bool? Recording { get; set; }
    public bool RecordingTransition { get; set; }
    public bool InPlaybackMode { get; set; }
    public ushort? PhotosRemaining { get; set; }
    public byte? ShootingModeCode { get; set; }
    public uint? StorageTotalMiB { get; set; }
    public uint? StorageFreeMiB { get; set; }
    public ushort? RemainRecordSec { get; set; }
    public ushort? ElapsedRecordSec { get; set; }

    // 00/99 Named property readbacks
    public string? ExposureMode { get; set; }     // AUTO | MANUAL
    public int? EvThirdStops { get; set; }        // -9..+9
    public uint? EffectiveIso { get; set; }
    public string? ColorProfile { get; set; }     // NORMAL | HLG | D_LOG_M
    public string? WhiteBalance { get; set; }     // AUTO | 5600K
    public string? FocusMode { get; set; }        // AF_S | AF_C
    public ushort? ZoomMinPos { get; set; }       // cam_lens_state[10..11] (e.g. 217 = 1.0x)
    public ushort? ZoomMaxPos { get; set; }       // cam_lens_state[12..13] (e.g. 868 = 4.0x at 1080p)
    public ushort? ZoomCurrentPos { get; set; }   // cam_lens_state[14..15]
    public double? ZoomFactor => (ZoomMinPos is > 0 && ZoomCurrentPos.HasValue)
        ? Math.Clamp(ZoomCurrentPos.Value / (double)ZoomMinPos.Value, 1.0, 8.0) : null;
    public double MaxZoomFactor => (ZoomMinPos is > 0 && ZoomMaxPos.HasValue && ZoomMaxPos.Value >= ZoomMinPos.Value)
        ? Math.Clamp(ZoomMaxPos.Value / (double)ZoomMinPos.Value, 1.0, 8.0) : 4.0;
    public bool? ProModeEnabled { get; set; }
    public byte? IsoMaxCode { get; set; }         // 02/8E 0x000F
    public string? AudioChannelMode { get; set; } // mono | stereo (02/8E 0x0020)
    public bool? ProductShowcaseEnabled { get; set; } // 02/8E 0x003B
    public string? RawShutterParamHex { get; set; }   // 00/99 shutter_param raw hex
    public string? EffectiveShutter { get; set; }     // decoded from cam_expo_param[20..23]
    public int? EffectiveShutterOptionIndex { get; set; } // index in Pocket3WifiCommands.ShutterOptions
    public string? VideoResolution { get; set; }
    public byte? VideoResolutionCode { get; set; }
    public string? VideoFrameRate { get; set; }
    public byte? VideoFrameRateCode { get; set; }
    public string? VideoCompression { get; set; }
    public string? SensorOrientation { get; set; } // 横屏 | 竖屏

    // Photo / Lapse / Motionlapse / Pano / Smart gimbal mode readbacks (00/99)
    public string? PhotoFrame { get; set; }
    public string? PhotoFormat { get; set; }
    public byte? PhotoCountdownSec { get; set; }
    public string? TimelapseOutput { get; set; }
    public ushort? TimelapseIntervalTenths { get; set; }
    public uint? TimelapseDurationSec { get; set; }
    public ushort? HyperlapseSpeed { get; set; }
    public string? MotionlapseDirection { get; set; }
    public byte? MotionlapseWaypointCount { get; set; }
    public bool? MotionlapsePreviewActive { get; set; }
    public string? PanoramaType { get; set; }
    public string? PanoramaFormat { get; set; }
    public string? SmartGimbalModeHex { get; set; }

    // Camera capability tables (00/99 camcap_*)
    public (byte ResCode, byte FpsCode, byte Flags)[]? SupportedVideoFormats { get; set; }
    public string? RawVideoCapHex { get; set; }

    // ActiveTrack (02/89 live box push + 02/A5 state)
    public bool HasActiveTrackBox { get; set; }
    public float TrackCx { get; set; }
    public float TrackCy { get; set; }
    public float TrackW { get; set; }
    public float TrackH { get; set; }
    public byte TrackType { get; set; }
    public string ActiveTrackState { get; set; } = "--";

    // Diagnostics
    public int HeartbeatAgeMs { get; set; } = -1;
    public int TxLagSlots { get; set; }
    public int VideoPackets { get; set; }
    public int VideoFramesDecoded { get; set; }
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }
    public double VideoBitrateMbps { get; set; }
    public string LogFilePath { get; set; } = "";

    public Pocket3WifiTelemetry Snapshot() => (Pocket3WifiTelemetry)MemberwiseClone();
}

/// <summary>
/// Hardware-verified Pocket 3 DUML commands (camera settings, readback bus, gimbal, live view)
/// plus clearly marked experimental probes for focus area (02/30), spot metering (02/32), and tracking (02/A6).
/// </summary>
public static class Pocket3WifiCommands
{
    public const ushort NeutralStick = 1024;

    public static readonly string[] CoreReadbackProperties =
    {
        "cam_video_param_v2",
        "cam_sensor_aspect_ratio",
        "cam_image_effect",
        "cam_expo_param",
        "cam_lens_state",
        "cam_photo_param",
        "cam_lapse_param",
        "cam_pano_params",
        "cam_motionlapse_params",
        "cam_smart_gimbal_mode",
        "shutter_param",
        "camcap_video_format",
        "camcap_countdown",
        "camcap_slowmotion_ratio",
        "camcap_zoom",
    };

    public static readonly (string Label, byte Code)[] ShootingModeOptions =
    {
        ("视频", 0x01),
        ("拍照", 0x05),
        ("慢动作", 0x00),
        ("低光", 0x28),
        ("延时", 0x02),
        ("移动延时", 0x0A),
        ("轨迹延时", 0x18),
        ("全景", 0x0C),
    };

    public static readonly (string Label, byte Code)[] VideoResolutionOptions =
    {
        ("1080p", 0x0A),
        ("2.7K", 0x2D),
        ("4K", 0x10),
        ("9:16 1080p", 0x42),
        ("9:16 2.7K", 0x43),
        ("9:16 3K", 0x6C),
        ("1:1 1080p", 0x69),
        ("1:1 2160p", 0x6A),
        ("1:1 3K", 0x6B),
    };

    public static readonly (string Label, byte Code)[] VideoFrameRateOptions =
    {
        ("24fps", 0x01),
        ("25fps", 0x02),
        ("30fps", 0x03),
        ("48fps", 0x04),
        ("50fps", 0x05),
        ("60fps", 0x06),
        ("120fps", 0x07),
        ("240fps", 0x08),
    };

    public static readonly (string Label, byte Code)[] IsoOptions =
    {
        ("Auto", 0x00), ("50", 0x02), ("100", 0x03), ("200", 0x04),
        ("400", 0x05), ("800", 0x06), ("1600", 0x07), ("3200", 0x08), ("6400", 0x09),
    };

    public static readonly (string Label, byte Code)[] IsoMaxOptions =
    {
        ("100", 0x01), ("200", 0x02), ("400", 0x03), ("800", 0x04),
        ("1600", 0x05), ("3200", 0x06), ("6400", 0x07),
    };

    public static readonly (string Label, byte[] Payload)[] ShutterOptions = BuildShutterOptions();

    private static (string Label, byte[] Payload)[] BuildShutterOptions()
    {
        var list = new List<(string, byte[])>
        {
            ("1\"",     new byte[] { 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x40 }),
            ("1/1.25", new byte[] { 0x01, 0x01, 0x80, 0x19, 0x00, 0x00, 0x40 }),
            ("1/1.67", new byte[] { 0x01, 0x01, 0x80, 0x43, 0x00, 0x00, 0x40 }),
            ("1/2",    MakeRecipShutter(2)),
            ("1/2.5",  new byte[] { 0x01, 0x02, 0x80, 0x05, 0x00, 0x00, 0x40 }),
            ("1/3",    MakeRecipShutter(3)),
            ("1/4",    MakeRecipShutter(4)),
            ("1/5",    MakeRecipShutter(5)),
            ("1/6.25", new byte[] { 0x01, 0x06, 0x80, 0x19, 0x00, 0x00, 0x40 }),
            ("1/8",    MakeRecipShutter(8)),
            ("1/10",   MakeRecipShutter(10)),
            ("1/12.5", new byte[] { 0x01, 0x0C, 0x80, 0x05, 0x00, 0x00, 0x40 }),
        };
        int[] denoms = { 15, 20, 25, 30, 40, 50, 60, 80, 100, 120, 160, 200, 240, 320, 400, 500, 640, 800, 1000, 1250, 1600, 2000, 2500, 3200, 4000, 5000, 6400, 8000 };
        foreach (int d in denoms) list.Add(($"1/{d}", MakeRecipShutter(d)));
        return list.ToArray();
    }

    private static byte[] MakeRecipShutter(int denom)
    {
        int enc = 0x8000 | denom;
        return new byte[] { 0x01, (byte)(enc & 0xFF), (byte)((enc >> 8) & 0xFF), 0x00, 0x00, 0x00, 0x40 };
    }

    // ---- Camera writers (cmdSet = 0x02, App -> Camera 0x01/0, cmdType = 2) ----
    public static Pocket3WifiCommand Record(bool start) => new(0x02, 0x02, new byte[] { (byte)(start ? 0x01 : 0x00) }, Label: start ? "录像开始 02/02 01" : "录像停止 02/02 00");
    public static Pocket3WifiCommand ShootPhoto() => new(0x02, 0x01, new byte[] { 0x01 }, Label: "拍照 02/01 01");
    public static Pocket3WifiCommand ExposureMode(bool manual) => new(0x02, 0x1E, new byte[] { (byte)(manual ? 0x04 : 0x01), 0x00 }, Label: manual ? "曝光=手动 M" : "曝光=自动 AUTO");
    public static Pocket3WifiCommand ManualIso(byte code, string label = "") => new(0x02, 0x2A, new byte[] { code }, Label: $"ISO {label} (0x{code:X2})");
    public static Pocket3WifiCommand IsoMax(byte code, string label = "") => KeyedParam(0x000F, new byte[] { code }, $"ISO MAX {label}");
    public static Pocket3WifiCommand Shutter(byte[] payload, string label = "") => new(0x02, 0x28, payload, Label: $"快门 {label}");
    public static Pocket3WifiCommand AutoEv(int thirdStops)
    {
        int clamped = Math.Clamp(thirdStops, -9, 9);
        return new Pocket3WifiCommand(0x02, 0x2E, new byte[] { (byte)(0x10 + clamped) }, Label: $"EV {clamped / 3.0:+0.0;-0.0;0.0}");
    }
    public static Pocket3WifiCommand WhiteBalanceAuto() => new(0x02, 0x2C, new byte[5], Label: "白平衡 AWB");
    public static Pocket3WifiCommand WhiteBalanceKelvin(int kelvin)
    {
        int k = Math.Clamp((int)Math.Round(kelvin / 100.0) * 100, 2000, 10000);
        return new Pocket3WifiCommand(0x02, 0x2C, new byte[] { 0x06, (byte)(k / 100), 0, 0, 0 }, Label: $"白平衡 {k}K");
    }
    public static Pocket3WifiCommand ColorProfile(byte code, string label) => new(0x02, 0x42, new byte[] { code }, Label: $"色彩 {label}");
    public static Pocket3WifiCommand FocusMode(bool continuous) => new(0x02, 0x24, new byte[] { (byte)(continuous ? 0x02 : 0x01) }, Label: continuous ? "对焦 AF-C" : "对焦 AF-S");
    /// <summary>Absolute digital zoom via 02/B8 (dji_camera_set_control_zoom_req): 0A 4E &lt;pos:u16-LE&gt;.</summary>
    public static Pocket3WifiCommand SetZoomAbsolute(ushort position, double displayFactor = 1.0)
    {
        var p = new byte[4];
        p[0] = 0x0A;
        p[1] = 0x4E;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2, 2), position);
        return new Pocket3WifiCommand(0x02, 0xB8, p, ReceiverType: 0x01, ReceiverId: 0, CmdType: 2,
            Label: $"变焦 {displayFactor:F2}× (02/B8 pos={position})");
    }
    /// <summary>Relative continuous zoom via 02/B8: 01 &lt;rate:u8&gt; &lt;dir:u8&gt; 00 (dir: 0x01 in, 0x00 out).</summary>
    public static Pocket3WifiCommand SetZoomRelative(bool zoomIn, byte rate = 0x4B) =>
        new(0x02, 0xB8, new byte[] { 0x01, rate, (byte)(zoomIn ? 0x01 : 0x00), 0x00 },
            ReceiverType: 0x01, ReceiverId: 0, CmdType: 2, Label: zoomIn ? "持续放大 02/B8" : "持续缩小 02/B8");
    public static Pocket3WifiCommand StopZoom() =>
        new(0x02, 0xB8, new byte[] { 0xFF, 0x00, 0x00, 0x00 },
            ReceiverType: 0x01, ReceiverId: 0, CmdType: 2, Label: "停止变焦 02/B8");
    public static Pocket3WifiCommand VideoCompression(bool hevc) => new(0x02, 0xAB, new byte[] { (byte)(hevc ? 0x01 : 0x00), 0x00 }, Label: hevc ? "编码 HEVC" : "编码 H.264");
    public static Pocket3WifiCommand ProEnabled(bool enabled) => KeyedParam(0x0000, new byte[] { (byte)(enabled ? 0x01 : 0x00) }, enabled ? "Pro 开" : "Pro 关");
    public static Pocket3WifiCommand QueryKeyedParam(ushort pid, string label) =>
        new(0x02, 0x8E, new byte[] { 0x00, 0x01, (byte)(pid & 0xFF), (byte)(pid >> 8) }, Label: $"查询 {label} (02/8E 0x{pid:X4})");
    public static Pocket3WifiCommand ProductShowcase(bool enabled) => KeyedParam(0x003B, new byte[] { 0x01, (byte)(enabled ? 0x01 : 0x00) }, enabled ? "展示模式 开" : "展示模式 关");
    public static Pocket3WifiCommand AudioChannel(bool stereo) => KeyedParam(0x0020, new byte[] { (byte)(stereo ? 0x02 : 0x01) }, stereo ? "音频 立体声" : "音频 单声道");

    // ---- Shooting mode (02/E1) & video format (02/18) ----
    /// <summary>Sets shooting mode via 02/E1 (dji_camera_set_set_mode_profile_req). Only sparse confirmed codes should be passed.</summary>
    public static Pocket3WifiCommand SetShootingMode(byte code) =>
        new(0x02, 0xE1, new byte[] { code }, Label: $"切换模式 {ShootingModeName(code)} 02/E1 {code:X2}");

    /// <summary>Photo aspect ratio via 02/12 (dji_camera_set_camera_photo_size_req): 00 01 = 16:9, 00 03 = 1:1.</summary>
    public static Pocket3WifiCommand SetPhotoAspect(bool square) =>
        new(0x02, 0x12, new byte[] { 0x00, (byte)(square ? 0x03 : 0x01) }, Label: square ? "拍照画幅 1:1 (02/12)" : "拍照画幅 16:9 (02/12)");

    /// <summary>Photo storage format via 02/16 (dji_camera_set_camera_photo_storage_format_req): 01 = JPEG, 02 = JPEG+RAW.</summary>
    public static Pocket3WifiCommand SetPhotoFormat(bool jpegPlusRaw) =>
        new(0x02, 0x16, new byte[] { (byte)(jpegPlusRaw ? 0x02 : 0x01) }, Label: jpegPlusRaw ? "拍照格式 JPEG+RAW (02/16)" : "拍照格式 JPEG (02/16)");

    /// <summary>Panorama type via 02/6E (dji_camera_set_pano_mode_req): 05 = 180°, 07 = 3×3.</summary>
    public static Pocket3WifiCommand SetPanoType(bool grid3x3) =>
        new(0x02, 0x6E, new byte[] { (byte)(grid3x3 ? 0x07 : 0x05) }, Label: grid3x3 ? "全景类型 3×3 (02/6E)" : "全景类型 180° (02/6E)");

    /// <summary>Motionlapse direction via 02/8E PID 0x0037: 00 = Custom, 01 = L→R, 02 = R→L.</summary>
    public static Pocket3WifiCommand SetMotionlapseDirection(byte dir) =>
        KeyedParam(0x0037, new byte[] { dir }, dir switch { 0x01 => "轨迹方向 左→右", 0x02 => "轨迹方向 右→左", _ => "轨迹方向 自定义" });

    /// <summary>Photo self-timer / countdown via 02/4A (6 bytes): 00 01 &lt;sec:u16-LE&gt; &lt;ms:u16-LE&gt;.</summary>
    public static Pocket3WifiCommand SetPhotoCountdown(byte seconds)
    {
        var p = new byte[6];
        p[0] = 0x00;
        p[1] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2, 2), seconds);
        return new Pocket3WifiCommand(0x02, 0x4A, p, ReceiverType: 0x01, ReceiverId: 0, CmdType: 2,
            Label: seconds > 0 ? $"机内倒计时 {seconds}s (02/4A)" : "机内倒计时 关 (02/4A)");
    }

    /// <summary>Sets video format via 02/18: [res][fps][00][slowMo][00]. Use slowMo=0x04 (4x/120fps) or 0x08 (8x/240fps) in Slow Motion mode.</summary>
    public static Pocket3WifiCommand SetVideoFormat(byte resCode, byte fpsCode, byte slowMo = 0x00, string label = "") =>
        new(0x02, 0x18, new byte[] { resCode, fpsCode, 0x00, slowMo, 0x00 },
            Label: string.IsNullOrEmpty(label) ? $"视频规格 02/18 res={resCode:X2} fps={fpsCode:X2} sm={slowMo:X2}" : $"视频规格 {label}");

    // ---- Playback mode & media manifest (02/0C, 01/01, 00/26) ----
    public static readonly byte[] PlaybackPreludePayload = { 0x03, 0, 0, 0, 0, 0x04, 0, 0, 0, 0x07, 0x01 };
    public static readonly byte[] PlaybackEnterPayload   = { 0x00, 0, 0, 0, 0, 0x04, 0, 0, 0, 0x04, 0x01 };

    public static Pocket3WifiCommand PlaybackLegacyEnter() => new(0x02, 0x0C, new byte[] { 0x01, 0x01, 0x00, 0x01 }, Label: "进入回放 02/0C");
    public static Pocket3WifiCommand PlaybackLegacyExit()  => new(0x02, 0x0C, new byte[] { 0x01, 0x01, 0x00, 0x00 }, Label: "退出回放 02/0C");

    /// <summary>Media list query 00/26 (counter=1 SD, counter=2 internal; cursor=0x00000001 newest SD, 0x40000001 newest internal).</summary>
    public static Pocket3WifiCommand MediaListRequest(byte counter, uint cursor, byte pageSize = 45)
    {
        var p = Convert.FromHexString("4A002A10010000000000010000002D000D0100FFFFFFFFFFFFFFFF000100000000000000000000000000");
        p[4] = counter;
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(10, 4), cursor);
        p[14] = pageSize;
        return new Pocket3WifiCommand(0x00, 0x26, p, Label: $"相册列表 00/26 ctr={counter} cur=0x{cursor:X8}");
    }

    public static Pocket3WifiCommand MediaListProceed(byte counter)
    {
        var p = Convert.FromHexString("4A020F100100000000000000000000");
        p[4] = counter;
        return new Pocket3WifiCommand(0x00, 0x26, p, Label: $"相册继续 00/26 4A02 ctr={counter}");
    }

    public static Pocket3WifiCommand MediaListRelease(byte counter)
    {
        var p = Convert.FromHexString("4A040E1001000000000001000000");
        p[4] = counter;
        return new Pocket3WifiCommand(0x00, 0x26, p, Label: $"相册释放 00/26 4A04 ctr={counter}");
    }

    /// <summary>
    /// Delete a single media file by manifest handle (DUML 00/28, 18 bytes):
    /// 01 &lt;handle:u32-LE&gt; &lt;counter:u32-LE&gt; 00 01 00 00 00 01 01 00 00.
    /// Capture-verified payload (reply 0000 = OK, 00D6 = no such handle). Never auto-retry on timeout.
    /// </summary>
    public static Pocket3WifiCommand MediaDeleteRequest(uint handle, uint counter)
    {
        var p = new byte[18];
        p[0] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(1, 4), handle);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(5, 4), counter);
        p[9] = 0x00;
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(10, 4), 1u);
        p[14] = 0x01;
        p[15] = 0x01;
        p[16] = 0x00;
        p[17] = 0x00;
        return new Pocket3WifiCommand(0x00, 0x28, p, ReceiverType: 0x01, ReceiverId: 0, CmdType: 2,
            Label: $"删除文件 00/28 handle=0x{handle:X8} ctr={counter}");
    }

    public static Pocket3WifiCommand KeyedParam(ushort pid, byte[] value, string label)
    {
        var p = new byte[5 + value.Length];
        p[0] = 0x01;
        p[1] = 0x01;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2, 2), pid);
        p[4] = (byte)value.Length;
        value.CopyTo(p, 5);
        return new Pocket3WifiCommand(0x02, 0x8E, p, Label: $"{label} (02/8E 0x{pid:X4})");
    }

    // ---- Touch AF / Spot Metering / ActiveTrack (02/30, 02/32, 02/A6, 02/A5) ----
    /// <summary>Touch autofocus 02/30 (21 bytes): &lt;x:f32-LE&gt; &lt;y:f32-LE&gt; + 13 zero bytes. Pocket 3 replied pl=00 (11/11).</summary>
    public static Pocket3WifiCommand FocusAreaProbe(double normX, double normY)
    {
        var p = new byte[21];
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(0, 4), (float)Math.Clamp(normX, 0, 1));
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(4, 4), (float)Math.Clamp(normY, 0, 1));
        return new Pocket3WifiCommand(0x02, 0x30, p, Label: $"点选对焦 02/30 ({normX:F2},{normY:F2})");
    }

    /// <summary>Spot focus area 02/32 (dji_camera_set_spot_focus_area_req, 20 bytes): 12x8 grid index &lt;idx:u8&gt; (0..95) + 19 zero bytes.</summary>
    public static Pocket3WifiCommand SpotMeteringProbe(double normX, double normY)
    {
        int col = Math.Clamp((int)Math.Round(Math.Clamp(normX, 0, 1) * 11.0), 0, 11);
        int row = Math.Clamp((int)Math.Round(Math.Clamp(normY, 0, 1) * 7.0), 0, 7);
        byte idx = (byte)(row * 12 + col);
        var p = new byte[20];
        p[0] = idx;
        return new Pocket3WifiCommand(0x02, 0x32, p, Label: $"区域对焦 02/32 网格({col},{row}) idx={idx}");
    }

    /// <summary>
    /// ActiveTrack start 02/A6 (21 bytes): 01 &lt;targetType:u8&gt; 00 &lt;subMode:u8&gt; &lt;id:u8&gt; &lt;cx,cy,w,h:f32-LE&gt;.
    /// Hardware-verified on Pocket 3 (fw 01.07.05.01):
    /// targetType (byte[1]): 0x00 = Smart/Object (02/89 b0=0x00), 0x01 = Face (02/89 b0=0x01), 0x02 = Smart/Object.
    /// </summary>
    public static Pocket3WifiCommand ActiveTrackStart(double cx, double cy, double w, double h, byte trackId = 1, byte targetType = 0x00, byte subMode = 0x02)
    {
        var p = new byte[21];
        p[0] = 0x01;
        p[1] = targetType;
        p[2] = 0x00;
        p[3] = subMode;
        p[4] = trackId;
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(5, 4), (float)Math.Clamp(cx, 0, 1));
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(9, 4), (float)Math.Clamp(cy, 0, 1));
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(13, 4), (float)Math.Clamp(w, 0.02, 1));
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(17, 4), (float)Math.Clamp(h, 0.02, 1));
        string typeName = targetType == 0x01 ? "人脸" : $"智能(0x{targetType:X2})";
        return new Pocket3WifiCommand(0x02, 0xA6, p, Label: $"机内{typeName}跟随 02/A6 t=0x{targetType:X2} m=0x{subMode:X2} id={trackId} ({cx:F2},{cy:F2},{w:F2}x{h:F2})");
    }

    /// <summary>ActiveTrack stop 02/A6 (21 zero bytes).</summary>
    public static Pocket3WifiCommand ActiveTrackStop() =>
        new(0x02, 0xA6, new byte[21], Label: "机内跟随停止 02/A6 (00x21)");

    /// <summary>ActiveTrack state poll 02/A5 [00]. Replies: 03=standby, 00 01=active, 02=stopped.</summary>
    public static Pocket3WifiCommand ActiveTrackPoll() =>
        new(0x02, 0xA5, new byte[] { 0x00 }, Label: "机内跟随状态 02/A5");

    public static Pocket3WifiCommand TrackingBoxProbe(double cx, double cy, double w, double h, byte trackId = 1) =>
        ActiveTrackStart(cx, cy, w, h, trackId);

    // ---- Gimbal commands (NEVER use unsafe 04/14!) ----
    public static byte[] GimbalVelocityPayload(ushort pitch, ushort yaw)
    {
        var b = new byte[10];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0, 2), pitch);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4, 2), yaw);
        b[7] = 0x80;
        b[8] = 0x22;
        return b;
    }

    public static Pocket3WifiCommand GimbalRecenter() => new(0x04, 0x4C, new byte[] { 0xFE, 0x08 }, ReceiverType: 0x04, ReceiverId: 0, CmdType: 2, Label: "云台回中 04/4C FE08");
    public static Pocket3WifiCommand GimbalSelfieFlip() => new(0x04, 0x4C, new byte[] { 0xFE, 0x09 }, ReceiverType: 0x04, ReceiverId: 0, CmdType: 2, Label: "云台自拍翻转 04/4C FE09");
    public static Pocket3WifiCommand GimbalLock(bool locked) => new(0x04, 0x4C, new byte[] { (byte)(locked ? 0x00 : 0x01), 0x00 }, ReceiverType: 0x04, ReceiverId: 0, CmdType: 2, Label: locked ? "云台锁定 04/4C 0000" : "云台跟随 04/4C 0100");

    // ---- Live view commands (NEVER send unsafe playback payload!) ----
    private static readonly byte[] LiveStartPayload = { 0x01, 0, 0, 0, 0, 0x04, 0, 0, 0, 0x05, 0x01 };
    private static readonly byte[] LiveIdlePayload  = { 0x00, 0, 0, 0, 0, 0x04, 0, 0, 0, 0x04, 0x01 };
    private static readonly byte[] LiveA8Payload    = { 0x00, 0x04, 0x02, 0, 0, 0, 0, 0, 0, 0 };

    public static List<(Pocket3WifiCommand Cmd, int DelayMs)> LiveViewStartupSequence()
    {
        var start = new Pocket3WifiCommand(0x01, 0x01, LiveStartPayload, ReceiverType: 0x01, ReceiverId: 0, CmdType: 0, Label: "LV START");
        var idle  = new Pocket3WifiCommand(0x01, 0x01, LiveIdlePayload,  ReceiverType: 0x01, ReceiverId: 0, CmdType: 0, Label: "LV IDLE");
        var a8    = new Pocket3WifiCommand(0x09, 0xA8, LiveA8Payload,    ReceiverType: 0x01, ReceiverId: 2, CmdType: 2, Label: "LV A8");
        var seq = new List<(Pocket3WifiCommand, int)>
        {
            (start, 1), (a8, 1), (start, 1), (a8, 1),
        };
        for (int i = 0; i < 5; i++) seq.Add((start, 2));
        for (int i = 0; i < 4; i++) seq.Add((idle, 2));
        return seq;
    }

    public static List<(Pocket3WifiCommand Cmd, int DelayMs)> LiveViewShutdownSequence()
    {
        var idle = new Pocket3WifiCommand(0x01, 0x01, LiveIdlePayload, ReceiverType: 0x01, ReceiverId: 0, CmdType: 0, Label: "LV IDLE");
        var seq = new List<(Pocket3WifiCommand, int)>();
        for (int i = 0; i < 8; i++) seq.Add((idle, 3));
        return seq;
    }

    // ---- 00/99 Property bus ----
    public static Pocket3WifiCommand SubscribeProperty(string name, uint txId)
    {
        var nb = Encoding.ASCII.GetBytes(name);
        var p = new byte[19 + nb.Length];
        p[0] = 0x02; p[1] = 0x02;
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4, 4), txId);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(11, 2), (ushort)(nb.Length + 6));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(13, 2), (ushort)nb.Length);
        nb.CopyTo(p, 15);
        return new Pocket3WifiCommand(0x00, 0x99, p, ReceiverType: 0x08, ReceiverId: 1, CmdType: 2, Label: $"订阅 {name}");
    }

    public static bool TryParsePropertyPush(byte[] payload, out string name, out byte[] value)
    {
        name = "";
        value = Array.Empty<byte>();
        if (payload.Length < 23 || payload[0] != 0x02 || payload[1] != 0x06 || payload[2] != 0 || payload[3] != 0)
            return false;
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(13, 2));
        int nameStart = 15;
        int nameEnd = nameStart + nameLen;
        if (nameLen <= 0 || nameEnd + 8 > payload.Length) return false;
        for (int i = nameStart; i < nameEnd; i++)
            if ((payload[i] & 0x80) != 0) return false;
        name = Encoding.ASCII.GetString(payload, nameStart, nameLen);
        int valLenOff = nameEnd + 6;
        int valLen = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(valLenOff, 2));
        int valStart = valLenOff + 2;
        if (valStart + valLen > payload.Length) return false;
        value = payload.AsSpan(valStart, valLen).ToArray();
        return true;
    }

    public static void ApplyProperty(Pocket3WifiTelemetry t, string name, byte[] v)
    {
        switch (name)
        {
            case "cam_video_param_v2" when v.Length >= 9:
                t.VideoResolutionCode = v[0];
                t.VideoResolution = VideoResolutionName(v[0]);
                t.VideoFrameRateCode = v[1];
                t.VideoFrameRate = VideoFrameRateName(v[1]);
                t.VideoCompression = v[8] switch { 0x00 => "H.264", 0x01 => "HEVC", _ => $"0x{v[8]:X2}" };
                break;
            case "cam_sensor_aspect_ratio" when v.Length >= 1:
                t.SensorOrientation = v[0] switch { 0x00 => "横屏", 0x01 => "竖屏", _ => $"0x{v[0]:X2}" };
                break;
            case "cam_image_effect" when v.Length >= 6:
                t.ColorProfile = v[2] switch { 0x00 => "Normal", 0x3C => "HLG", 0x3D => "D-Log M", _ => $"0x{v[2]:X2}" };
                t.WhiteBalance = v[4] switch { 0x00 => "AWB", 0x06 => $"{v[5] * 100}K", _ => $"0x{v[4]:X2}" };
                break;
            case "cam_expo_param" when v.Length >= 20:
                t.ExposureMode = v[7] switch { 0x01 => "AUTO", 0x04 => "MANUAL", _ => $"0x{v[7]:X2}" };
                if (v[6] is >= 0x07 and <= 0x19) t.EvThirdStops = v[6] - 0x10;
                t.EffectiveIso = BinaryPrimitives.ReadUInt32LittleEndian(v.AsSpan(16, 4));
                if (v.Length >= 24)
                {
                    var (shutterLbl, shutterIdx) = DecodeShutterField(v.AsSpan(20, 4));
                    t.EffectiveShutter = shutterLbl;
                    t.EffectiveShutterOptionIndex = shutterIdx;
                }
                break;
            case "cam_lens_state" when v.Length >= 1:
                t.FocusMode = v[0] switch { 0xB1 => "AF-S", 0xB2 => "AF-C", _ => $"0x{v[0]:X2}" };
                if (v.Length >= 16)
                {
                    ushort zMin = BinaryPrimitives.ReadUInt16LittleEndian(v.AsSpan(10, 2));
                    ushort zMax = BinaryPrimitives.ReadUInt16LittleEndian(v.AsSpan(12, 2));
                    ushort zCur = BinaryPrimitives.ReadUInt16LittleEndian(v.AsSpan(14, 2));
                    if (zMin > 0 && zMax >= zMin && zCur >= zMin && zCur <= zMax * 2)
                    {
                        t.ZoomMinPos = zMin;
                        t.ZoomMaxPos = zMax;
                        t.ZoomCurrentPos = zCur;
                    }
                }
                break;
            case "cam_photo_param" when v.Length >= 13:
                t.PhotoFrame = v[1] switch { 0x01 => "16:9", 0x03 => "1:1", _ => $"0x{v[1]:X2}" };
                t.PhotoFormat = v[3] switch { 0x01 => "JPEG", 0x02 => "JPEG+RAW", _ => $"0x{v[3]:X2}" };
                t.PhotoCountdownSec = v[7];
                break;
            case "cam_lapse_param" when v.Length >= 21:
                t.TimelapseOutput = v[0] switch { 0x00 => "视频", 0x02 => "JPEG+视频", 0x03 => "RAW+视频", _ => $"0x{v[0]:X2}" };
                t.TimelapseIntervalTenths = BinaryPrimitives.ReadUInt16LittleEndian(v.AsSpan(1, 2));
                t.TimelapseDurationSec = BinaryPrimitives.ReadUInt32LittleEndian(v.AsSpan(5, 4));
                ushort spA = BinaryPrimitives.ReadUInt16LittleEndian(v.AsSpan(9, 2));
                ushort spB = BinaryPrimitives.ReadUInt16LittleEndian(v.AsSpan(11, 2));
                t.HyperlapseSpeed = (spA == spB && spA is 0 or 2 or 5 or 10 or 15 or 30) ? spA : null;
                break;
            case "cam_motionlapse_params" when v.Length >= 8:
                t.MotionlapseDirection = v[2] switch { 0x00 => "自定义", 0x01 => "左→右", 0x02 => "右→左", _ => $"0x{v[2]:X2}" };
                t.MotionlapsePreviewActive = v[3] == 0x80;
                t.MotionlapseWaypointCount = (v[2] == 0x00 && v[7] <= 4) ? v[7] : null;
                break;
            case "cam_pano_params" when v.Length >= 3:
                t.PanoramaType = v[0] switch { 0x05 => "180°", 0x07 => "3×3", _ => $"0x{v[0]:X2}" };
                t.PanoramaFormat = v[1] switch { 0x01 => "RAW", 0x03 => "JPEG", _ => $"0x{v[1]:X2}" };
                break;
            case "cam_smart_gimbal_mode" when v.Length >= 1:
                t.SmartGimbalModeHex = Convert.ToHexString(v);
                break;
            case "shutter_param":
                t.RawShutterParamHex = Convert.ToHexString(v);
                break;
            case "camcap_video_format" when v.Length >= 4:
                t.RawVideoCapHex = Convert.ToHexString(v);
                if (v[0] == 0x01)
                {
                    int count = v[3];
                    if (count > 0 && 4 + count * 3 <= v.Length)
                    {
                        var pairs = new (byte ResCode, byte FpsCode, byte Flags)[count];
                        for (int i = 0; i < count; i++)
                            pairs[i] = (v[4 + i * 3], v[4 + i * 3 + 1], v[4 + i * 3 + 2]);
                        t.SupportedVideoFormats = pairs;
                    }
                }
                break;
        }
    }

    public static string VideoResolutionName(byte code) => code switch
    {
        0x0A => "1080p", 0x2D => "2.7K", 0x10 => "4K",
        0x42 => "9:16 1080p", 0x43 => "9:16 2.7K", 0x6C => "9:16 3K",
        0x69 => "1:1 1080p", 0x6A => "1:1 2160p", 0x6B => "1:1 3K",
        _ => $"0x{code:X2}",
    };

    public static string VideoFrameRateName(byte code) => code switch
    {
        0x01 => "24fps", 0x02 => "25fps", 0x03 => "30fps", 0x04 => "48fps",
        0x05 => "50fps", 0x06 => "60fps", 0x07 => "120fps", 0x08 => "240fps",
        _ => $"0x{code:X2}",
    };

    public static string ShootingModeName(byte? code) => code switch
    {
        0x00 => "慢动作",
        0x01 => "视频",
        0x02 => "延时",
        0x05 => "拍照",
        0x0A => "移动延时",
        0x0C => "全景",
        0x18 => "轨迹延时",
        0x28 => "低光",
        null => "--",
        _ => $"0x{code.Value:X2}",
    };

    /// <summary>Decodes Pocket 3 cam_expo_param[20..23] (matches 02/28 Payload[1..4]).</summary>
    public static (string? Label, int? OptionIndex) DecodeShutterField(ReadOnlySpan<byte> field4)
    {
        if (field4.Length < 4) return (null, null);
        ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(field4.Slice(0, 2));
        ushort sub = BinaryPrimitives.ReadUInt16LittleEndian(field4.Slice(2, 2));
        if (raw == 0 && sub == 0) return (null, null);

        for (int i = 0; i < ShutterOptions.Length; i++)
        {
            var pl = ShutterOptions[i].Payload;
            if (pl.Length >= 5
                && pl[1] == field4[0] && pl[2] == field4[1]
                && pl[3] == field4[2] && pl[4] == field4[3])
            {
                return (ShutterOptions[i].Label, i);
            }
        }

        if ((raw & 0x8000) != 0)
        {
            int denom = raw & 0x7FFF;
            if (denom <= 0) return (null, null);
            return (sub == 0 ? $"1/{denom}" : $"1/{denom}.{sub}", null);
        }
        return (sub == 0 ? $"{raw}\"" : $"{raw}.{sub}\"", null);
    }

    public static string FormatDumlError(byte code) => code switch
    {
        0x00 => "OK",
        0xDF => "当前模式或状态不支持此操作 (0xDF)",
        0xE0 => "相机暂不支持或处于回放/冲突状态 (0xE0)",
        0xE1 => "指令参数长度错误 (0xE1)",
        0xE3 => "当前状态下被相机拒绝 (0xE3)",
        0xE4 => "无效参数或当前模式不允许 (0xE4)",
        _ => $"相机返回错误 (0x{code:X2})",
    };

    public static List<(string Label, byte Code)> GetFallbackVideoResolutions(byte? modeCode)
    {
        if (modeCode is 0x00 or 0x28) // Slow motion / Low light: 16:9 1080p / 2.7K / 4K
            return VideoResolutionOptions.Where(o => o.Code is 0x0A or 0x2D or 0x10).ToList();
        return VideoResolutionOptions.ToList();
    }

    public static List<(string Label, byte Code)> GetFallbackVideoFps(byte resCode, byte? modeCode)
    {
        if (modeCode == 0x00)
        {
            byte[] slowCodes = resCode == 0x0A ? new byte[] { 0x07, 0x08 } : new byte[] { 0x07 };
            return slowCodes.Select(c => (VideoFrameRateName(c), c)).ToList();
        }
        if (modeCode == 0x28)
        {
            return VideoFrameRateOptions.Where(o => o.Code is 0x01 or 0x02 or 0x03).ToList();
        }
        return VideoFrameRateOptions.Where(o => o.Code <= 0x06).ToList();
    }
}
