using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;
using OsmoMimo.Core.Hardware.Wifi;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Media;
using OsmoMimo.Core.Models;

int passed = 0;
int failed = 0;

void Test(string name, Action body)
{
    try
    {
        body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

void AssertEqual<T>(T expected, T actual, string label)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{label}: expected={expected}, actual={actual}");
}

// 1. DUML codec & transport header integrity
Test("DumlCodec.RunSelfTest", () =>
{
    string res = DumlCodec.RunSelfTest();
    Assert(!res.Contains("FAIL", StringComparison.OrdinalIgnoreCase), $"Self-test reported failure: {res}");
});

Test("DumlCodec.FindReply rejects CRC-16 corrupt frame", () =>
{
    byte[] valid = DumlCodec.Encode(target: 0x0101, id: 0x1234, flags: 0x80, cmdSet: 0x02, cmdId: 0x1E, payload: new byte[] { 0x00 });
    byte[]? ok = DumlCodec.FindReply(new[] { valid }, 0x02, 0x1E);
    Assert(ok != null && ok.Length == 1 && ok[0] == 0x00, "Valid reply should be decoded");

    byte[] corrupt = (byte[])valid.Clone();
    corrupt[^1] ^= 0xFF;
    byte[]? rejected = DumlCodec.FindReply(new[] { corrupt }, 0x02, 0x1E);
    Assert(rejected == null, "Corrupt CRC-16 reply must be rejected");
});

Test("DumlTransportHeader.TryDecode validates MSB, bounds, and XOR", () =>
{
    byte[] hdr = DumlTransportHeader.Encode(packetType: 0x02, payloadLength: 4, sessionId: 0x4321, sequence: 0x7658);
    byte[] dg = hdr.Concat(new byte[] { 1, 2, 3, 4 }).ToArray();
    Assert(DumlTransportHeader.TryDecode(dg, out var fields), "Valid header should decode");
    AssertEqual(12, fields.TotalLength, "TotalLength");
    AssertEqual<ushort>(0x4321, fields.SessionId, "SessionId");
    AssertEqual<ushort>(0x7658, fields.Sequence, "Sequence");
    AssertEqual<byte>(0x02, fields.PacketType, "PacketType");

    // Bad XOR
    byte[] badXor = (byte[])dg.Clone();
    badXor[7] ^= 0x01;
    Assert(!DumlTransportHeader.TryDecode(badXor, out _), "Bad XOR must fail");

    // Missing MSB
    byte[] badMsb = (byte[])dg.Clone();
    badMsb[1] &= 0x7F;
    byte x = 0; for (int i = 0; i < 7; i++) x ^= badMsb[i]; badMsb[7] = x;
    Assert(!DumlTransportHeader.TryDecode(badMsb, out _), "Missing MSB must fail");

    // Truncated payload relative to declared length
    Assert(!DumlTransportHeader.TryDecode(dg.AsSpan(0, 10), out _), "Truncated datagram must fail");
});

// 2. Pocket 3 telemetry decoding (verified field layout)
Test("Pocket3WifiCommands.ApplyProperty cam_expo_param shutter/EV/ISO/mode", () =>
{
    byte[] MakeExpo(byte mode, byte ev, uint iso, byte[] shutter4)
    {
        var b = new byte[44];
        b[6] = ev;
        b[7] = mode;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), iso);
        shutter4.CopyTo(b, 20);
        return b;
    }

    var t1 = new Pocket3WifiTelemetry();
    Pocket3WifiCommands.ApplyProperty(t1, "cam_expo_param", MakeExpo(0x04, 0x13, 800, new byte[] { 0x3C, 0x80, 0x00, 0x00 }));
    AssertEqual("MANUAL", t1.ExposureMode, "ExposureMode");
    AssertEqual(3, t1.EvThirdStops, "EvThirdStops");
    AssertEqual<uint?>(800, t1.EffectiveIso, "EffectiveIso");
    AssertEqual("1/60", t1.EffectiveShutter, "Shutter 1/60");
    Assert(t1.EffectiveShutterOptionIndex.HasValue && Pocket3WifiCommands.ShutterOptions[t1.EffectiveShutterOptionIndex.Value].Label == "1/60",
        "Shutter option index for 1/60");

    var t2 = new Pocket3WifiTelemetry();
    Pocket3WifiCommands.ApplyProperty(t2, "cam_expo_param", MakeExpo(0x01, 0x10, 1600, new byte[] { 0x80, 0x82, 0x00, 0x00 }));
    AssertEqual("AUTO", t2.ExposureMode, "ExposureMode AUTO");
    AssertEqual("1/640", t2.EffectiveShutter, "Shutter 1/640");

    var t3 = new Pocket3WifiTelemetry();
    Pocket3WifiCommands.ApplyProperty(t3, "cam_expo_param", MakeExpo(0x04, 0x0D, 400, new byte[] { 0x0C, 0x80, 0x05, 0x00 }));
    AssertEqual(-3, t3.EvThirdStops, "Negative EV");
    AssertEqual("1/12.5", t3.EffectiveShutter, "Shutter 1/12.5");
});

