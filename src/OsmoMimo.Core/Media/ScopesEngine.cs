using OpenCvSharp;
using OsmoMimo.Core.Models;

namespace OsmoMimo.Core.Media;

/// <summary>Ultra-fast OpenCV SIMD monitor overlays (Zebra, False Color, Peaking, Histogram, Waveform).</summary>
public sealed class ScopesEngine : IDisposable
{
    private const int ZebraPeriod = 12;
    private readonly Mat _falseColorLut = BuildFalseColorLut();
    private readonly Dictionary<(int H, int W), Mat> _zebraCache = new();
    private readonly Dictionary<(int H, int W, string Color), Mat> _fillCache = new();

    private static Mat BuildFalseColorLut()
    {
        var lut = new Mat(1, 256, MatType.CV_8UC3);
        for (int i = 0; i < 256; i++)
        {
            double ire = i / 255.0 * 100.0;
            Vec3b c;
            if (ire < 3.0) c = new Vec3b(140, 0, 120);
            else if (ire < 12.0) c = new Vec3b(220, 90, 20);
            else if (ire < 24.0) c = new Vec3b(230, 190, 40);
            else if (ire < 42.0) { byte t = (byte)(100 + (ire - 24) * 3); c = new Vec3b(t, t, t); }
            else if (ire < 52.0) c = new Vec3b(60, 200, 60);
            else if (ire < 68.0) { byte t = (byte)(140 + (ire - 52) * 3); c = new Vec3b(t, t, t); }
            else if (ire < 78.0) c = new Vec3b(190, 130, 250);
            else if (ire < 90.0) c = new Vec3b(40, 220, 250);
            else if (ire < 96.0) c = new Vec3b(20, 140, 255);
            else c = new Vec3b(25, 25, 255);
            lut.Set(0, i, c);
        }
        return lut;
    }

    private Mat GetZebraSheet(int h, int w)
    {
        if (_zebraCache.TryGetValue((h, w), out var cached)) return cached;
        if (_zebraCache.Count >= 4)
        {
            foreach (var m in _zebraCache.Values) m.Dispose();
            _zebraCache.Clear();
        }
        int totalH = h + ZebraPeriod;
        var sheet = new Mat(totalH, w, MatType.CV_8UC3, new Scalar(24, 24, 24));
        unsafe
        {
            int step = (int)sheet.Step();
            byte* basePtr = (byte*)sheet.DataPointer;
            for (int y = 0; y < totalH; y++)
            {
                byte* row = basePtr + y * step;
                for (int x = 0; x < w; x++)
                {
                    if (((x + y) % ZebraPeriod) < (ZebraPeriod / 2))
                    {
                        int o = x * 3;
                        row[o] = 242; row[o + 1] = 242; row[o + 2] = 242;
                    }
                }
            }
        }
        _zebraCache[(h, w)] = sheet;
        return sheet;
    }

    private Mat GetColorFill(int h, int w, string key)
    {
        if (_fillCache.TryGetValue((h, w, key), out var cached)) return cached;
        if (_fillCache.Count >= 6)
        {
            foreach (var m in _fillCache.Values) m.Dispose();
            _fillCache.Clear();
        }
        Scalar s = key switch
        {
            "green" => new Scalar(60, 255, 60),
            "cyan" => new Scalar(255, 230, 40),
            _ => new Scalar(40, 40, 255),
        };
        var mat = new Mat(h, w, MatType.CV_8UC3, s);
        _fillCache[(h, w, key)] = mat;
        return mat;
    }

    public Mat ApplyMonitorOverlays(Mat bgr, MonitorSettings m, int phase)
    {
        if (!m.FalseColor && !m.ZebraEnabled && !m.FocusPeaking)
            return bgr.Clone();

        int h = bgr.Rows, w = bgr.Cols;
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);

        Mat outMat;
        if (m.FalseColor)
        {
            using var gray3 = new Mat();
            Cv2.CvtColor(gray, gray3, ColorConversionCodes.GRAY2BGR);
            outMat = new Mat();
            Cv2.LUT(gray3, _falseColorLut, outMat);
        }
        else
        {
            outMat = bgr.Clone();
        }

        if (m.ZebraEnabled && !m.FalseColor)
        {
            int thresh = Math.Clamp((int)Math.Round(Math.Clamp(m.ZebraThreshold, 10, 100) * 2.55) - 1, 1, 254);
            using var mask = new Mat();
            Cv2.Threshold(gray, mask, thresh, 255, ThresholdTypes.Binary);
            if (Cv2.CountNonZero(mask) > 0)
            {
                int shift = (phase * 2) % ZebraPeriod;
                var sheet = GetZebraSheet(h, w);
                using var roi = new Mat(sheet, new Rect(0, shift, w, h));
                roi.CopyTo(outMat, mask);
            }
        }

        if (m.FocusPeaking)
        {
            using var gx = new Mat();
            using var gy = new Mat();
            using var ax = new Mat();
            using var ay = new Mat();
            using var mag = new Mat();
            using var edges = new Mat();
            // Use signed 16-bit Sobel + ConvertScaleAbs so both bright->dark and dark->bright edges are kept.
            Cv2.Sobel(gray, gx, MatType.CV_16S, 1, 0, 3);
            Cv2.Sobel(gray, gy, MatType.CV_16S, 0, 1, 3);
            Cv2.ConvertScaleAbs(gx, ax);
            Cv2.ConvertScaleAbs(gy, ay);
            Cv2.Add(ax, ay, mag);
            Cv2.Threshold(mag, edges, Math.Max(12, m.PeakingThreshold), 255, ThresholdTypes.Binary);
            if (Cv2.CountNonZero(edges) > 0)
            {
                var fill = GetColorFill(h, w, m.PeakingColor);
                fill.CopyTo(outMat, edges);
            }
        }

