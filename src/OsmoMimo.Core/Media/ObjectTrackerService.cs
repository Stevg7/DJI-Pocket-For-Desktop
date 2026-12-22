using System.Diagnostics;
using OpenCvSharp;
using OpenCvSharp.Tracking;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Media.FaceAnalysis;

namespace OsmoMimo.Core.Media;

/// <summary>
/// Unified arbitrary-object tracker (OpenCvSharp CSRT / KCF) + native Windows FaceDetector
/// with smooth C0 deadzone visual-servo velocity output tuned for Pocket 3's ~80-100ms servo loop.
/// </summary>
public sealed class ObjectTrackerService : IDisposable
{
    private Tracker? _cvTracker;
    private double _trackerScale = 1.0;
    private string _trackerAlgo = "csrt";
    private string _activeMode = "none"; // none | object | face
    private (double X, double Y, double W, double H)? _smoothedBox;
    private double _targetBoxRatio = 0.24;
    private long? _lostSinceTicks;
    private int _missedFrames;
    private (double X, double Y)? _lockedCenter;
    private double _velPan, _velTilt, _velZoom;

    private FaceDetector? _faceDetector;
    private bool _faceInitTried;

    public string ActiveMode => _activeMode;
    public bool HasObjectRoi => _cvTracker != null && _activeMode == "object";

    public void Reset()
    {
        _cvTracker?.Dispose();
        _cvTracker = null;
        _activeMode = "none";
        _smoothedBox = null;
        _lostSinceTicks = null;
        _missedFrames = 0;
        _lockedCenter = null;
        _velPan = _velTilt = _velZoom = 0;
    }

    public void SetTargetPoint(double normX, double normY) => _lockedCenter = (normX, normY);

    public bool InitObjectRoi(Mat bgr, NormRect norm, string algorithm = "csrt")
    {
        int fw = bgr.Cols, fh = bgr.Rows;
        double x1 = Math.Clamp(norm.X, 0.0, 1.0);
        double y1 = Math.Clamp(norm.Y, 0.0, 1.0);
        double x2 = Math.Clamp(norm.X + norm.Width, 0.0, 1.0);
        double y2 = Math.Clamp(norm.Y + norm.Height, 0.0, 1.0);
        if ((x2 - x1) < 0.025 || (y2 - y1) < 0.025) return false;

        string algo = string.IsNullOrEmpty(algorithm) ? "csrt" : algorithm.ToLowerInvariant();
        double targetW = algo == "csrt" ? 540.0 : 640.0;
        double scale = Math.Min(1.0, targetW / Math.Max(fw, 1));
        int dw = Math.Max(160, (int)Math.Round(fw * scale));
        int dh = Math.Max(90, (int)Math.Round(fh * scale));

        using var small = new Mat();
        Cv2.Resize(bgr, small, new Size(dw, dh), 0, 0, InterpolationFlags.Area);

        int rx = Math.Clamp((int)Math.Round(x1 * dw), 0, dw - 12);
        int ry = Math.Clamp((int)Math.Round(y1 * dh), 0, dh - 12);
        int rw = Math.Clamp((int)Math.Round((x2 - x1) * dw), 12, dw - rx);
        int rh = Math.Clamp((int)Math.Round((y2 - y1) * dh), 12, dh - ry);

        Tracker? tracker = null;
        try
        {
            tracker = algo == "kcf" ? TrackerKCF.Create() : TrackerCSRT.Create();
            tracker.Init(small, new Rect(rx, ry, rw, rh));
        }
        catch
        {
            tracker?.Dispose();
            return false;
        }

        _cvTracker?.Dispose();
        _cvTracker = tracker;
        _trackerScale = scale;
        _trackerAlgo = algo;
        _activeMode = "object";
        _smoothedBox = (x1 * fw, y1 * fh, (x2 - x1) * fw, (y2 - y1) * fh);
        _targetBoxRatio = Math.Clamp(y2 - y1, 0.08, 0.75);
        _lostSinceTicks = null;
        _missedFrames = 0;
        _velPan = _velTilt = _velZoom = 0;
        return true;
    }