Test("Pocket3WifiCommands.ApplyProperty video/photo/lens/image_effect", () =>
{
    var t = new Pocket3WifiTelemetry();
    Pocket3WifiCommands.ApplyProperty(t, "cam_video_param_v2", new byte[] { 0x10, 0x06, 0, 0, 0, 0, 0, 0, 0x01 });
    AssertEqual("4K", t.VideoResolution, "VideoResolution");
    AssertEqual("60fps", t.VideoFrameRate, "VideoFrameRate");
    AssertEqual("HEVC", t.VideoCompression, "VideoCompression");

    Pocket3WifiCommands.ApplyProperty(t, "cam_photo_param", new byte[] { 0, 0x03, 0, 0x02, 0, 0, 0, 5, 0, 0, 0, 0, 0 });
    AssertEqual("1:1", t.PhotoFrame, "PhotoFrame");
    AssertEqual("JPEG+RAW", t.PhotoFormat, "PhotoFormat");
    AssertEqual<int?>(5, t.PhotoCountdownSec, "PhotoCountdownSec");

    var lens = new byte[16];
    lens[0] = 0xB2;
    BinaryPrimitives.WriteUInt16LittleEndian(lens.AsSpan(10, 2), 217);
    BinaryPrimitives.WriteUInt16LittleEndian(lens.AsSpan(12, 2), 868);
    BinaryPrimitives.WriteUInt16LittleEndian(lens.AsSpan(14, 2), 434);
    Pocket3WifiCommands.ApplyProperty(t, "cam_lens_state", lens);
    AssertEqual("AF-C", t.FocusMode, "FocusMode");
    Assert(t.ZoomFactor.HasValue && Math.Abs(t.ZoomFactor.Value - 2.0) < 0.01, "ZoomFactor ~= 2.0");

    Pocket3WifiCommands.ApplyProperty(t, "cam_image_effect", new byte[] { 0, 0, 0x3D, 0, 0x06, 56 });
    AssertEqual("D-Log M", t.ColorProfile, "ColorProfile");
    AssertEqual("5600K", t.WhiteBalance, "WhiteBalance");
});

