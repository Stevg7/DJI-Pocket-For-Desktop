namespace OsmoMimo.Core.Models;

/// <summary>Single source of truth for application metadata.</summary>
public static class AppInfo
{
    public const string Name = "DJI Pocket For Desktop";
    public const string DisplayTitle = "DJI Pocket For Desktop";
    public const string Version = "1.2.0";
    public const string Author = "Kura";
    public const string GitHubDisplay = "Stevg7/DJI-Pocket-For-Desktop";
    public const string GitHubUrl = "https://github.com/Stevg7/DJI-Pocket-For-Desktop";
    public const string LicenseName = "MIT";
    public const string LicenseUrl = "https://github.com/Stevg7/DJI-Pocket-For-Desktop/blob/main/LICENSE";
}

public enum ProfileVerification
{
    HardwareVerified,
    HeuristicPendingHardware,
    CaptureCardRequired,
    Generic,
}

/// <summary>Defines detection rules, transport expectations, and zoom heuristics for a camera model.</summary>
public sealed class CameraProfile
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string ShortTag { get; init; }
    public required string ConnectionBadge { get; init; } // e.g. "USB" or "HDMI"
    public required string FilePrefix { get; init; }
    public required int Priority { get; init; }
    public required bool SupportsUsbWebcam { get; init; }
    public required ProfileVerification Verification { get; init; }
    public string[] KnownVidPids { get; init; } = Array.Empty<string>();
    public string[] NameTokens { get; init; } = Array.Empty<string>();
    public bool RequireDjiVidForTokens { get; init; } = true;
    public int? ZoomCap4K { get; init; }
    public int? ZoomCap27K { get; init; }
    public int? ZoomCap1080P { get; init; }
    public string NotesKey { get; init; } = "";

    public string BadgeText => $"{ShortTag} · {ConnectionBadge}";

    public int ResolveZoomCap(int width, int height, int hwMax)
    {
        int effectiveHw = hwMax > 0 ? hwMax : 400;
        int longEdge = Math.Max(width, height);
        int? cap = longEdge >= 3800
            ? ZoomCap4K
            : longEdge >= 2600
                ? ZoomCap27K
                : ZoomCap1080P;
        if (cap.HasValue)
            return Math.Min(effectiveHw, cap.Value);
        return effectiveHw;
    }
}

/// <summary>Registry of supported DJI Osmo Pocket models and generic UVC/HDMI capture devices.</summary>
public static class CameraProfiles
{
    public const string AutoId = "auto";
    public const string Pocket4ProId = "pocket4pro";
    public const string Pocket4Id = "pocket4";
    public const string Pocket3Id = "pocket3";
    public const string Pocket2Id = "pocket2";
    public const string DjiOtherId = "dji_other";
    public const string GenericUvcId = "generic_uvc";

    public const string DjiVendorToken = "vid_2ca3";

    public static readonly CameraProfile Pocket4Pro = new()
    {
        Id = Pocket4ProId,
        DisplayName = "Osmo Pocket 4 Pro",
        ShortTag = "Pocket 4 Pro",
        ConnectionBadge = "USB",
        FilePrefix = "Pocket4Pro",
        Priority = 100,
        SupportsUsbWebcam = true,
        Verification = ProfileVerification.HeuristicPendingHardware,
        // Exact USB PID pending real Pocket 4 Pro enumeration; matched via DJI VID 2CA3 + model name tokens.
        KnownVidPids = Array.Empty<string>(),
        NameTokens = new[] { "osmopocket4pro", "osmo pocket 4 pro", "pocket4pro", "pocket 4 pro", "pocket4p", "pocket 4p", "op4p" },
        RequireDjiVidForTokens = false,
        // Respect hardware IAMCameraControl max zoom (Pocket 4 Pro hybrid zoom can exceed 4x).
        ZoomCap4K = null,
        ZoomCap27K = null,
        ZoomCap1080P = null,
        NotesKey = "profile_note_p4p",
    };

    public static readonly CameraProfile Pocket4 = new()
    {
        Id = Pocket4Id,
        DisplayName = "Osmo Pocket 4",
        ShortTag = "Pocket 4",
        ConnectionBadge = "USB",
        FilePrefix = "Pocket4",
        Priority = 90,
        SupportsUsbWebcam = true,
        Verification = ProfileVerification.HeuristicPendingHardware,
        // Exact USB PID pending real Pocket 4 enumeration; matched via DJI VID 2CA3 + model name tokens.
        KnownVidPids = Array.Empty<string>(),
        NameTokens = new[] { "osmopocket4", "osmo pocket 4", "pocket4", "pocket 4", "op4" },
        RequireDjiVidForTokens = false,
        // Respect hardware IAMCameraControl max zoom for Pocket 4 firmware.
        ZoomCap4K = null,
        ZoomCap27K = null,
        ZoomCap1080P = null,
        NotesKey = "profile_note_p4",
    };

    public static readonly CameraProfile Pocket3 = new()
    {
        Id = Pocket3Id,
        DisplayName = "Osmo Pocket 3",
        ShortTag = "Pocket 3",
        ConnectionBadge = "USB",
        FilePrefix = "Pocket3",
        Priority = 80,
        SupportsUsbWebcam = true,
        Verification = ProfileVerification.HardwareVerified,
        KnownVidPids = new[] { "vid_2ca3&pid_0023" },
        NameTokens = new[] { "osmopocket3", "osmo pocket 3", "pocket3", "pocket 3", "op3" },
        RequireDjiVidForTokens = false,
        // Verified on real Pocket 3 (fw 01.07.05.01): 4K=2x, 2.7K=3x, 1080P/720P=4x.
        ZoomCap4K = 200,
        ZoomCap27K = 300,
        ZoomCap1080P = 400,
        NotesKey = "profile_note_p3",
    };