        return outMat;
    }

    public Mat ComputeHistogramImage(Mat bgr, int width = 260, int height = 104)
    {
        using var small = new Mat();
        Cv2.Resize(bgr, small, new Size(256, 144), 0, 0, InterpolationFlags.Nearest);
        var canvas = new Mat(height, width, MatType.CV_8UC3, new Scalar(22, 25, 33));

        for (int x = 1; x < 4; x++)
            Cv2.Line(canvas, new Point(width * x / 4, 0), new Point(width * x / 4, height), new Scalar(38, 43, 55), 1);
        for (int y = 1; y < 3; y++)
            Cv2.Line(canvas, new Point(0, height * y / 3), new Point(width, height * y / 3), new Scalar(38, 43, 55), 1);

        const int bins = 64;
        var xs = new int[bins];
        for (int i = 0; i < bins; i++)
            xs[i] = (int)Math.Round(i * (width - 1.0) / (bins - 1.0));

        var channels = new (int Ch, Scalar Col)[]
        {
            (0, new Scalar(245, 130, 75)),
            (1, new Scalar(90, 220, 130)),
            (2, new Scalar(95, 95, 250)),
        };

        Rangef[] ranges = { new(0, 256) };
        int[] histSize = { bins };

        foreach (var (ch, col) in channels)
        {
            using var hist = new Mat();
            Cv2.CalcHist(new[] { small }, new[] { ch }, null, hist, 1, histSize, ranges);
            DrawHistCurve(canvas, hist, bins, xs, height, col);
        }

        using var gray = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        using var lhist = new Mat();
        Cv2.CalcHist(new[] { gray }, new[] { 0 }, null, lhist, 1, histSize, ranges);
        DrawHistCurve(canvas, lhist, bins, xs, height, new Scalar(235, 240, 248));
        return canvas;
    }

    private static void DrawHistCurve(Mat canvas, Mat hist, int bins, int[] xs, int height, Scalar col)
    {
        var vals = new float[bins];
        for (int i = 0; i < bins; i++) vals[i] = hist.Get<float>(i);
        var sorted = (float[])vals.Clone();
        Array.Sort(sorted);
        float peak = Math.Max(sorted[(int)(bins * 0.96f)], 1f);

        var pts = new Point[bins];
        for (int i = 0; i < bins; i++)
        {
            int py = height - 4 - Math.Clamp((int)(vals[i] / peak * (height - 12)), 0, height - 8);
            pts[i] = new Point(xs[i], py);
        }
        Cv2.Polylines(canvas, new[] { pts }, false, col, 1, LineTypes.AntiAlias);
    }

    public unsafe Mat ComputeWaveformImage(Mat bgr, int width = 260, int height = 104)
    {
        using var small = new Mat();
        Cv2.Resize(bgr, small, new Size(width, 96), 0, 0, InterpolationFlags.Nearest);
        using var gray = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);

        var acc = new int[height * width];
        int gStep = (int)gray.Step();
        byte* gBase = (byte*)gray.DataPointer;
        for (int y = 0; y < 96; y++)
        {
            byte* row = gBase + y * gStep;
            for (int x = 0; x < width; x++)
            {
                int r = height - 1 - (row[x] * (height - 1) / 255);
                acc[r * width + x]++;
            }
        }

        int nzCount = 0;
        for (int i = 0; i < acc.Length; i++) if (acc[i] > 0) nzCount++;
        float normDiv = 1f;
        if (nzCount > 0)
        {
            var nz = new int[nzCount];
            int k = 0;
            for (int i = 0; i < acc.Length; i++) if (acc[i] > 0) nz[k++] = acc[i];
            Array.Sort(nz);
            normDiv = Math.Max(nz[Math.Min(nzCount - 1, (int)(nzCount * 0.95f))], 1f);
        }

        var canvas = new Mat(height, width, MatType.CV_8UC3, new Scalar(20, 23, 30));
        foreach (int ire in new[] { 25, 50, 75 })
        {
            int gy = (int)Math.Round((height - 1) * (1.0 - ire / 100.0));
            Cv2.Line(canvas, new Point(0, gy), new Point(width, gy), new Scalar(42, 48, 60), 1);
        }

        int cStep = (int)canvas.Step();
        byte* cBase = (byte*)canvas.DataPointer;
        for (int r = 0; r < height; r++)
        {
            byte* row = cBase + r * cStep;
            int ro = r * width;
            for (int x = 0; x < width; x++)
            {
                int c = acc[ro + x];
                if (c <= 0) continue;
                double intensity = Math.Pow(Math.Clamp(c / normDiv, 0.0, 1.0), 0.65);
                int o = x * 3;
                row[o] = (byte)Math.Min(255, row[o] + (int)(intensity * 120));
                row[o + 1] = (byte)Math.Min(255, row[o + 1] + (int)(intensity * 240));
                row[o + 2] = (byte)Math.Min(255, row[o + 2] + (int)(intensity * 160));
            }
        }
        return canvas;
    }

    public void Dispose()
    {
        _falseColorLut.Dispose();
        foreach (var m in _zebraCache.Values) m.Dispose();
        _zebraCache.Clear();
        foreach (var m in _fillCache.Values) m.Dispose();
        _fillCache.Clear();
    }
}
