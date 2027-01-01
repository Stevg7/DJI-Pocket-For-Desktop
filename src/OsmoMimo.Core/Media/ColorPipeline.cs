using System.Globalization;
using OpenCvSharp;
using OsmoMimo.Core.Models;

namespace OsmoMimo.Core.Media;

/// <summary>Fast 3D .cube LUT loader and trilinear-interpolating applier.</summary>
public sealed class CubeLut
{
    public const int MinLutSize = 2;
    public const int MaxLutSize = 129;

    public string Name { get; }
    public int Size { get; }
    private readonly int[] _loR = new int[256];
    private readonly int[] _hiR = new int[256];
    private readonly int[] _loG = new int[256];
    private readonly int[] _hiG = new int[256];
    private readonly int[] _loB = new int[256];
    private readonly int[] _hiB = new int[256];
    private readonly float[] _frac = new float[256];
    private readonly float[] _flatBgr; // length = size^3 * 3

    private CubeLut(string name, int size, float[] flatBgr)
    {
        Name = name;
        Size = size;
        _flatBgr = flatBgr;
        double scale = (size - 1) / 255.0;
        int strideG = size;
        int strideB = size * size;
        for (int i = 0; i < 256; i++)
        {
            double pos = i * scale;
            int lo = Math.Clamp((int)Math.Floor(pos), 0, size - 1);
            int hi = Math.Min(lo + 1, size - 1);
            _loR[i] = lo;
            _hiR[i] = hi;
            _loG[i] = lo * strideG;
            _hiG[i] = hi * strideG;
            _loB[i] = lo * strideB;
            _hiB[i] = hi * strideB;
            _frac[i] = (float)(pos - lo);
        }
    }

