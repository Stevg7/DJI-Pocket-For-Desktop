using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using OpenCvSharp;
using OsmoMimo.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;

namespace OsmoMimo.Core.Media;

/// <summary>
/// Native WinRT MediaCapture + MediaFrameReader capture service with hardware H.264/MJPG decode,
/// generation guards, and stepped reconnect retries (0.55 / 0.90 / 1.40 / 2.00s).
/// </summary>
public sealed class MediaCaptureService : IDisposable
{
    public event Action<int, int, string>? Started;
    public event Action<int, int, string>? FirstFrameReady;
    public event Action<int, int, string>? Retrying;
    public event Action<FrameStats>? StatsUpdated;
    public event Action<string>? ErrorOccurred;
    public event Action? Stopped;

    private static readonly int[] RetryDelaysMs = { 550, 900, 1400, 2000 };

    private readonly object _frameLock = new();
    private Mat? _latestFrame;
    private byte[] _copyBuf = Array.Empty<byte>();
    private long _latestSeq;
    private long _latestTsTicks;

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private volatile bool _active;
    private int _generation;
    private CaptureConfig? _cfg;

    // FPS tracking
    private long _winStartTicks;
    private int _frameCount;
    private double _decodeMsAcc;
    private int _actualW, _actualH;
    private string _actualCodec = "H264";
    private bool _firstFrameEmitted;
    private bool _gotFrameThisTry;
    private int _runGen;
    private int _frameBusy;
    private TaskCompletionSource<string>? _streamEndedTcs;

    public bool IsRunning => _active;
    public CaptureConfig? CurrentConfig => _cfg;

