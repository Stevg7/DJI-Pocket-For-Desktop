using System.Text.Json;
using System.Text.Json.Serialization;

namespace OsmoMimo.Core.Models;

public sealed class GimbalPreset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "Preset";

    [JsonPropertyName("pan")]
    public int Pan { get; set; }

    [JsonPropertyName("tilt")]
    public int Tilt { get; set; }

    [JsonPropertyName("roll")]
    public int Roll { get; set; }

    [JsonPropertyName("zoom")]
    public int Zoom { get; set; } = 100;
}

public sealed class ColorSettings
{
    [JsonPropertyName("profile")]
    public string Profile { get; set; } = "off"; // off | dlog_m | hlg | lut

    [JsonPropertyName("lut_path")]
    public string LutPath { get; set; } = "";

    [JsonPropertyName("lut_intensity")]
    public double LutIntensity { get; set; } = 1.0;

    [JsonPropertyName("ev")]
    public double Ev { get; set; } = 0.0;

    [JsonPropertyName("brightness")]
    public int Brightness { get; set; } = 0;

    [JsonPropertyName("contrast")]
    public int Contrast { get; set; } = 0;

    [JsonPropertyName("saturation")]
    public int Saturation { get; set; } = 0;

    [JsonPropertyName("gamma")]
    public double Gamma { get; set; } = 1.0;

    [JsonPropertyName("temperature")]
    public int Temperature { get; set; } = 0;

    [JsonPropertyName("tint")]
    public int Tint { get; set; } = 0;

    [JsonPropertyName("sharpness")]
    public int Sharpness { get; set; } = 0;

    [JsonPropertyName("mirror_h")]
    public bool MirrorH { get; set; }

    [JsonPropertyName("flip_v")]
    public bool FlipV { get; set; }

    [JsonPropertyName("rotate_deg")]
    public int RotateDeg { get; set; } = 0; // 0 | 90 | 180 | 270
}

public sealed class MonitorSettings
{
    [JsonPropertyName("grid_mode")]
    public string GridMode { get; set; } = "none"; // none | thirds | golden | crosshair | safe | vertical_9_16

    [JsonPropertyName("zebra_enabled")]
    public bool ZebraEnabled { get; set; }

    [JsonPropertyName("zebra_threshold")]
    public int ZebraThreshold { get; set; } = 95;

    [JsonPropertyName("false_color")]
    public bool FalseColor { get; set; }

    [JsonPropertyName("focus_peaking")]
    public bool FocusPeaking { get; set; }

    [JsonPropertyName("peaking_color")]
    public string PeakingColor { get; set; } = "red"; // red | green | cyan

    [JsonPropertyName("peaking_threshold")]
    public int PeakingThreshold { get; set; } = 45;

    [JsonPropertyName("show_histogram")]
    public bool ShowHistogram { get; set; }

    [JsonPropertyName("show_waveform")]
    public bool ShowWaveform { get; set; }

    [JsonPropertyName("show_hud")]
    public bool ShowHud { get; set; } = true;

    [JsonPropertyName("hud_stream_info")]
    public bool ShowHudStreamInfo { get; set; } = true;

    [JsonPropertyName("hud_mode_spec")]
    public bool ShowHudModeSpec { get; set; } = true;

    [JsonPropertyName("hud_cam_params")]
    public bool ShowHudCamParams { get; set; } = true;

    [JsonPropertyName("hud_gimbal")]
    public bool ShowHudGimbal { get; set; } = true;

    [JsonPropertyName("hud_battery")]
    public bool ShowHudBattery { get; set; } = true;

    [JsonPropertyName("hud_storage")]
    public bool ShowHudStorage { get; set; } = false;

    [JsonPropertyName("hud_track")]
    public bool ShowHudTrack { get; set; } = true;

    // Corner placement for each HUD item: "off" | "tl" | "tr" | "bl" | "br"
    [JsonPropertyName("hud_pos_stream_info")]
    public string HudPosStreamInfo { get; set; } = "br";