    public static readonly CameraProfile Pocket2 = new()
    {
        Id = Pocket2Id,
        DisplayName = "Osmo Pocket 2",
        ShortTag = "Pocket 2",
        ConnectionBadge = "HDMI",
        FilePrefix = "Pocket2",
        Priority = 60,
        SupportsUsbWebcam = false,
        Verification = ProfileVerification.CaptureCardRequired,
        KnownVidPids = Array.Empty<string>(),
        NameTokens = new[] { "osmopocket2", "osmo pocket 2", "pocket2", "pocket 2", "op2" },
        RequireDjiVidForTokens = false,
        ZoomCap4K = null,
        ZoomCap27K = null,
        ZoomCap1080P = null,
        NotesKey = "profile_note_p2",
    };

    public static readonly CameraProfile DjiOther = new()
    {
        Id = DjiOtherId,
        DisplayName = "DJI Osmo UVC",
        ShortTag = "DJI UVC",
        ConnectionBadge = "USB",
        FilePrefix = "Osmo",
        Priority = 40,
        SupportsUsbWebcam = true,
        Verification = ProfileVerification.HeuristicPendingHardware,
        KnownVidPids = Array.Empty<string>(),
        NameTokens = new[] { "osmopocket", "osmo pocket", "osmoaction", "osmo action", "osmo", "dji" },
        RequireDjiVidForTokens = true,
        ZoomCap4K = null,
        ZoomCap27K = null,
        ZoomCap1080P = null,
        NotesKey = "profile_note_dji",
    };

    public static readonly CameraProfile GenericUvc = new()
    {
        Id = GenericUvcId,
        DisplayName = "Generic UVC / HDMI",
        ShortTag = "UVC",
        ConnectionBadge = "CAP",
        FilePrefix = "OsmoCap",
        Priority = 0,
        SupportsUsbWebcam = true,
        Verification = ProfileVerification.Generic,
        NotesKey = "profile_note_generic",
    };

    public static readonly IReadOnlyList<CameraProfile> All = new[]
    {
        Pocket4Pro,
        Pocket4,
        Pocket3,
        Pocket2,
        DjiOther,
        GenericUvc,
    };

    public static CameraProfile GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return GenericUvc;
        foreach (var p in All)
        {
            if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
                return p;
        }
        return GenericUvc;
    }

    public static bool IsDjiPath(string? path)
        => !string.IsNullOrEmpty(path) && path.Contains(DjiVendorToken, StringComparison.OrdinalIgnoreCase);

    /// <summary>Matches a DirectShow device friendly name and path to the most specific profile.</summary>
    public static (CameraProfile Profile, bool IsDjiMatch) Detect(string? friendlyName, string? devicePath)
    {
        string name = friendlyName ?? "";
        string path = devicePath ?? "";
        string nameLower = name.ToLowerInvariant();
        string pathLower = path.ToLowerInvariant();
        bool isDjiVid = pathLower.Contains(DjiVendorToken);

        // 1. Check exact VID/PID first
        foreach (var p in All)
        {
            foreach (var vp in p.KnownVidPids)
            {
                if (pathLower.Contains(vp, StringComparison.OrdinalIgnoreCase))
                    return (p, true);
            }
        }

        // 2. Check specific model name tokens in priority order (Pocket 4 Pro before Pocket 4!)
        foreach (var p in All)
        {
            if (p.Id == GenericUvcId || p.Id == DjiOtherId) continue;
            if (p.RequireDjiVidForTokens && !isDjiVid) continue;
            foreach (var tok in p.NameTokens)
            {
                if (nameLower.Contains(tok) || pathLower.Contains(tok.Replace(" ", "")))
                    return (p, true);
            }
        }

        // 3. Any other DJI VID_2CA3 webcam/UVC device (future Pocket 5, Action, etc.)
        if (isDjiVid)
            return (DjiOther, true);

        // 4. Generic name token check for DJI audio/video devices
        foreach (var tok in DjiOther.NameTokens)
        {
            if (tok != "dji" && nameLower.Contains(tok))
                return (DjiOther, true);
        }

        return (GenericUvc, false);
    }

    public static bool IsDjiAudioName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string n = name.ToLowerInvariant();
        return n.Contains("osmopocket") || n.Contains("osmo pocket")
               || n.Contains("osmoaction") || n.Contains("osmo action")
               || n.Contains("osmo") || n.Contains("dji mic")
               || n.Contains("dji");
    }

    /// <summary>Resolves the effective profile when the user overrides the target model in Settings.</summary>
    public static CameraProfile ResolveEffective(string? requestedProfileId, string? deviceName, string? devicePath)
    {
        if (!string.IsNullOrWhiteSpace(requestedProfileId) &&
            !string.Equals(requestedProfileId, AutoId, StringComparison.OrdinalIgnoreCase))
        {
            return GetById(requestedProfileId);
        }
        return Detect(deviceName, devicePath).Profile;
    }
}