    public void Start(CaptureConfig cfg)
    {
        Stop();
        int gen = Interlocked.Increment(ref _generation);
        _cfg = cfg;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
            _latestSeq = 0;
        }
        _workerTask = Task.Run(() => RunLoopAsync(cfg, gen, ct), ct);
    }

    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        try { _cts?.Cancel(); } catch { }
        try { _streamEndedTcs?.TrySetResult("cancelled"); } catch { }
        try { _workerTask?.Wait(3500); } catch { }
        _workerTask = null;
        _cts?.Dispose();
        _cts = null;
        _active = false;
    }

    /// <summary>Copies the latest decoded BGR24 frame if newer than lastSeq. Caller must Dispose returned Mat.</summary>
    public bool TryAcquireLatestFrame(ref long lastSeq, out Mat? frameClone)
    {
        lock (_frameLock)
        {
            if (_latestFrame == null || _latestFrame.IsDisposed || _latestSeq == lastSeq)
            {
                frameClone = null;
                return false;
            }
            lastSeq = _latestSeq;
            frameClone = _latestFrame.Clone();
            return true;
        }
    }

    private bool IsCancelled(int gen, CancellationToken ct) => ct.IsCancellationRequested || gen != Volatile.Read(ref _generation);

    private async Task RunLoopAsync(CaptureConfig cfg, int gen, CancellationToken ct)
    {
        _firstFrameEmitted = false;
        _runGen = gen;
        string lastError = "";

        try
        {
            for (int attempt = 1; attempt <= RetryDelaysMs.Length; attempt++)
            {
                if (IsCancelled(gen, ct)) return;
                try { await Task.Delay(RetryDelaysMs[attempt - 1], ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (IsCancelled(gen, ct)) return;

                MediaCapture? mc = null;
                MediaFrameReader? reader = null;
                _gotFrameThisTry = false;
                _streamEndedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

                try
                {
                    var groups = await MediaFrameSourceGroup.FindAllAsync().AsTask(ct).ConfigureAwait(false);
                    var group = groups.FirstOrDefault(g =>
                        (!string.IsNullOrEmpty(cfg.DevicePath) && g.Id.Contains(cfg.DevicePath.TrimStart('\\', '?'), StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(cfg.DeviceName) && g.DisplayName.Contains(cfg.DeviceName, StringComparison.OrdinalIgnoreCase))
                        || CameraProfiles.Detect(g.DisplayName, g.Id).IsDjiMatch);

                    if (group == null)
                        throw new InvalidOperationException("Target video source not found");

                    mc = new MediaCapture();
                    var settings = new MediaCaptureInitializationSettings
                    {
                        SourceGroup = group,
                        SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                        StreamingCaptureMode = StreamingCaptureMode.Video,
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    };
                    await mc.InitializeAsync(settings).AsTask(ct).ConfigureAwait(false);
                    if (IsCancelled(gen, ct)) return;

                    var colorSrc = mc.FrameSources.Values.FirstOrDefault(s =>
                        s.Info.SourceKind == MediaFrameSourceKind.Color);
                    if (colorSrc == null)
                        throw new InvalidOperationException("Camera does not expose a Color stream");

                    var chosenFmt = PickBestFormat(colorSrc, cfg);
                    if (chosenFmt != null)
                        await colorSrc.SetFormatAsync(chosenFmt).AsTask(ct).ConfigureAwait(false);

                    _actualW = chosenFmt != null ? (int)chosenFmt.VideoFormat.Width : cfg.Width;
                    _actualH = chosenFmt != null ? (int)chosenFmt.VideoFormat.Height : cfg.Height;
                    _actualCodec = string.IsNullOrWhiteSpace(cfg.Codec) ? "H264" : cfg.Codec.ToUpperInvariant();
                    _winStartTicks = Stopwatch.GetTimestamp();
                    _frameCount = 0;
                    _decodeMsAcc = 0;

                    reader = await mc.CreateFrameReaderAsync(colorSrc).AsTask(ct).ConfigureAwait(false);
                    reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
                    reader.FrameArrived += OnFrameArrived;
                    mc.Failed += OnMediaCaptureFailed;

                    var status = await reader.StartAsync().AsTask(ct).ConfigureAwait(false);
                    if (status != MediaFrameReaderStartStatus.Success)
                        throw new InvalidOperationException($"MediaFrameReader start failed: {status}");

                    _active = true;
                    Started?.Invoke(_actualW, _actualH, _actualCodec);

                    // Wait for cancellation or unexpected error/EOF
                    using var reg = ct.Register(() => _streamEndedTcs.TrySetResult("cancelled"));
                    string reason = await _streamEndedTcs.Task.ConfigureAwait(false);
                    if (reason == "cancelled" || IsCancelled(gen, ct)) return;
                    lastError = reason;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
                finally
                {
                    _active = false;
                    if (reader != null)
                    {
                        reader.FrameArrived -= OnFrameArrived;
                        try { await reader.StopAsync(); } catch { }
                        reader.Dispose();
                    }
                    if (mc != null)
                    {
                        mc.Failed -= OnMediaCaptureFailed;
                        try { mc.Dispose(); } catch { }
                    }
                }

                if (IsCancelled(gen, ct)) return;
                if (attempt < RetryDelaysMs.Length)
                    Retrying?.Invoke(attempt + 1, RetryDelaysMs.Length, lastError);
            }

            if (!IsCancelled(gen, ct))
                ErrorOccurred?.Invoke(string.IsNullOrEmpty(lastError)
                    ? $"Failed to open {cfg.Width}×{cfg.Height} {cfg.Codec}"
                    : lastError);
        }
        finally
        {
            if (gen == Volatile.Read(ref _generation))
            {
                _active = false;
                Stopped?.Invoke();
            }
        }
    }

    private void OnMediaCaptureFailed(MediaCapture sender, MediaCaptureFailedEventArgs args)
    {
        _streamEndedTcs?.TrySetResult(string.IsNullOrEmpty(args.Message) ? "Stream interrupted" : args.Message);
    }

    private static MediaFrameFormat? PickBestFormat(MediaFrameSource source, CaptureConfig cfg)
    {
        // Windows Media Foundation surfaces Pocket 3's H.264 stream decoded as NV12; MJPG stays MJPG.
        string targetSub = cfg.Codec.Equals("MJPG", StringComparison.OrdinalIgnoreCase) ? "MJPG" : "NV12";
        var fmts = source.SupportedFormats.ToList();
        if (fmts.Count == 0) return null;

        double Score(MediaFrameFormat f)
        {
            double s = 0;
            if (f.VideoFormat.Width == (uint)cfg.Width && f.VideoFormat.Height == (uint)cfg.Height) s += 1000;
            else s -= Math.Abs((int)f.VideoFormat.Width - cfg.Width) * 0.05 + Math.Abs((int)f.VideoFormat.Height - cfg.Height) * 0.05;

            double fps = f.FrameRate.Denominator > 0 ? f.FrameRate.Numerator / (double)f.FrameRate.Denominator : 0;
            s -= Math.Abs(fps - cfg.Fps) * 10.0;

            string sub = f.Subtype.ToUpperInvariant();
            if (sub.Contains(targetSub)) s += 200;
            else if (sub.Contains("H264") && targetSub == "NV12") s += 180;
            return s;
        }
        return fmts.OrderByDescending(Score).FirstOrDefault();
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (_runGen != Volatile.Read(ref _generation)) return;
        // Prevent overlapping MTA callbacks from concurrently writing the shared _copyBuf
        if (Interlocked.CompareExchange(ref _frameBusy, 1, 0) != 0) return;
        try
        {
            long t0 = Stopwatch.GetTimestamp();
            using var frame = sender.TryAcquireLatestFrame();
            var sb = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (sb == null) return;

            int w = sb.PixelWidth, h = sb.PixelHeight;
            Mat bgr;
            if (sb.BitmapPixelFormat == BitmapPixelFormat.Nv12)
            {
                int needed = w * h * 3 / 2;
                if (_copyBuf.Length < needed) _copyBuf = new byte[needed];
                sb.CopyToBuffer(_copyBuf.AsBuffer(0, needed));
                using var nv12 = new Mat(h + h / 2, w, MatType.CV_8UC1);
                Marshal.Copy(_copyBuf, 0, nv12.Data, needed);
                bgr = new Mat();
                Cv2.CvtColor(nv12, bgr, ColorConversionCodes.YUV2BGR_NV12);
            }
            else
            {
                SoftwareBitmap converted = sb;
                bool needDispose = false;
                if (sb.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || sb.BitmapAlphaMode == BitmapAlphaMode.Premultiplied)
                {
                    converted = SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                    needDispose = true;
                }
                try
                {
                    int needed = w * h * 4;
                    if (_copyBuf.Length < needed) _copyBuf = new byte[needed];
                    converted.CopyToBuffer(_copyBuf.AsBuffer(0, needed));
                    using var bgra = new Mat(h, w, MatType.CV_8UC4);
                    Marshal.Copy(_copyBuf, 0, bgra.Data, needed);
                    bgr = new Mat();
                    Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
                }
                finally { if (needDispose) converted.Dispose(); }
            }

            double dtMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            _decodeMsAcc += dtMs;

            if (_actualW != w || _actualH != h)
            {
                _actualW = w; _actualH = h;
                Started?.Invoke(_actualW, _actualH, _actualCodec);
            }

            lock (_frameLock)
            {
                _latestFrame?.Dispose();
                _latestFrame = bgr;
                _latestSeq++;
                _latestTsTicks = Stopwatch.GetTimestamp();
            }

            if (!_gotFrameThisTry)
            {
                _gotFrameThisTry = true;
                if (!_firstFrameEmitted)
                {
                    _firstFrameEmitted = true;
                    FirstFrameReady?.Invoke(_actualW, _actualH, _actualCodec);
                }
            }

            _frameCount++;
            long now = Stopwatch.GetTimestamp();
            double elapsed = (now - _winStartTicks) / (double)Stopwatch.Frequency;
            if (elapsed >= 0.5)
            {
                StatsUpdated?.Invoke(new FrameStats(
                    Math.Round(_frameCount / elapsed, 1),
                    _actualW, _actualH, _actualCodec,
                    Math.Round(_decodeMsAcc / Math.Max(1, _frameCount), 1)));
                _winStartTicks = now;
                _frameCount = 0;
                _decodeMsAcc = 0;
            }
        }
        catch { }
        finally
        {
            Volatile.Write(ref _frameBusy, 0);
        }
    }

    public void Dispose()
    {
        Stop();
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
    }
}