    [JsonPropertyName("hud_pos_mode_spec")]
    public string HudPosModeSpec { get; set; } = "tl";

    [JsonPropertyName("hud_pos_cam_params")]
    public string HudPosCamParams { get; set; } = "br";

    [JsonPropertyName("hud_pos_gimbal")]
    public string HudPosGimbal { get; set; } = "bl";

    [JsonPropertyName("hud_pos_battery")]
    public string HudPosBattery { get; set; } = "tr";

    [JsonPropertyName("hud_pos_storage")]
    public string HudPosStorage { get; set; } = "off";

    [JsonPropertyName("hud_pos_track")]
    public string HudPosTrack { get; set; } = "bl";
}

public sealed class TrackingSettings
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "object"; // object | face

    [JsonPropertyName("algorithm")]
    public string Algorithm { get; set; } = "csrt"; // csrt | kcf

    [JsonPropertyName("framing")]
    public string Framing { get; set; } = "center"; // center | left | right

    [JsonPropertyName("headroom")]
    public double Headroom { get; set; } = 0.36;

    [JsonPropertyName("target_y")]
    public double TargetY { get; set; } = 0.50;

    [JsonPropertyName("sensitivity")]
    public double Sensitivity { get; set; } = 1.0;

    [JsonPropertyName("deadzone")]
    public double Deadzone { get; set; } = 0.06;

    [JsonPropertyName("auto_zoom")]
    public bool AutoZoom { get; set; }

    [JsonPropertyName("target_face_ratio")]
    public double TargetFaceRatio { get; set; } = 0.24;
}

public sealed class RecordingSettings
{
    [JsonPropertyName("record_dir")]
    public string RecordDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "DJI Pocket For Desktop");

    [JsonPropertyName("snapshot_dir")]
    public string SnapshotDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "DJI Pocket For Desktop");

    [JsonPropertyName("container")]
    public string Container { get; set; } = "mp4"; // mp4 | mkv

    [JsonPropertyName("video_bitrate_mbps")]
    public int VideoBitrateMbps { get; set; } = 16;

    [JsonPropertyName("apply_color_to_record")]
    public bool ApplyColorToRecord { get; set; } = true;

    [JsonPropertyName("record_audio")]
    public bool RecordAudio { get; set; } = true;

    [JsonPropertyName("snapshot_format")]
    public string SnapshotFormat { get; set; } = "png"; // png | jpg

    [JsonPropertyName("jpeg_quality")]
    public int JpegQuality { get; set; } = 95;

    [JsonPropertyName("snapshot_timer_sec")]
    public int SnapshotTimerSec { get; set; } = 0; // 0 | 3 | 5 | 10
}

public sealed class AppSettings
{
    [JsonPropertyName("language")]
    public string Language { get; set; } = "auto"; // auto | zh-CN | zh-TW | en-US | ja-JP

    [JsonPropertyName("camera_profile")]
    public string CameraProfileId { get; set; } = "auto"; // auto | pocket4pro | pocket4 | pocket3 | pocket2 | dji_other | generic_uvc

    [JsonPropertyName("preferred_video_device")]
    public string PreferredVideoDevice { get; set; } = "";

    [JsonPropertyName("preferred_audio_device")]
    public string PreferredAudioDevice { get; set; } = "";

    [JsonPropertyName("preferred_codec")]
    public string PreferredCodec { get; set; } = "H264";

    [JsonPropertyName("preferred_width")]
    public int PreferredWidth { get; set; } = 1920;

    [JsonPropertyName("preferred_height")]
    public int PreferredHeight { get; set; } = 1080;

    [JsonPropertyName("preferred_fps")]
    public int PreferredFps { get; set; } = 30;

    [JsonPropertyName("gimbal_speed")]
    public double GimbalSpeed { get; set; } = 65.0;

