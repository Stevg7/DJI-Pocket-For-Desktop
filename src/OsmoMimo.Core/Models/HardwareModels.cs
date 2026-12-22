namespace OsmoMimo.Core.Models;

public sealed class StreamFormatInfo
{
    public string Codec { get; set; } = "H264";
    public int Width { get; set; }
    public int Height { get; set; }
    public double MinFps { get; set; }
    public double MaxFps { get; set; }
    public double DefaultFps { get; set; }
    public bool Vertical => Height > Width;
}

public sealed class VideoDeviceInfo
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDjiDevice { get; set; }
    public string ProfileId { get; set; } = CameraProfiles.GenericUvcId;
    public string ModelName { get; set; } = CameraProfiles.GenericUvc.DisplayName;
    public int Priority { get; set; }
    public bool IsPocket3 => ProfileId == CameraProfiles.Pocket3Id;
    public List<StreamFormatInfo> Formats { get; set; } = new();
}

public sealed class AudioDeviceInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDjiAudio { get; set; }
    public bool IsPocket3 => IsDjiAudio;
}

public sealed class AxisCapability
{
    public bool Supported { get; set; }
    public int Min { get; set; }
    public int Max { get; set; }
    public int HwMax { get; set; }
    public int Step { get; set; } = 1;
    public int Default { get; set; }
    public int CapsFlags { get; set; }
    public int Current { get; set; }
}

public sealed class ProbeResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string ProfileId { get; set; } = CameraProfiles.GenericUvcId;
    public string ModelName { get; set; } = CameraProfiles.GenericUvc.DisplayName;
    public string ShortTag { get; set; } = CameraProfiles.GenericUvc.ShortTag;
    public string ConnectionBadge { get; set; } = CameraProfiles.GenericUvc.ConnectionBadge;
    public string FilePrefix { get; set; } = CameraProfiles.GenericUvc.FilePrefix;
    public ProfileVerification Verification { get; set; } = ProfileVerification.Generic;
    public Dictionary<string, AxisCapability> Axes { get; set; } = new();
    public Dictionary<string, bool> ExtraCameraControl { get; set; } = new();
    public bool VideoProcAmpAvailable { get; set; }
    public Dictionary<string, bool> VideoProcAmp { get; set; } = new();
    public List<string> ExtensionUnits { get; set; } = new();
    public List<StreamFormatInfo> Formats { get; set; } = new();
}

public sealed class CaptureConfig : IEquatable<CaptureConfig>
{
    public string DeviceName { get; set; } = "OsmoPocket3";
    public string DevicePath { get; set; } = "";
    public string Codec { get; set; } = "H264";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 30;

    public bool Equals(CaptureConfig? other)
        => other != null
           && string.Equals(Codec, other.Codec, StringComparison.OrdinalIgnoreCase)
           && Width == other.Width
           && Height == other.Height
           && Fps == other.Fps;

    public override bool Equals(object? obj) => Equals(obj as CaptureConfig);
    public override int GetHashCode() => HashCode.Combine(Codec.ToUpperInvariant(), Width, Height, Fps);
}

public readonly record struct FrameStats(double Fps, int Width, int Height, string Codec, double DecodeMs);

public readonly record struct AxisPose(int Pan, int Tilt, int Roll, int Zoom);

public readonly record struct AudioMeterSample(float Peak, float Left, float Right, bool Muted);

public readonly record struct TrackRect(int X, int Y, int Width, int Height);

public readonly record struct NormRect(double X, double Y, double Width, double Height);

public sealed class TrackResult
{
    public TrackRect? Box { get; init; }
    public string State { get; init; } = "idle"; // idle | tracking | lost
    public string Label { get; init; } = "";
    public (double X, double Y)? TargetNorm { get; init; }
    public double VelPan { get; init; }
    public double VelTilt { get; init; }
    public double VelZoom { get; init; }
}