Test("Pocket3WifiCommands fallback video specs respect shooting mode", () =>
{
    var slowRes = Pocket3WifiCommands.GetFallbackVideoResolutions(0x00);
    Assert(slowRes.All(r => r.Code is 0x0A or 0x2D or 0x10), "SlowMo should restrict to 16:9");
    var slow1080Fps = Pocket3WifiCommands.GetFallbackVideoFps(0x0A, 0x00);
    Assert(slow1080Fps.Select(f => f.Code).SequenceEqual(new byte[] { 0x07, 0x08 }), "SlowMo 1080p -> 120/240fps");
    var slow4kFps = Pocket3WifiCommands.GetFallbackVideoFps(0x10, 0x00);
    Assert(slow4kFps.Select(f => f.Code).SequenceEqual(new byte[] { 0x07 }), "SlowMo 4K -> 120fps");
    var lowLightFps = Pocket3WifiCommands.GetFallbackVideoFps(0x10, 0x28);
    Assert(lowLightFps.All(f => f.Code is 0x01 or 0x02 or 0x03), "LowLight -> 24/25/30fps");
    var normalFps = Pocket3WifiCommands.GetFallbackVideoFps(0x10, 0x01);
    Assert(normalFps.All(f => f.Code <= 0x06), "Normal video -> <=60fps");
});

// 3. Media manifest chunk reassembly & state machine
Test("Pocket3MediaManifest EvaluateAnswer, ReassembleChunks, HasEndMarker", () =>
{
    byte ctr = 7;
    byte[] MakeChunk(byte kind, byte flags, byte[] body)
    {
        var p = new byte[10 + body.Length];
        p[0] = 0x4A; p[1] = kind; p[3] = flags; p[4] = ctr;
        body.CopyTo(p, 10);
        return p;
    }

    AssertEqual(Pocket3MediaManifest.StreamAnswer.Silent, Pocket3MediaManifest.EvaluateAnswer(Array.Empty<byte[]>(), ctr), "Silent");
    AssertEqual(Pocket3MediaManifest.StreamAnswer.Waiting, Pocket3MediaManifest.EvaluateAnswer(new[] { MakeChunk(0x03, 0, Array.Empty<byte>()) }, ctr), "Waiting");
    AssertEqual(Pocket3MediaManifest.StreamAnswer.Empty, Pocket3MediaManifest.EvaluateAnswer(new[] { MakeChunk(0x04, 0, Array.Empty<byte>()) }, ctr), "Empty");

    var part1 = MakeChunk(0x01, 0x00, new byte[] { 0xAA, 0xBB });
    var part2 = MakeChunk(0x01, 0x10, new byte[] { 0x0C, 0x01, 0x0D });
    var streaming = Pocket3MediaManifest.EvaluateAnswer(new[] { part1 }, ctr);
    var done = Pocket3MediaManifest.EvaluateAnswer(new[] { part1, part2 }, ctr);
    AssertEqual(Pocket3MediaManifest.StreamAnswer.Streaming, streaming, "Streaming");
    AssertEqual(Pocket3MediaManifest.StreamAnswer.Done, done, "Done");

    var reassembled = Pocket3MediaManifest.ReassembleChunks(new[] { part1, part2 }, ctr);
    Assert(reassembled.SequenceEqual(new byte[] { 0xAA, 0xBB, 0x0C, 0x01, 0x0D }), "Reassembled payload mismatch");
    Assert(Pocket3MediaManifest.HasEndMarker(reassembled), "End marker should be detected");
    Assert(!Pocket3MediaManifest.HasEndMarker(new byte[] { 0x0C, 0x01, 0x0E }), "Non-marker should return false");
});

// 4. H.264 SPS parsing (real captured Pocket 3 SPS + malformed input)
Test("Pocket3WifiMediaStream.TryParseSpsDimensions real Pocket 3 SPS & corrupt data", () =>
{
    byte[] sps = Convert.FromHexString("0000000167640034AC4D00A00B74D4040405000003000100");
    Assert(Pocket3WifiMediaStream.ContainsSpsNal(sps), "ContainsSpsNal should detect SPS");
    Assert(Pocket3WifiMediaStream.TryParseSpsDimensions(sps, out int w, out int h), "Valid SPS should parse");
    AssertEqual(1280, w, "SPS width");
    AssertEqual(720, h, "SPS height");

    byte[] bad = Convert.FromHexString("0000000167");
    Assert(!Pocket3WifiMediaStream.TryParseSpsDimensions(bad, out int bw, out int bh), "Truncated SPS must return false");
    AssertEqual(0, bw, "Bad SPS width");
    AssertEqual(0, bh, "Bad SPS height");
});