    public TrackResult Update(Mat bgr, TrackingSettings s)
    {
        if (!s.Enabled)
        {
            Reset();
            return new TrackResult { State = "idle" };
        }
        return s.Mode == "object" ? UpdateObject(bgr, s) : UpdateFace(bgr, s);
    }

    private (double Tx, double Ty) ComputeTargetPoint(TrackingSettings s, bool isFace)
    {
        double tx = s.Framing switch { "left" => 0.36, "right" => 0.64, _ => 0.5 };
        double ty = isFace ? Math.Clamp(s.Headroom, 0.20, 0.60) : Math.Clamp(s.TargetY, 0.20, 0.80);
        return (tx, ty);
    }

    private (double Vp, double Vt, double Vz, (double X, double Y) Pt) ComputeVelocity(
        (double X, double Y, double W, double H) box, int fw, int fh, TrackingSettings s, bool isFace)
    {
        double cx = (box.X + box.W * 0.5) / Math.Max(1, fw);
        double cy = (box.Y + box.H * 0.5) / Math.Max(1, fh);
        var (tx, ty) = ComputeTargetPoint(s, isFace);
        double dz = Math.Max(0.02, s.Deadzone);
        double errX = cx - tx, errY = cy - ty;

        double ex = Math.Sign(errX) * Math.Max(0.0, Math.Abs(errX) - dz);
        double ey = Math.Sign(errY) * Math.Max(0.0, Math.Abs(errY) - dz);

        // +pan turns right (chases errX > 0), +tilt turns up (chases errY < 0)
        double targetPan = Math.Clamp(ex * 112.0 * s.Sensitivity, -60.0, 60.0);
        double targetTilt = Math.Clamp(-ey * 86.0 * s.Sensitivity, -45.0, 45.0);
        double targetZoom = 0.0;
        if (s.AutoZoom)
        {
            double ratio = box.H / Math.Max(1, fh);
            double desired = isFace ? s.TargetFaceRatio : _targetBoxRatio;
            double zErr = desired - ratio;
            if (Math.Abs(zErr) > 0.05)
                targetZoom = Math.Clamp(Math.Sign(zErr) * (Math.Abs(zErr) - 0.05) * 165.0 * s.Sensitivity, -36.0, 36.0);
        }

        const double alpha = 0.48;
        _velPan = _velPan * (1.0 - alpha) + targetPan * alpha;
        _velTilt = _velTilt * (1.0 - alpha) + targetTilt * alpha;
        _velZoom = _velZoom * (1.0 - alpha) + targetZoom * alpha;
        if (Math.Abs(_velPan) < 0.35) _velPan = 0;
        if (Math.Abs(_velTilt) < 0.35) _velTilt = 0;
        if (Math.Abs(_velZoom) < 0.35) _velZoom = 0;
        return (_velPan, _velTilt, _velZoom, (tx, ty));
    }

    private (double, double, double) DecayVelocity()
    {
        _velPan *= 0.6; _velTilt *= 0.6; _velZoom *= 0.6;
        if (Math.Abs(_velPan) < 0.4) _velPan = 0;
        if (Math.Abs(_velTilt) < 0.4) _velTilt = 0;
        if (Math.Abs(_velZoom) < 0.4) _velZoom = 0;
        return (_velPan, _velTilt, _velZoom);
    }