    public static CubeLut FromFile(string path)
    {
        int size = 0;
        var values = new List<(float R, float G, float B)>(33 * 33 * 33);

        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#' || line.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    if (parsed is < MinLutSize or > MaxLutSize)
                        throw new InvalidDataException($"不支持的 LUT_3D_SIZE ({parsed})，允许范围为 {MinLutSize}–{MaxLutSize}");
                    size = parsed;
                }
                else
                {
                    throw new InvalidDataException("无效的 .cube 文件：LUT_3D_SIZE 数值错误");
                }
                continue;
            }
            if (line.StartsWith("DOMAIN_MIN", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("DOMAIN_MAX", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("LUT_1D_SIZE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("暂不支持 1D LUT，请使用 3D .cube LUT 文件");

            var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 3
                && float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
                && float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g)
                && float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
            {
                values.Add((r, g, b));
            }
        }

        if (size < MinLutSize)
            throw new InvalidDataException("无效的 .cube 文件：缺少 LUT_3D_SIZE");
        long expected = (long)size * size * size;
        if (values.Count != expected)
            throw new InvalidDataException($"LUT 数据点数量不匹配：期望 {expected}，实际 {values.Count}");

        var flatBgr = new float[expected * 3];
        for (int i = 0; i < expected; i++)
        {
            var (r, g, b) = values[i];
            int o = i * 3;
            flatBgr[o] = Math.Clamp(b, 0f, 1f) * 255f;
            flatBgr[o + 1] = Math.Clamp(g, 0f, 1f) * 255f;
            flatBgr[o + 2] = Math.Clamp(r, 0f, 1f) * 255f;
        }
        return new CubeLut(Path.GetFileNameWithoutExtension(path), size, flatBgr);
    }

    public unsafe Mat Apply(Mat bgr, double intensity)
    {
        if (intensity <= 0.001) return bgr.Clone();
        int rows = bgr.Rows, cols = bgr.Cols;
        var dst = new Mat(rows, cols, MatType.CV_8UC3);
        int stepSrc = (int)bgr.Step();
        int stepDst = (int)dst.Step();
        byte* srcBase = (byte*)bgr.DataPointer;
        byte* dstBase = (byte*)dst.DataPointer;
        bool fullBlend = intensity >= 0.999;

        fixed (int* pLoR = _loR, pHiR = _hiR, pLoG = _loG, pHiG = _hiG, pLoB = _loB, pHiB = _hiB)
        fixed (float* pFrac = _frac, pFlat = _flatBgr)
        {
            // Keep pointer locals safe inside Parallel.For lambda
            IntPtr loRPtr = (IntPtr)pLoR, hiRPtr = (IntPtr)pHiR;
            IntPtr loGPtr = (IntPtr)pLoG, hiGPtr = (IntPtr)pHiG;
            IntPtr loBPtr = (IntPtr)pLoB, hiBPtr = (IntPtr)pHiB;
            IntPtr fracPtr = (IntPtr)pFrac, flatPtr = (IntPtr)pFlat;

            Parallel.For(0, rows, y =>
            {
                int* loR = (int*)loRPtr; int* hiR = (int*)hiRPtr;
                int* loG = (int*)loGPtr; int* hiG = (int*)hiGPtr;
                int* loB = (int*)loBPtr; int* hiB = (int*)hiBPtr;
                float* frac = (float*)fracPtr;
                float* flat = (float*)flatPtr;

                byte* sp = srcBase + y * stepSrc;
                byte* dp = dstBase + y * stepDst;
                for (int x = 0; x < cols; x++)
                {
                    int o = x * 3;
                    byte b = sp[o], g = sp[o + 1], r = sp[o + 2];

                    int r0 = loR[r], r1 = hiR[r];
                    int g0 = loG[g], g1 = hiG[g];
                    int b0 = loB[b], b1 = hiB[b];
                    float fr = frac[r], fg = frac[g], fb = frac[b];
                    float ifr = 1f - fr, ifg = 1f - fg, ifb = 1f - fb;

                    int i000 = (b0 + g0 + r0) * 3;
                    int i100 = (b0 + g0 + r1) * 3;
                    int i010 = (b0 + g1 + r0) * 3;
                    int i110 = (b0 + g1 + r1) * 3;
                    int i001 = (b1 + g0 + r0) * 3;
                    int i101 = (b1 + g0 + r1) * 3;
                    int i011 = (b1 + g1 + r0) * 3;
                    int i111 = (b1 + g1 + r1) * 3;

                    for (int c = 0; c < 3; c++)
                    {
                        float c00 = flat[i000 + c] * ifr + flat[i100 + c] * fr;
                        float c10 = flat[i010 + c] * ifr + flat[i110 + c] * fr;
                        float c01 = flat[i001 + c] * ifr + flat[i101 + c] * fr;
                        float c11 = flat[i011 + c] * ifr + flat[i111 + c] * fr;
                        float c0 = c00 * ifg + c10 * fg;
                        float c1 = c01 * ifg + c11 * fg;
                        float v = c0 * ifb + c1 * fb;
                        dp[o + c] = (byte)Math.Clamp((int)(v + 0.5f), 0, 255);
                    }
                }
            });
            if (fullBlend) return dst;
        }

        var blended = new Mat();
        Cv2.AddWeighted(dst, intensity, bgr, 1.0 - intensity, 0.0, blended);
        dst.Dispose();
        return blended;
    }
}

/// <summary>Real-time color grading, D-Log M / HLG preview restoration, and .cube 3D LUT engine.</summary>
public sealed class ColorPipeline : IDisposable
{
    private readonly byte[] _dlogLut = BuildDlogMLumaLut();
    private readonly byte[] _hlgLut = BuildHlgLumaLut();
    private CubeLut? _cubeLut;
    private string _loadedLutPath = "";

    private (double Ev, int Bright, int Contrast, double Gamma, int Temp, int Tint)? _cachedKey;
    private Mat? _cachedGradeLut; // 1x256 CV_8UC3
    private readonly object _lutLock = new();
    private bool _disposed;

    public string LoadedLutName => _cubeLut?.Name ?? "";