    [JsonPropertyName("gimbal_smooth_speed")]
    public double GimbalSmoothSpeed { get; set; } = 100.0;

    [JsonPropertyName("joystick_expanded")]
    public bool JoystickExpanded { get; set; } = false;

    [JsonPropertyName("expanded_cards")]
    public Dictionary<string, bool> ExpandedCards { get; set; } = new();

    [JsonPropertyName("invert_drag_x")]
    public bool InvertDragX { get; set; } = false;

    [JsonPropertyName("invert_drag_y")]
    public bool InvertDragY { get; set; } = false;

    [JsonPropertyName("show_drag_indicator")]
    public bool ShowDragIndicator { get; set; } = true;

    [JsonPropertyName("virtual_cam_enabled")]
    public bool VirtualCamEnabled { get; set; } = false;

    [JsonPropertyName("wifi_camera_ip")]
    public string WifiCameraIp { get; set; } = "192.168.2.1";

    [JsonPropertyName("wifi_enable_live_view")]
    public bool WifiEnableLiveView { get; set; } = true;

    [JsonPropertyName("color")]
    public ColorSettings Color { get; set; } = new();

    [JsonPropertyName("monitor")]
    public MonitorSettings Monitor { get; set; } = new();

    [JsonPropertyName("tracking")]
    public TrackingSettings Tracking { get; set; } = new();

    [JsonPropertyName("recording")]
    public RecordingSettings Recording { get; set; } = new();

    [JsonPropertyName("presets")]
    public List<GimbalPreset> Presets { get; set; } = new()
    {
        new GimbalPreset { Name = "正中机位", Pan = 0, Tilt = 0, Roll = 0, Zoom = 100 },
        new GimbalPreset { Name = "桌面俯拍", Pan = 0, Tilt = -35, Roll = 0, Zoom = 115 },
        new GimbalPreset { Name = "自拍机位", Pan = 180, Tilt = 5, Roll = 0, Zoom = 100 },
        new GimbalPreset { Name = "特写 2x", Pan = 0, Tilt = 0, Roll = 0, Zoom = 200 },
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ResolveConfigFile()
    {
        // 1. Portable mode: config/settings.json directly alongside the executable
        var portable = Path.Combine(AppContext.BaseDirectory, "config", "settings.json");
        if (File.Exists(portable))
            return portable;

        // 2. Dev repo mode: walk upwards from app base directory strictly looking for OsmoMimo.sln
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OsmoMimo.sln")))
                return Path.Combine(dir.FullName, "config", "settings.json");
            dir = dir.Parent;
        }
        // 3. Installed mode (e.g. C:\Program Files\DJI Pocket For Desktop\): store writable config in %LocalAppData%
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localData))
            return Path.Combine(localData, "DJI Pocket For Desktop", "config", "settings.json");
        return portable;
    }

    public static AppSettings Load()
    {
        var path = ResolveConfigFile();
        try
        {
            if (File.Exists(path))
            {
                var text = File.ReadAllText(path, System.Text.Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<AppSettings>(text, JsonOptions);
                if (loaded != null)
                {
                    loaded.Color ??= new ColorSettings();
                    loaded.Monitor ??= new MonitorSettings();
                    loaded.Tracking ??= new TrackingSettings();
                    loaded.Recording ??= new RecordingSettings();
                    loaded.ExpandedCards ??= new Dictionary<string, bool>();
                    if (loaded.Presets == null || loaded.Presets.Count == 0)
                        loaded.Presets = new AppSettings().Presets;
                    return loaded;
                }
            }
        }
        catch
        {
            // Preserve corrupted config file for recovery instead of silently overwriting it on next save.
            try
            {
                if (File.Exists(path))
                    File.Copy(path, path + ".bak", overwrite: true);
            }
            catch { }
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var path = ResolveConfigFile();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(tmp, json, new System.Text.UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }
}