    private TrackResult UpdateObject(Mat bgr, TrackingSettings s)
    {
        if (_cvTracker == null)
        {
            var (vp, vt, vz) = DecayVelocity();
            return new TrackResult { State = "idle", TargetNorm = ComputeTargetPoint(s, false), VelPan = vp, VelTilt = vt, VelZoom = vz };
        }

        int fw = bgr.Cols, fh = bgr.Rows;
        double scale = _trackerScale;
        int dw = Math.Max(160, (int)Math.Round(fw * scale));
        int dh = Math.Max(90, (int)Math.Round(fh * scale));
        using var small = new Mat();
        Cv2.Resize(bgr, small, new Size(dw, dh), 0, 0, InterpolationFlags.Area);

        Rect rawBox = default;
        bool ok = false;
        try { ok = _cvTracker.Update(small, ref rawBox); } catch { ok = false; }

        if (ok)
        {
            ok = rawBox.Width >= 10 && rawBox.Height >= 10
                 && rawBox.Width <= dw * 0.94 && rawBox.Height <= dh * 0.94
                 && (rawBox.X + rawBox.Width) > 4 && (rawBox.Y + rawBox.Height) > 4
                 && rawBox.X < dw - 4 && rawBox.Y < dh - 4;
        }

        var targetPt = ComputeTargetPoint(s, false);
        if (!ok)
        {
            long now = Stopwatch.GetTimestamp();
            _lostSinceTicks ??= now;
            double lostSec = (now - _lostSinceTicks.Value) / (double)Stopwatch.Frequency;
            var (vp, vt, vz) = DecayVelocity();
            TrackRect? b = _smoothedBox.HasValue ? ToIntRect(_smoothedBox.Value) : null;
            return new TrackResult
            {
                Box = b, State = "lost",
                Label = lostSec > 1.8 ? Loc.T("track_label_lost_hint") : Loc.T("track_label_lost"),
                TargetNorm = targetPt,
                VelPan = lostSec > 1.8 ? 0 : vp,
                VelTilt = lostSec > 1.8 ? 0 : vt,
                VelZoom = lostSec > 1.8 ? 0 : vz,
            };
        }

        _lostSinceTicks = null;
        var cur = (rawBox.X / scale, rawBox.Y / scale, rawBox.Width / scale, rawBox.Height / scale);
        const double alpha = 0.55;
        _smoothedBox = _smoothedBox.HasValue
            ? (alpha * cur.Item1 + (1 - alpha) * _smoothedBox.Value.X,
               alpha * cur.Item2 + (1 - alpha) * _smoothedBox.Value.Y,
               alpha * cur.Item3 + (1 - alpha) * _smoothedBox.Value.W,
               alpha * cur.Item4 + (1 - alpha) * _smoothedBox.Value.H)
            : cur;

        var vel = ComputeVelocity(_smoothedBox.Value, fw, fh, s, false);
        return new TrackResult
        {
            Box = ToIntRect(_smoothedBox.Value),
            State = "tracking",
            Label = Loc.F("track_label_obj", _trackerAlgo.ToUpperInvariant()),
            TargetNorm = vel.Pt,
            VelPan = vel.Vp, VelTilt = vel.Vt, VelZoom = vel.Vz,
        };
    }

    private TrackResult UpdateFace(Mat bgr, TrackingSettings s)
    {
        _activeMode = "face";
        var targetPt = ComputeTargetPoint(s, true);
        if (!_faceInitTried)
        {
            _faceInitTried = true;
            try
            {
                if (FaceDetector.IsSupported)
                    _faceDetector = FaceDetector.CreateAsync().GetAwaiter().GetResult();
            }
            catch { _faceDetector = null; }
        }
        if (_faceDetector == null)
            return new TrackResult { State = "lost", Label = Loc.T("track_label_no_facedetector"), TargetNorm = targetPt };

        int fw = bgr.Cols, fh = bgr.Rows;
        double scale = Math.Min(1.0, 480.0 / Math.Max(fw, 1));
        int dw = Math.Max(160, (int)Math.Round(fw * scale));
        int dh = Math.Max(90, (int)Math.Round(fh * scale));

        using var small = new Mat();
        Cv2.Resize(bgr, small, new Size(dw, dh), 0, 0, InterpolationFlags.Area);
        using var gray = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);