    public string LoadCubeLut(string path)
    {
        lock (_lutLock)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                _cubeLut = null;
                _loadedLutPath = "";
                return "";
            }
            var lut = CubeLut.FromFile(path);
            _cubeLut = lut;
            _loadedLutPath = path;
            return lut.Name;
        }
    }

    private static byte[] BuildDlogMLumaLut()
    {
        var lut = new byte[256];
        const double blackPt = 0.055, whitePt = 0.945;
        for (int i = 0; i < 256; i++)
        {
            double x = i / 255.0;
            double y = Math.Clamp((x - blackPt) / (whitePt - blackPt), 0.0, 1.0);
            double sCurve = y * y * (3.0 - 2.0 * y);
            y = 0.55 * sCurve + 0.45 * Math.Pow(Math.Max(y, 1e-6), 0.92);
            y = Math.Clamp(y * 1.02 - 0.015, 0.0, 1.0);
            lut[i] = (byte)Math.Clamp((int)Math.Round(y * 255.0), 0, 255);
        }
        return lut;
    }

    private static byte[] BuildHlgLumaLut()
    {
        var lut = new byte[256];
        const double a = 0.17883277, b = 0.28466892, c = 0.55991073;
        for (int i = 0; i < 256; i++)
        {
            double x = i / 255.0;
            double linear = x <= 0.5 ? (x * x) / 3.0 : (Math.Exp((x - c) / a) + b) / 12.0;
            double tone = (linear * 2.2) / (1.0 + linear * 1.25);
            double y = Math.Pow(Math.Clamp(tone, 0.0, 1.0), 1.0 / 2.2);
            lut[i] = (byte)Math.Clamp((int)Math.Round(y * 255.0), 0, 255);
        }
        return lut;
    }

    private Mat? EnsureGradeLut(ColorSettings s)
    {
        var key = (Math.Round(s.Ev, 3), s.Brightness, s.Contrast, Math.Round(s.Gamma, 3), s.Temperature, s.Tint);
        if (key == (0.0, 0, 0, 1.0, 0, 0))
        {
            _cachedKey = key;
            _cachedGradeLut?.Dispose();
            _cachedGradeLut = null;
            return null;
        }
        if (_cachedKey == key && _cachedGradeLut != null && !_cachedGradeLut.IsDisposed)
            return _cachedGradeLut;

        var lut = new Mat(1, 256, MatType.CV_8UC3);
        double evMul = Math.Pow(2.0, s.Ev);
        double alpha = 1.0 + (s.Contrast / 100.0) * 1.15;
        double beta = s.Brightness / 200.0;
        double invG = 1.0 / Math.Max(0.25, s.Gamma);
        double t = s.Temperature / 100.0 * 0.16;
        double tn = s.Tint / 100.0 * 0.12;

        for (int i = 0; i < 256; i++)
        {
            double x = i / 255.0;
            if (Math.Abs(s.Ev) > 1e-4)
            {
                double xLin = Math.Pow(Math.Clamp(x, 0.0, 1.0), 2.2) * evMul;
                x = Math.Pow(Math.Clamp(xLin, 0.0, 1.0), 1.0 / 2.2);
            }
            x = (x - 0.5) * alpha + 0.5 + beta;
            x = Math.Pow(Math.Clamp(x, 0.0, 1.0), invG);

            byte bb = (byte)Math.Clamp((int)Math.Round(Math.Clamp(x * (1.0 - t + tn * 0.5), 0.0, 1.0) * 255.0), 0, 255);
            byte gg = (byte)Math.Clamp((int)Math.Round(Math.Clamp(x * (1.0 - tn), 0.0, 1.0) * 255.0), 0, 255);
            byte rr = (byte)Math.Clamp((int)Math.Round(Math.Clamp(x * (1.0 + t + tn * 0.5), 0.0, 1.0) * 255.0), 0, 255);
            lut.Set(0, i, new Vec3b(bb, gg, rr));
        }

        _cachedGradeLut?.Dispose();
        _cachedGradeLut = lut;
        _cachedKey = key;
        return lut;
    }

    public Mat ApplyTransform(Mat bgr, ColorSettings s)
    {
        Mat cur = bgr;
        bool owned = false;

        if (s.RotateDeg is 90 or 180 or 270)
        {
            var rot = new Mat();
            var mode = s.RotateDeg switch
            {
                90 => RotateFlags.Rotate90Clockwise,
                180 => RotateFlags.Rotate180,
                _ => RotateFlags.Rotate90Counterclockwise,
            };
            Cv2.Rotate(cur, rot, mode);
            cur = rot;
            owned = true;
        }

        if (s.MirrorH || s.FlipV)
        {
            var flip = new Mat();
            var fm = (s.MirrorH && s.FlipV) ? FlipMode.XY : (s.MirrorH ? FlipMode.Y : FlipMode.X);
            Cv2.Flip(cur, flip, fm);
            if (owned) cur.Dispose();
            cur = flip;
            owned = true;
        }

        return owned ? cur : bgr.Clone();
    }

    public Mat Process(Mat bgr, ColorSettings s, bool applyTransform = true)
    {
        Mat cur = applyTransform ? ApplyTransform(bgr, s) : bgr.Clone();

        try
        {
            int satBoost = 0;
            if (s.Profile == "dlog_m")
            {
                using var mapped = new Mat();
                Cv2.LUT(cur, _dlogLut, mapped);
                if (s.LutIntensity < 0.999)
                    Cv2.AddWeighted(mapped, s.LutIntensity, cur, 1.0 - s.LutIntensity, 0.0, cur);
                else
                    mapped.CopyTo(cur);
                satBoost = (int)Math.Round(36 * s.LutIntensity);
            }
            else if (s.Profile == "hlg")
            {
                using var mapped = new Mat();
                Cv2.LUT(cur, _hlgLut, mapped);
                if (s.LutIntensity < 0.999)
                    Cv2.AddWeighted(mapped, s.LutIntensity, cur, 1.0 - s.LutIntensity, 0.0, cur);
                else
                    mapped.CopyTo(cur);
                satBoost = (int)Math.Round(12 * s.LutIntensity);
            }
            else if (s.Profile == "lut")
            {
                CubeLut? lutRef;
                lock (_lutLock)
                {
                    if (!string.IsNullOrEmpty(s.LutPath) && s.LutPath != _loadedLutPath)
                    {
                        try { _cubeLut = CubeLut.FromFile(s.LutPath); _loadedLutPath = s.LutPath; }
                        catch { _cubeLut = null; }
                    }
                    lutRef = _cubeLut;
                }
                if (lutRef != null)
                {
                    var mapped = lutRef.Apply(cur, s.LutIntensity);
                    cur.Dispose();
                    cur = mapped;
                }
            }

            // 2) Fast 3-channel grading LUT (serialized to avoid racing cached Mat across threads)
            lock (_lutLock)
            {
                var gradeLut = EnsureGradeLut(s);
                if (gradeLut != null)
                {
                    using var graded = new Mat();
                    Cv2.LUT(cur, gradeLut, graded);
                    graded.CopyTo(cur);
                }
            }

            // 3) Saturation (Rec.709 blend)
            int totalSat = Math.Clamp(s.Saturation + satBoost, -100, 150);
            if (totalSat != 0)
            {
                double factor = 1.0 + totalSat / 100.0;
                using var gray = new Mat();
                using var gray3 = new Mat();
                Cv2.CvtColor(cur, gray, ColorConversionCodes.BGR2GRAY);
                Cv2.CvtColor(gray, gray3, ColorConversionCodes.GRAY2BGR);
                Cv2.AddWeighted(cur, factor, gray3, 1.0 - factor, 0.0, cur);
            }

            // 4) Unsharp mask
            if (s.Sharpness > 0)
            {
                double amount = s.Sharpness / 100.0 * 1.1;
                using var blurred = new Mat();
                Cv2.GaussianBlur(cur, blurred, new Size(0, 0), 1.2);
                Cv2.AddWeighted(cur, 1.0 + amount, blurred, -amount, 0.0, cur);
            }

            return cur;
        }
        catch
        {
            cur.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_lutLock)
        {
            if (_disposed) return;
            _disposed = true;
            _cachedGradeLut?.Dispose();
            _cachedGradeLut = null;
            _cubeLut = null;
        }
    }
}
