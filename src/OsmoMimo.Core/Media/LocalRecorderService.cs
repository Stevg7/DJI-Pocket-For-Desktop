using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace OsmoMimo.Core.Media;

/// <summary>Local MP4/MKV video + audio recorder piping BGR24 frames into ffmpeg.exe.</summary>
public sealed class LocalRecorderService : IDisposable
{
    public event Action<bool, string>? StateChanged;
    public event Action<string>? WarningOccurred;
    public event Action<string>? ErrorOccurred;

    private Process? _proc;
    private Thread? _writerThread;
    private Thread? _stderrThread;
    private BlockingCollection<byte[]?>? _queue;
    private readonly List<string> _stderrLines = new();
    private readonly object _errLock = new();

    private volatile bool _recording;
    private volatile bool _stopping;
    private string _filePath = "";
    private int _width, _height;
    private long _startTicks;
    private int _dropped;

    public bool IsRecording => _recording;
    public string FilePath => _filePath;
    public int Width => _width;
    public int Height => _height;
    public int DroppedFrames => _dropped;
    public double ElapsedSeconds => _recording
        ? (Stopwatch.GetTimestamp() - _startTicks) / (double)Stopwatch.Frequency
        : 0.0;

    public string? Start(
        string saveDir,
        int width,
        int height,
        int fps,
        string container = "mp4",
        int bitrateMbps = 16,
        string audioDevice = "",
        string filePrefix = "Osmo")
    {
        if (_recording) return _filePath;

        var ffmpeg = FfmpegLocator.Find();
        if (ffmpeg == null)
        {
            ErrorOccurred?.Invoke("ffmpeg.exe not found; cannot record local video");
            return null;
        }

        Directory.CreateDirectory(saveDir);
        string ext = string.Equals(container, "mkv", StringComparison.OrdinalIgnoreCase) ? "mkv" : "mp4";
        string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string safePrefix = string.IsNullOrWhiteSpace(filePrefix) ? "Osmo" : filePrefix.Trim();
        string outPath = Path.Combine(saveDir, $"{safePrefix}_{ts}.{ext}");

        var (ok, errTxt) = TryLaunchFfmpeg(ffmpeg, outPath, width, height, fps, ext, bitrateMbps, audioDevice);
        if (!ok && !string.IsNullOrWhiteSpace(audioDevice))
        {
            // DirectShow audio device names can be truncated (31 chars) or differ from WASAPI friendly names.
            // Fall back cleanly to video-only recording instead of failing the entire session.
            WarningOccurred?.Invoke($"麦克风打开失败，已自动降级为无声录制：{(string.IsNullOrEmpty(errTxt) ? audioDevice : errTxt)}");
            (ok, errTxt) = TryLaunchFfmpeg(ffmpeg, outPath, width, height, fps, ext, bitrateMbps, "");
        }

        if (!ok)
        {
            ErrorOccurred?.Invoke($"启动录制失败：{(string.IsNullOrEmpty(errTxt) ? "FFmpeg 立即退出" : errTxt)}");
            return null;
        }

        StateChanged?.Invoke(true, _filePath);
        return _filePath;
    }

    private (bool Ok, string Error) TryLaunchFfmpeg(
        string ffmpeg,
        string outPath,
        int width,
        int height,
        int fps,
        string ext,
        int bitrateMbps,
        string audioDevice)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        var args = psi.ArgumentList;
        args.Add("-y");
        args.Add("-hide_banner");
        args.Add("-loglevel"); args.Add("error");
        args.Add("-f"); args.Add("rawvideo");
        args.Add("-pix_fmt"); args.Add("bgr24");
        args.Add("-s"); args.Add($"{width}x{height}");
        args.Add("-r"); args.Add(Math.Max(1, fps).ToString());
        args.Add("-i"); args.Add("pipe:0");

        if (!string.IsNullOrWhiteSpace(audioDevice))
        {
            args.Add("-thread_queue_size"); args.Add("512");
            args.Add("-f"); args.Add("dshow");
            args.Add("-i"); args.Add($"audio={audioDevice}");
            args.Add("-c:a"); args.Add("aac");
            args.Add("-b:a"); args.Add("192k");
        }

        args.Add("-c:v"); args.Add("libx264");
        args.Add("-preset"); args.Add("veryfast");
        args.Add("-tune"); args.Add("zerolatency");
        args.Add("-pix_fmt"); args.Add("yuv420p");
        args.Add("-b:v"); args.Add($"{Math.Max(2, bitrateMbps)}M");
        if (ext == "mp4")
        {
            args.Add("-movflags"); args.Add("+faststart");
        }
        if (!string.IsNullOrWhiteSpace(audioDevice))
        {
            args.Add("-shortest");
        }
        args.Add(outPath);

        lock (_errLock) { _stderrLines.Clear(); }
        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        if (proc == null)
            return (false, "启动 FFmpeg 进程失败");