// 5. CubeLut bounds validation & trilinear smoothness
Test("CubeLut rejects oversized LUT_3D_SIZE and interpolates identity LUT smoothly", () =>
{
    string tmp = Path.Combine(Path.GetTempPath(), $"osmomimo_lut_test_{Guid.NewGuid():N}.cube");
    try
    {
        File.WriteAllText(tmp, "LUT_3D_SIZE 500\n0 0 0\n");
        bool threw = false;
        try { _ = CubeLut.FromFile(tmp); }
        catch { threw = true; }
        Assert(threw, "LUT_3D_SIZE 500 must throw");

        // 2x2x2 identity LUT (R varies fastest)
        var sb = new StringBuilder();
        sb.AppendLine("TITLE \"Identity2\"");
        sb.AppendLine("LUT_3D_SIZE 2");
        for (int b = 0; b <= 1; b++)
            for (int g = 0; g <= 1; g++)
                for (int r = 0; r <= 1; r++)
                    sb.AppendLine($"{r:F1} {g:F1} {b:F1}");
        File.WriteAllText(tmp, sb.ToString());

        var lut = CubeLut.FromFile(tmp);
        AssertEqual(2, lut.Size, "Identity LUT size");

        using var pipeline = new ColorPipeline();
        pipeline.LoadCubeLut(tmp);
        using var src = new Mat(1, 256, MatType.CV_8UC3);
        for (int x = 0; x < 256; x++)
            src.Set(0, x, new Vec3b((byte)x, (byte)x, (byte)x));
        var cs = new ColorSettings { Profile = "lut", LutIntensity = 1.0 };
        using var dst = pipeline.Process(src, cs, applyTransform: false);
        for (int x = 0; x < 256; x++)
        {
            var px = dst.At<Vec3b>(0, x);
            Assert(Math.Abs(px.Item0 - x) <= 1 && Math.Abs(px.Item1 - x) <= 1 && Math.Abs(px.Item2 - x) <= 1,
                $"Identity LUT drifted at {x}: ({px.Item0},{px.Item1},{px.Item2})");
        }
    }
    finally
    {
        try { File.Delete(tmp); } catch { }
    }
});

// 6. ScopesEngine focus peaking symmetry (dark->bright AND bright->dark edges)
Test("ScopesEngine focus peaking detects both rising and falling edges", () =>
{
    using var img = new Mat(40, 120, MatType.CV_8UC3, new Scalar(0, 0, 0));
    // Bright rectangle in center creates dark->bright edge at x=40 and bright->dark edge at x=80
    Cv2.Rectangle(img, new Rect(40, 5, 40, 30), new Scalar(255, 255, 255), -1);

    using var scopes = new ScopesEngine();
    var ms = new MonitorSettings { FocusPeaking = true, PeakingColor = "red", PeakingThreshold = 45 };
    using var outImg = scopes.ApplyMonitorOverlays(img, ms, phase: 0);

    bool HasRedNear(int cx)
    {
        for (int x = cx - 2; x <= cx + 2; x++)
        {
            var px = outImg.At<Vec3b>(20, x);
            if (px.Item2 > 200 && px.Item1 < 100 && px.Item0 < 100) return true;
        }
        return false;
    }

    Assert(HasRedNear(40), "Rising edge (dark->bright) must trigger peaking");
    Assert(HasRedNear(80), "Falling edge (bright->dark) must trigger peaking");
});