        IList<DetectedFace>? faces = null;
        try
        {
            int len = dw * dh;
            var bytes = new byte[len];
            if (gray.IsContinuous())
                System.Runtime.InteropServices.Marshal.Copy(gray.Data, bytes, 0, len);
            else
            {
                int step = (int)gray.Step();
                for (int y = 0; y < dh; y++)
                    System.Runtime.InteropServices.Marshal.Copy(gray.Data + y * step, bytes, y * dw, dw);
            }
            var sb = new SoftwareBitmap(BitmapPixelFormat.Gray8, dw, dh);
            sb.CopyFromBuffer(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
            try { faces = _faceDetector.DetectFacesAsync(sb).GetAwaiter().GetResult(); }
            finally { sb.Dispose(); }
        }
        catch { }

        (double X, double Y, double W, double H)? chosen = null;
        if (faces != null && faces.Count > 0)
        {
            if (_smoothedBox.HasValue)
            {
                double pcx = _smoothedBox.Value.X + _smoothedBox.Value.W * 0.5;
                double pcy = _smoothedBox.Value.Y + _smoothedBox.Value.H * 0.5;
                if (_lockedCenter.HasValue)
                {
                    pcx = _lockedCenter.Value.X * fw;
                    pcy = _lockedCenter.Value.Y * fh;
                    _lockedCenter = null;
                }
                double best = double.MaxValue;
                foreach (var f in faces)
                {
                    var b = f.FaceBox;
                    double x = b.X / scale, y = b.Y / scale, w = b.Width / scale, h = b.Height / scale;
                    double cx = x + w * 0.5, cy = y + h * 0.5;
                    double score = Math.Sqrt((cx - pcx) * (cx - pcx) + (cy - pcy) * (cy - pcy)) - w * 0.25;
                    if (score < best) { best = score; chosen = (x, y, w, h); }
                }
            }
            else
            {
                var biggest = faces.OrderByDescending(f => f.FaceBox.Width * f.FaceBox.Height).First().FaceBox;
                chosen = (biggest.X / scale, biggest.Y / scale, biggest.Width / scale, biggest.Height / scale);
            }
        }

        if (chosen.HasValue)
        {
            _missedFrames = 0;
            const double alpha = 0.45;
            _smoothedBox = _smoothedBox.HasValue
                ? (alpha * chosen.Value.X + (1 - alpha) * _smoothedBox.Value.X,
                   alpha * chosen.Value.Y + (1 - alpha) * _smoothedBox.Value.Y,
                   alpha * chosen.Value.W + (1 - alpha) * _smoothedBox.Value.W,
                   alpha * chosen.Value.H + (1 - alpha) * _smoothedBox.Value.H)
                : chosen.Value;
            var vel = ComputeVelocity(_smoothedBox.Value, fw, fh, s, true);
            return new TrackResult
            {
                Box = ToIntRect(_smoothedBox.Value), State = "tracking", Label = Loc.T("track_label_face"),
                TargetNorm = vel.Pt, VelPan = vel.Vp, VelTilt = vel.Vt, VelZoom = vel.Vz,
            };
        }

        _missedFrames++;
        var (vp, vt, vz) = DecayVelocity();
        if (_missedFrames > 12)
        {
            _smoothedBox = null;
            return new TrackResult { State = "lost", Label = Loc.T("track_label_no_face"), TargetNorm = targetPt, VelPan = vp, VelTilt = vt, VelZoom = vz };
        }
        return new TrackResult
        {
            Box = _smoothedBox.HasValue ? ToIntRect(_smoothedBox.Value) : null,
            State = "lost", Label = Loc.T("track_label_face_lost"), TargetNorm = targetPt, VelPan = vp, VelTilt = vt, VelZoom = vz,
        };
    }

    private static TrackRect ToIntRect((double X, double Y, double W, double H) b) =>
        new((int)Math.Round(b.X), (int)Math.Round(b.Y), (int)Math.Round(b.W), (int)Math.Round(b.H));

    public void Dispose() => Reset();
}