        _proc = proc;
        _width = width;
        _height = height;
        _filePath = outPath;
        _dropped = 0;
        _stopping = false;
        _recording = true;
        _startTicks = Stopwatch.GetTimestamp();
        _queue = new BlockingCollection<byte[]?>(24);

        var qRef = _queue;
        _stderrThread = new Thread(() => DrainStderr(proc)) { IsBackground = true, Name = "RecorderStderr" };
        _stderrThread.Start();

        _writerThread = new Thread(() => WriterLoop(proc, qRef)) { IsBackground = true, Name = "RecorderWriter" };
        _writerThread.Start();

        Thread.Sleep(!string.IsNullOrWhiteSpace(audioDevice) ? 550 : 200);
        if (proc.HasExited)
        {
            _stopping = true;
            _recording = false;
            try { _queue.CompleteAdding(); } catch { }
            _writerThread.Join(1000);
            _writerThread = null;
            _stderrThread.Join(1000);
            _stderrThread = null;
            _proc = null;
            _queue.Dispose();
            _queue = null;
            string errTxt;
            lock (_errLock) { errTxt = string.Join(" ", _stderrLines).Trim(); }
            if (errTxt.Length > 220) errTxt = errTxt[..220];
            try { proc.Dispose(); } catch { }
            return (false, errTxt);
        }
        return (true, "");
    }

    public unsafe void PushFrame(Mat bgr)
    {
        if (!_recording || _queue == null || bgr.Empty()) return;
        Mat src = bgr;
        Mat? resized = null;
        try
        {
            if (bgr.Cols != _width || bgr.Rows != _height || bgr.Type() != MatType.CV_8UC3)
            {
                if (bgr.Type() != MatType.CV_8UC3 || _width <= 0 || _height <= 0) return;
                resized = new Mat();
                Cv2.Resize(bgr, resized, new Size(_width, _height), 0, 0, InterpolationFlags.Linear);
                src = resized;
            }
            int len = _width * _height * 3;
            var buf = new byte[len];
            if (src.IsContinuous())
            {
                System.Runtime.InteropServices.Marshal.Copy(src.Data, buf, 0, len);
            }
            else
            {
                int rowBytes = _width * 3;
                int step = (int)src.Step();
                byte* basePtr = (byte*)src.DataPointer;
                for (int y = 0; y < _height; y++)
                    System.Runtime.InteropServices.Marshal.Copy((IntPtr)(basePtr + y * step), buf, y * rowBytes, rowBytes);
            }
            try
            {
                if (!_queue.TryAdd(buf))
                    Interlocked.Increment(ref _dropped);
            }
            catch (InvalidOperationException) { }
        }
        finally
        {
            resized?.Dispose();
        }
    }

    public void Stop()
    {
        if (!_recording && _proc == null) return;
        bool wasRec = _recording;
        _stopping = true;
        _recording = false;
        try { _queue?.TryAdd(null, 800); } catch { }
        _writerThread?.Join(4000);
        _writerThread = null;

        var proc = _proc;
        _proc = null;
        if (proc != null)
        {
            try { proc.StandardInput.Close(); } catch { }
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(); } catch { }
            }
            _stderrThread?.Join(1000);
            _stderrThread = null;
            if (proc.ExitCode != 0)
            {
                string err;
                lock (_errLock) { err = string.Join(" ", _stderrLines).Trim(); }
                if (!string.IsNullOrEmpty(err))
                    ErrorOccurred?.Invoke($"录制异常退出: {(err.Length > 240 ? err[..240] : err)}");
            }
            proc.Dispose();
        }
        _queue?.Dispose();
        _queue = null;
        if (wasRec) StateChanged?.Invoke(false, _filePath);
    }

    private void DrainStderr(Process proc)
    {
        try
        {
            while (proc.StandardError.ReadLine() is { } line)
            {
                line = line.Trim();
                if (line.Length == 0) continue;
                lock (_errLock)
                {
                    if (_stderrLines.Count < 20) _stderrLines.Add(line);
                }
            }
        }
        catch { }
    }

    private void WriterLoop(Process proc, BlockingCollection<byte[]?> queue)
    {
        bool failed = false;
        try
        {
            var stdin = proc.StandardInput.BaseStream;
            foreach (var item in queue.GetConsumingEnumerable())
            {
                if (item == null) break;
                stdin.Write(item, 0, item.Length);
            }
            stdin.Flush();
        }
        catch
        {
            failed = true;
        }

        if (failed && !_stopping)
        {
            _recording = false;
            try { proc.WaitForExit(2000); } catch { }
            _stderrThread?.Join(1000);
            string err;
            lock (_errLock) { err = string.Join(" ", _stderrLines).Trim(); }
            if (err.Length > 220) err = err[..220];
            ErrorOccurred?.Invoke($"录制中断：{(string.IsNullOrEmpty(err) ? "FFmpeg 管道已断开" : err)}");
            StateChanged?.Invoke(false, _filePath);
        }
    }

    public void Dispose() => Stop();
}