// 7. CameraProfiles detection & zoom caps
Test("CameraProfiles Detect and ResolveZoomCap", () =>
{
    var (p3, matchedP3) = CameraProfiles.Detect("OsmoPocket3", @"\\?\usb#vid_2ca3&pid_0023#1234");
    Assert(matchedP3 && p3.Id == CameraProfiles.Pocket3Id, $"Expected Pocket 3, got {p3.Id} (matched={matchedP3})");
    AssertEqual(200, p3.ResolveZoomCap(3840, 2160, 400), "Pocket 3 4K zoom cap");
    AssertEqual(300, p3.ResolveZoomCap(2688, 1512, 400), "Pocket 3 2.7K zoom cap");
    AssertEqual(400, p3.ResolveZoomCap(1920, 1080, 400), "Pocket 3 1080p zoom cap");

    var (gen, matchedGen) = CameraProfiles.Detect("USB Video Device", @"\\?\usb#vid_1234&pid_5678#abcd");
    Assert(!matchedGen && gen.Id == CameraProfiles.GenericUvcId, "Generic UVC should not match DJI");
    Assert(CameraProfiles.IsDjiAudioName("OsmoPocket3 Microphone"), "DJI audio name match");
});

// 8. Localization 4-table parity & runtime lookup (also verifies src/ key coverage)
Test("Loc 4-language table parity and src/ key coverage", () =>
{
    string dir = AppContext.BaseDirectory;
    string? root = null;
    for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
    {
        if (File.Exists(Path.Combine(d.FullName, "OsmoMimo.sln"))) { root = d.FullName; break; }
    }
    Assert(root != null, "Could not locate repo root OsmoMimo.sln");

    string tablesPath = Path.Combine(root!, "src", "OsmoMimo.Core", "Localization", "Loc.Tables.cs");
    string text = File.ReadAllText(tablesPath, Encoding.UTF8);
    var tableMatches = Regex.Matches(text,
        @"private static readonly Dictionary<string, string> (Table\w+) = new\(StringComparer\.Ordinal\)\s*\{(.*?)\r?\n\s*\};",
        RegexOptions.Singleline);
    AssertEqual(4, tableMatches.Count, "Expected 4 localization tables");

    var tables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    foreach (Match tm in tableMatches)
    {
        string tName = tm.Groups[1].Value;
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match km in Regex.Matches(tm.Groups[2].Value, @"\[\""([^\""]+)\""\]\s*="))
        {
            string k = km.Groups[1].Value;
            Assert(set.Add(k), $"Duplicate key '{k}' in {tName}");
        }
        tables[tName] = set;
    }

    var baseKeys = tables["TableZhCn"];
    Assert(baseKeys.Count >= 480, $"Unexpectedly few keys: {baseKeys.Count}");
    foreach (var kv in tables)
    {
        if (kv.Key == "TableZhCn") continue;
        var missing = baseKeys.Except(kv.Value).ToList();
        var extra = kv.Value.Except(baseKeys).ToList();
        Assert(missing.Count == 0 && extra.Count == 0,
            $"{kv.Key} mismatch: missing=[{string.Join(",", missing)}], extra=[{string.Join(",", extra)}]");
    }

    // Check every literal Loc.T/Loc.F key used in src/
    var srcRoot = Path.Combine(root!, "src");
    foreach (var cs in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
    {
        string content = File.ReadAllText(cs, Encoding.UTF8);
        foreach (Match um in Regex.Matches(content, @"Loc\.[TF]\(\""([^\""]+)\"""))
        {
            string key = um.Groups[1].Value;
            Assert(baseKeys.Contains(key), $"Missing key '{key}' referenced in {Path.GetRelativePath(root!, cs)}");
        }
    }

    // Verify runtime resolution across all 4 languages
    foreach (var lang in new[] { "zh-CN", "zh-TW", "en-US", "ja-JP" })
    {
        Loc.SetLanguage(lang, notify: false);
        Assert(Loc.T("alb_ov_title") != "alb_ov_title", $"Unresolved alb_ov_title in {lang}");
        Assert(Loc.T("wifi_dual_banner_title") != "wifi_dual_banner_title", $"Unresolved wifi_dual_banner_title in {lang}");
        Assert(Loc.T("ffmpeg_banner_title") != "ffmpeg_banner_title", $"Unresolved ffmpeg_banner_title in {lang}");
    }
});

Console.WriteLine($"Summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
