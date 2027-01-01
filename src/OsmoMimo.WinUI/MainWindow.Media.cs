using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using OpenCvSharp;
using OsmoMimo.Core.Localization;
using OsmoMimo.Core.Models;
using OsmoMimo.WinUI.Windows;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace OsmoMimo.WinUI;

public sealed partial class MainWindow
{
    private readonly object _processedLock = new();
    private Thread? _pipelineThread;
    private volatile bool _pipelineRunning;
    private byte[]? _pendingMainBgra;
    private int _pendingMainW, _pendingMainH, _pendingFullW, _pendingFullH;
    private long _pendingMainSeq, _shownMainSeq;
    private byte[]? _pendingHistBgra;
    private int _pendingHistW, _pendingHistH;
    private long _pendingHistSeq, _shownHistSeq;
    private byte[]? _pendingWaveBgra;
    private int _pendingWaveW, _pendingWaveH;
    private long _pendingWaveSeq, _shownWaveSeq;
    private byte[]? _writeMainBgra, _writeHistBgra, _writeWaveBgra;
    private TrackRect? _pendingTrackBox;
    private string _pendingTrackState = "idle";
    private string _pendingTrackLabel = "";
    private (double X, double Y)? _pendingTrackTarget;
    private int _pendingPreviewW, _pendingPreviewH;
    private TrackResult? _pendingTrackResult;
    private long _pendingTrackUiSeq, _shownTrackUiSeq;
    private volatile int _lastDisplayFullW, _lastDisplayFullH;

    private void StartFramePipeline()
    {
        if (_pipelineRunning) return;
        _pipelineRunning = true;
        _pipelineThread = new Thread(FramePipelineLoop)
        {
            IsBackground = true,
            Name = "FramePipelineLoop",
        };
        _pipelineThread.SetApartmentState(ApartmentState.MTA);
        _pipelineThread.Start();
    }

    private void StopFramePipeline()
    {
        _pipelineRunning = false;
        _pipelineThread?.Join(1000);
        _pipelineThread = null;
    }

    private static ColorSettings SnapshotColor(ColorSettings s) => new()
    {
        Profile = s.Profile,
        LutPath = s.LutPath,
        LutIntensity = s.LutIntensity,
        Ev = s.Ev,
        Brightness = s.Brightness,
        Contrast = s.Contrast,
        Saturation = s.Saturation,
        Gamma = s.Gamma,
        Temperature = s.Temperature,
        Tint = s.Tint,
        Sharpness = s.Sharpness,
        MirrorH = s.MirrorH,
        FlipV = s.FlipV,
        RotateDeg = s.RotateDeg,
    };

    private static MonitorSettings SnapshotMonitor(MonitorSettings m) => new()
    {
        GridMode = m.GridMode,
        ZebraEnabled = m.ZebraEnabled,
        ZebraThreshold = m.ZebraThreshold,
        FalseColor = m.FalseColor,
        FocusPeaking = m.FocusPeaking,
        PeakingColor = m.PeakingColor,
        PeakingThreshold = m.PeakingThreshold,
        ShowHistogram = m.ShowHistogram,
        ShowWaveform = m.ShowWaveform,
        ShowHud = m.ShowHud,
    };

    private static TrackingSettings SnapshotTracking(TrackingSettings t) => new()
    {
        Enabled = t.Enabled,
        Mode = t.Mode,
        Algorithm = t.Algorithm,
        Framing = t.Framing,
        Headroom = t.Headroom,
        TargetY = t.TargetY,
        Sensitivity = t.Sensitivity,
        Deadzone = t.Deadzone,
        AutoZoom = t.AutoZoom,
        TargetFaceRatio = t.TargetFaceRatio,
    };

    private static byte[] CopyMatToBgraBuffer(Mat bgr, ref byte[]? reusable)
    {
        int w = bgr.Cols, h = bgr.Rows;
        int len = w * h * 4;
        if (reusable == null || reusable.Length != len)
            reusable = new byte[len];
        using var bgra = new Mat();
        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
        if (bgra.IsContinuous())
        {
            System.Runtime.InteropServices.Marshal.Copy(bgra.Data, reusable, 0, len);
        }
        else
        {
            int rowBytes = w * 4;
            int step = (int)bgra.Step();
            for (int y = 0; y < h; y++)
                System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(bgra.Data, y * step), reusable, y * rowBytes, rowBytes);
        }
        return reusable;
    }

    private void FramePipelineLoop()
    {
        while (_pipelineRunning)
        {
            Mat? raw;
            bool wifiActive = _useWifiVideo && _wifi.IsConnected;
            bool gotFrame;
            if (wifiActive)
            {
                long seq = Interlocked.Read(ref _lastWifiFrameSeq);
                gotFrame = _wifi.TryAcquireLatestFrame(ref seq, out raw);
                if (gotFrame) Interlocked.Exchange(ref _lastWifiFrameSeq, seq);
            }
            else
            {
                long seq = Interlocked.Read(ref _lastFrameSeq);
                gotFrame = _capture.TryAcquireLatestFrame(ref seq, out raw);
                if (gotFrame) Interlocked.Exchange(ref _lastFrameSeq, seq);
            }

            if (!gotFrame || raw == null)
            {
                Thread.Sleep(4);
                continue;
            }

            var colorSnap = SnapshotColor(_settings.Color);
            var monitorSnap = SnapshotMonitor(_settings.Monitor);
            var trackSnap = SnapshotTracking(_settings.Tracking);
            bool applyRecColor = _settings.Recording.ApplyColorToRecord;
            bool coop = _coopMode;
            var wifiTel = _lastWifiTelemetry;

            int fullW = raw.Cols, fullH = raw.Rows;
            lock (_rawFrameLock)
            {
                _lastRawFrame?.Dispose();
                _lastRawFrame = raw.Clone();
            }

            Mat? fullGraded = null;
            Mat? previewSrc = null;
            bool ownsPreviewSrc = false;

            try
            {
                bool recActive = _recorder.IsRecording;
                bool vcamActive = _vcam.IsActive;
                bool needFullGraded = (recActive && applyRecColor) || vcamActive;
                if (needFullGraded)
                {
                    fullGraded = _color.Process(raw, colorSnap, applyTransform: true);
                    if (recActive && applyRecColor)
                        _recorder.PushFrame(fullGraded);
                    if (vcamActive)
                        _vcam.Send(fullGraded);
                }
                else if (recActive)
                {
                    // Always apply rotation/mirror/flip even when color grading is not baked into recording
                    using var transformed = _color.ApplyTransform(raw, colorSnap);
                    _recorder.PushFrame(transformed);
                }

                bool heavyFx = monitorSnap.ZebraEnabled
                               || monitorSnap.FalseColor
                               || monitorSnap.FocusPeaking
                               || (trackSnap.Enabled && !coop);
                int previewMaxEdge = heavyFx ? 1280 : 1920;

                if (fullGraded != null)
                {
                    previewSrc = DownscaleForPreview(fullGraded, previewMaxEdge, out ownsPreviewSrc);
                }
                else
                {
                    var scaled = DownscaleForPreview(raw, previewMaxEdge, out bool ownsScaled);
                    previewSrc = _color.Process(scaled, colorSnap, applyTransform: true);
                    if (ownsScaled) scaled.Dispose();
                    ownsPreviewSrc = true;
                }

                // Tracking (runs entirely off the UI thread, including blocking FaceDetector calls)
                _trackTick++;
                TrackRect? tBox = _lastTrackBox;
                string tState = _lastTrackState;
                string tLabel = _lastTrackLabel;
                (double X, double Y)? tTarget = _lastTrackTarget;
                TrackResult? newTrackRes = null;

                if (trackSnap.Enabled && !coop && (_trackTick % 2 == 0))
                {
                    TrackResult tr;
                    lock (_trackerLock)
                    {
                        tr = _tracker.Update(previewSrc, trackSnap);
                    }
                    tBox = tr.Box;
                    tState = tr.State;
                    tLabel = tr.Label;
                    tTarget = tr.TargetNorm;
                    newTrackRes = tr;
                    double vp = colorSnap.MirrorH ? -tr.VelPan : tr.VelPan;
                    double vt = colorSnap.FlipV ? -tr.VelTilt : tr.VelTilt;
                    _hw.SetVelocity(pan: vp, tilt: vt, zoom: trackSnap.AutoZoom ? tr.VelZoom : null);
                }
                else if (!trackSnap.Enabled)
                {
                    if (_wifi.IsConnected && wifiTel.HasActiveTrackBox)
                    {
                        int pw = previewSrc.Cols, ph = previewSrc.Rows;
                        int bw = Math.Max(8, (int)Math.Round(wifiTel.TrackW * pw));
                        int bh = Math.Max(8, (int)Math.Round(wifiTel.TrackH * ph));
                        int bx = Math.Clamp((int)Math.Round(wifiTel.TrackCx * pw - bw * 0.5), 0, Math.Max(0, pw - bw));
                        int by = Math.Clamp((int)Math.Round(wifiTel.TrackCy * ph - bh * 0.5), 0, Math.Max(0, ph - bh));
                        tBox = new TrackRect(bx, by, bw, bh);
                        tState = "tracking";
                        tLabel = wifiTel.TrackType == 0x01 ? "人脸跟随" : "智能跟随";
                        tTarget = null;
                    }
                    else
                    {
                        tBox = null;
                        tState = "idle";
                    }
                }
                _lastTrackBox = tBox;
                _lastTrackState = tState;
                _lastTrackLabel = tLabel;
                _lastTrackTarget = tTarget;

                // Monitor overlays (zebra / false color / peaking)
                _overlayPhase = (_overlayPhase + 1) % 600;
                using var display = _scopes.ApplyMonitorOverlays(previewSrc, monitorSnap, _overlayPhase);
                var mainBuf = CopyMatToBgraBuffer(display, ref _writeMainBgra);
                int dispW = display.Cols, dispH = display.Rows;

                byte[]? histBuf = null; int histW = 0, histH = 0;
                byte[]? waveBuf = null; int waveW = 0, waveH = 0;
                _scopeTick++;
                if ((monitorSnap.ShowHistogram || monitorSnap.ShowWaveform) && (_scopeTick % 3 == 0))
                {
                    if (monitorSnap.ShowHistogram)
                    {
                        using var hist = _scopes.ComputeHistogramImage(previewSrc);
                        histBuf = CopyMatToBgraBuffer(hist, ref _writeHistBgra);
                        histW = hist.Cols; histH = hist.Rows;
                    }
                    if (monitorSnap.ShowWaveform)
                    {
                        using var wave = _scopes.ComputeWaveformImage(previewSrc);
                        waveBuf = CopyMatToBgraBuffer(wave, ref _writeWaveBgra);
                        waveW = wave.Cols; waveH = wave.Rows;
                    }
                }

                lock (_processedLock)
                {
                    (_pendingMainBgra, _writeMainBgra) = (mainBuf, _pendingMainBgra);
                    _pendingMainW = dispW;
                    _pendingMainH = dispH;
                    _pendingFullW = fullW;
                    _pendingFullH = fullH;
                    _pendingMainSeq++;

                    _pendingTrackBox = tBox;
                    _pendingTrackState = tState;
                    _pendingTrackLabel = tLabel;
                    _pendingTrackTarget = tTarget;
                    _pendingPreviewW = previewSrc.Cols;
                    _pendingPreviewH = previewSrc.Rows;
                    if (newTrackRes != null)
                    {
                        _pendingTrackResult = newTrackRes;
                        _pendingTrackUiSeq++;
                    }

                    if (histBuf != null)
                    {
                        (_pendingHistBgra, _writeHistBgra) = (histBuf, _pendingHistBgra);
                        _pendingHistW = histW; _pendingHistH = histH;
                        _pendingHistSeq++;
                    }
                    if (waveBuf != null)
                    {
                        (_pendingWaveBgra, _writeWaveBgra) = (waveBuf, _pendingWaveBgra);
                        _pendingWaveW = waveW; _pendingWaveH = waveH;
                        _pendingWaveSeq++;
                    }
                }
            }
            catch { }
            finally
            {
                if (ownsPreviewSrc) previewSrc?.Dispose();
                fullGraded?.Dispose();
                raw.Dispose();
            }
        }
    }

    private void OnRenderTick()
    {
        byte[]? mainBuf = null; int mainW = 0, mainH = 0, fullW = 0, fullH = 0;
        byte[]? histBuf = null; int histW = 0, histH = 0;
        byte[]? waveBuf = null; int waveW = 0, waveH = 0;
        TrackRect? tBox = null; string tState = "idle", tLabel = "";
        (double X, double Y)? tTarget = null; int pw = 0, ph = 0;
        TrackResult? trackRes = null;

        lock (_processedLock)
        {
            if (_pendingMainSeq != _shownMainSeq && _pendingMainBgra != null)
            {
                _shownMainSeq = _pendingMainSeq;
                mainBuf = _pendingMainBgra;
                mainW = _pendingMainW; mainH = _pendingMainH;
                fullW = _pendingFullW; fullH = _pendingFullH;
                tBox = _pendingTrackBox; tState = _pendingTrackState;
                tLabel = _pendingTrackLabel; tTarget = _pendingTrackTarget;
                pw = _pendingPreviewW; ph = _pendingPreviewH;
            }
            if (_pendingTrackUiSeq != _shownTrackUiSeq && _pendingTrackResult != null)
            {
                _shownTrackUiSeq = _pendingTrackUiSeq;
                trackRes = _pendingTrackResult;
            }
            if (_pendingHistSeq != _shownHistSeq && _pendingHistBgra != null)
            {
                _shownHistSeq = _pendingHistSeq;
                histBuf = _pendingHistBgra;
                histW = _pendingHistW; histH = _pendingHistH;
            }
            if (_pendingWaveSeq != _shownWaveSeq && _pendingWaveBgra != null)
            {
                _shownWaveSeq = _pendingWaveSeq;
                waveBuf = _pendingWaveBgra;
                waveW = _pendingWaveW; waveH = _pendingWaveH;
            }
        }

        if (mainBuf != null)
        {
            _lastDisplayFullW = fullW;
            _lastDisplayFullH = fullH;
            CanvasView.UpdateFrameBgra(mainBuf, mainW, mainH);
            CanvasView.SetTrackingOverlay(tBox, tState, tLabel, tTarget, pw, ph);
            _pip?.UpdateFrameBgra(mainBuf, mainW, mainH);
            var (hudTl, hudTr, hudBl, hudBr) = BuildHudCorners(fullW, fullH);
            CanvasView.UpdateHudCorners(hudTl, hudTr, hudBl, hudBr);
        }
        if (trackRes != null) UpdateTrackStatusLabel(trackRes);
        if (histBuf != null) UpdateScopeBitmapBgra(HistImage, histBuf, histW, histH);
        if (waveBuf != null) UpdateScopeBitmapBgra(WaveImage, waveBuf, waveW, waveH);
        if (_recorder.IsRecording) UpdateRecBadge();
    }

    private static Mat DownscaleForPreview(Mat src, int maxEdge, out bool owned)
    {
        int longEdge = Math.Max(src.Cols, src.Rows);
        if (longEdge <= maxEdge) { owned = false; return src; }
        double scale = maxEdge / (double)longEdge;
        var dst = new Mat();
        Cv2.Resize(src, dst, new Size(Math.Max(160, (int)Math.Round(src.Cols * scale)), Math.Max(90, (int)Math.Round(src.Rows * scale))), 0, 0, InterpolationFlags.Linear);
        owned = true;
        return dst;
    }

    private static void UpdateScopeBitmapBgra(Image target, byte[] bgraBytes, int w, int h)
    {
        if (w <= 0 || h <= 0 || bgraBytes.Length < w * h * 4) return;
        if (target.Source is not WriteableBitmap wb || wb.PixelWidth != w || wb.PixelHeight != h)
        {
            wb = new WriteableBitmap(w, h);
            target.Source = wb;
        }
        using var stream = wb.PixelBuffer.AsStream();
        stream.Seek(0, SeekOrigin.Begin);
        stream.Write(bgraBytes, 0, w * h * 4);
        wb.Invalidate();
    }

    private (string Tl, string Tr, string Bl, string Br) BuildHudCorners(int fullW, int fullH)
    {
        var m = _settings.Monitor;
        if (!m.ShowHud) return ("", "", "", "");

        var tl = new List<string>();
        var tr = new List<string>();
        var bl = new List<string>();
        var br = new List<string>();

        void AddTo(string pos, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            switch (pos)
            {
                case "tl": tl.Add(text); break;
                case "tr": tr.Add(text); break;
                case "bl": bl.Add(text); break;
                case "br": br.Add(text); break;
            }
        }

        if (_useWifiVideo && _wifi.IsConnected)
        {
            var t = _lastWifiTelemetry;
            AddTo(m.HudPosStreamInfo, $"{fullW}×{fullH} {_frameStats.Fps:0.0}fps");

            string mode = OsmoMimo.Core.Hardware.Wifi.Pocket3WifiCommands.ShootingModeName(t.ShootingModeCode);
            string spec = $"{t.VideoResolution ?? ""} {t.VideoFrameRate ?? ""} {t.VideoCompression ?? ""}".Trim();
            string pb = t.InPlaybackMode ? " [回放]" : "";
            string modePart = string.IsNullOrEmpty(spec)
                ? $"WiFi-{mode}{pb}"
                : t.ShootingModeCode is 0x01 or 0x00 or 0x28 or null
                    ? $"WiFi-{mode}{pb} · {spec}{(t.SensorOrientation != null ? $" · {t.SensorOrientation}" : "")}"
                    : $"WiFi-{mode}{pb}{(t.SensorOrientation != null ? $" · {t.SensorOrientation}" : "")}";
            AddTo(m.HudPosModeSpec, modePart);

            if (t.HasGimbal)
                AddTo(m.HudPosGimbal, $"P:{t.PitchDeg:F1}° R:{t.RollDeg:F1}° Y:{t.YawContinuousDeg:F1}°");

            if (t.BatteryPercent.HasValue)
                AddTo(m.HudPosBattery, $"BAT:{t.BatteryPercent}%{(t.BatteryCharging == true ? " 充电" : "")}");

            if (t.StorageFreeMiB.HasValue)
                AddTo(m.HudPosStorage, $"SD:{t.StorageFreeMiB.Value / 1024.0:F1}G");

            var cp = new List<string>();
            if (!string.IsNullOrEmpty(t.ExposureMode)) cp.Add(t.ExposureMode);
            if (t.EffectiveIso.HasValue) cp.Add($"ISO {t.EffectiveIso}");
            if (t.EvThirdStops.HasValue) cp.Add($"EV {t.EvThirdStops.Value / 3.0:+0.0;-0.0;0.0}");
            if (!string.IsNullOrEmpty(t.WhiteBalance)) cp.Add(t.WhiteBalance);
            if (!string.IsNullOrEmpty(t.ColorProfile)) cp.Add(t.ColorProfile);
            if (!string.IsNullOrEmpty(t.FocusMode)) cp.Add(t.FocusMode);
            if (cp.Count > 0) AddTo(m.HudPosCamParams, string.Join(" · ", cp));

            if (t.HasActiveTrackBox)
            {
                string tLabel = t.TrackType == 0x01 ? "人脸跟随" : "智能跟随";
                AddTo(m.HudPosTrack, $"{tLabel}:{t.ActiveTrackState}");
            }
        }
        else
        {
            AddTo(m.HudPosStreamInfo, $"{fullW}×{fullH} {_frameStats.Fps:0.0}fps");
            if (!string.IsNullOrEmpty(_frameStats.Codec))
                AddTo(m.HudPosModeSpec, _frameStats.Codec);
            AddTo(m.HudPosGimbal, $"P:{_axesState.Pan}° T:{_axesState.Tilt}° R:{_axesState.Roll}° Z:{_axesState.Zoom / 100.0:F2}×");
            if (_settings.Tracking.Enabled)
                AddTo(m.HudPosTrack, $"追踪:{_lastTrackState}");
        }

        return (string.Join("\n", tl), string.Join("\n", tr), string.Join("\n", bl), string.Join("\n", br));
    }

    private void OnStatsUpdated(FrameStats st)
    {
        _frameStats = st;
        PerfDiagText.Text = $"画面性能：{st.Fps:0.0} fps · {st.DecodeMs:0.0} ms";
    }

    private void UpdateRecBadge()
    {
        int sec = (int)_recorder.ElapsedSeconds;
        RecTopText.Text = $"● REC {sec / 60:00}:{sec % 60:00}";
    }

    private void OnRecorderStateChanged(bool rec, string path)
    {
        BtnRecord.IsRecording = rec;
        RecTopBadge.Visibility = rec ? Visibility.Visible : Visibility.Collapsed;
        SetStatus(rec ? Loc.F("st_rec_started", path) : Loc.F("st_rec_saved", path), true);
    }

    private void ToggleRecord()
    {
        if (_recorder.IsRecording) { _recorder.Stop(); return; }
        if (_wifi.IsConnected)
        {
            ToggleWifiRecord();
            return;
        }
        ToggleLocalRecord();
    }

    private void ToggleLocalRecord()
    {
        if (_recorder.IsRecording) { _recorder.Stop(); return; }
        if (!OsmoMimo.Core.Media.FfmpegLocator.IsAvailable())
        {
            ShowFfmpegMissingBanner();
            SetStatus(Loc.T("ffmpeg_banner_title"), true);
            return;
        }
        Mat? rawSnap;
        lock (_rawFrameLock) rawSnap = _lastRawFrame?.Clone();
        if (rawSnap == null) { SetStatus(Loc.T("st_no_frame_rec"), true); return; }
        int w, h;
        using (rawSnap)
        using (var sz = _color.ApplyTransform(rawSnap, _settings.Color))
        {
            w = sz.Cols; h = sz.Rows;
        }
        int fps = (int)Math.Max(15, Math.Round(_frameStats.Fps > 5 ? _frameStats.Fps : _settings.PreferredFps));
        string aud = _settings.Recording.RecordAudio ? _currentAudioName : "";
        _recorder.Start(_settings.Recording.RecordDir, w, h, fps, _settings.Recording.Container, _settings.Recording.VideoBitrateMbps, aud, GetActiveProfile().FilePrefix);
    }

    private void TriggerSnapshotOrCancel()
    {
        if (_wifi.IsConnected)
        {
            // Wi-Fi mode delegates shutter/countdown directly to the camera (no double PC + camera countdown)
            TriggerWifiPhoto();
            return;
        }
        if (_countdownRemaining > 0)
        {
            _countdownRemaining = 0;
            _countdownTimer.Stop();
            CanvasView.SetCountdown(0);
            SetStatus(Loc.T("st_cd_cancel"), true);
            return;
        }
        int sec = _settings.Recording.SnapshotTimerSec;
        if (sec > 0)
        {
            _countdownRemaining = sec;
            CanvasView.SetCountdown(_countdownRemaining);
            _countdownTimer.Start();
            PlayBeep(880, 70);
        }
        else SaveSnapshotNow();
    }

    private void OnCountdownTick()
    {
        _countdownRemaining--;
        if (_countdownRemaining > 0)
        {
            CanvasView.SetCountdown(_countdownRemaining);
            PlayBeep(880, 70);
        }
        else
        {
            _countdownTimer.Stop();
            CanvasView.SetCountdown(0);
            PlayBeep(1320, 120);
            if (_wifi.IsConnected) TriggerWifiPhoto();
            else SaveSnapshotNow();
        }
    }

    private void SaveSnapshotNow()
    {
        Mat? rawSnap;
        lock (_rawFrameLock) rawSnap = _lastRawFrame?.Clone();
        if (rawSnap == null) { SetStatus(Loc.T("st_no_frame_snap"), true); return; }
        try
        {
            Directory.CreateDirectory(_settings.Recording.SnapshotDir);
            string ext = _settings.Recording.SnapshotFormat == "jpg" ? "jpg" : "png";
            string prefix = GetActiveProfile().FilePrefix;
            string outPath = Path.Combine(_settings.Recording.SnapshotDir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.{ext}");
            using (rawSnap)
            using (var graded = _color.Process(rawSnap, _settings.Color, applyTransform: true))
            {
                if (ext == "jpg")
                    Cv2.ImWrite(outPath, graded, new ImageEncodingParam(ImwriteFlags.JpegQuality, _settings.Recording.JpegQuality));
                else
                    Cv2.ImWrite(outPath, graded);
            }
            _flashAlpha = 0.85;
            CanvasView.SetFlashAlpha(_flashAlpha);
            _flashTimer.Start();
            SetStatus(Loc.F("st_snap_saved", outPath), true);
        }
        catch (Exception ex) { SetStatus(Loc.F("st_snap_fail", ex.Message), true); }
    }

    private void OnFlashTick()
    {
        _flashAlpha -= 0.08;
        if (_flashAlpha <= 0) { _flashAlpha = 0; _flashTimer.Stop(); }
        CanvasView.SetFlashAlpha(_flashAlpha);
    }

    private static void PlayBeep(int freq, int durMs)
    {
        Task.Run(() => { try { Console.Beep(freq, durMs); } catch { } });
    }

    // ------------------------------------------------------------------ Velocity & Controls
    private void UpdateCombinedVelocity()
    {
        if (_coopMode || _settings.Tracking.Enabled) return;
        double sp = _settings.GimbalSpeed;
        double kx = (_heldKeys.Contains(VirtualKey.D) || _heldKeys.Contains(VirtualKey.Right) ? 1 : 0)
                    - (_heldKeys.Contains(VirtualKey.A) || _heldKeys.Contains(VirtualKey.Left) ? 1 : 0);
        double ky = (_heldKeys.Contains(VirtualKey.W) || _heldKeys.Contains(VirtualKey.Up) ? 1 : 0)
                    - (_heldKeys.Contains(VirtualKey.S) || _heldKeys.Contains(VirtualKey.Down) ? 1 : 0);
        double kr = (_heldKeys.Contains(VirtualKey.E) ? 1 : 0) - (_heldKeys.Contains(VirtualKey.Q) ? 1 : 0);
        double kz = (_heldKeys.Contains(VirtualKey.R) ? 1 : 0) - (_heldKeys.Contains(VirtualKey.F) ? 1 : 0);

        double dx = _canvasDragVec.X * (_settings.InvertDragX ? -1.0 : 1.0);
        double dy = _canvasDragVec.Y * (_settings.InvertDragY ? -1.0 : 1.0);

        if (_wifi.IsConnected)
        {
            double nx = Math.Clamp(_joystickVec.X + dx + kx, -1.0, 1.0);
            double ny = Math.Clamp(_joystickVec.Y + dy + ky, -1.0, 1.0);
            _wifi.SetJoystickNormalized(nx, ny);
            return;
        }

        double vx = Math.Clamp(_joystickVec.X + dx + kx, -1.0, 1.0) * sp;
        double vy = Math.Clamp(_joystickVec.Y + dy + ky, -1.0, 1.0) * sp * 0.85;
        double vr = kr * sp * 0.6;
        double vz = kz * 110.0;
        _hw.SetVelocity(pan: vx, tilt: vy, roll: vr, zoom: vz);
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox or PasswordBox) return;
        // Block camera/gimbal shortcuts while the in-camera album window holds playback mode
        if (_albumWin != null)
        {
            if (e.Key is VirtualKey.C or VirtualKey.Space or VirtualKey.P or VirtualKey.W or VirtualKey.A
                or VirtualKey.S or VirtualKey.D or VirtualKey.Up or VirtualKey.Down or VirtualKey.Left
                or VirtualKey.Right or VirtualKey.Q or VirtualKey.E or VirtualKey.R or VirtualKey.F)
            {
                e.Handled = true;
            }
            return;
        }
        var k = e.Key;
        switch (k)
        {
            case VirtualKey.Escape:
                if (_countdownRemaining > 0) TriggerSnapshotOrCancel();
                else if (CanvasView.BoxSelectMode) { CanvasView.BoxSelectMode = false; BtnBoxSelect.IsChecked = false; BtnWifiBoxSelect.IsChecked = false; PillBoxTrack.IsChecked = false; }
                else if (_settings.Tracking.Enabled) StopTracking();
                e.Handled = true;
                return;
            case VirtualKey.C: OnRecenterClick(sender, e); e.Handled = true; return;
            case VirtualKey.Space: ToggleRecord(); e.Handled = true; return;
            case VirtualKey.P: TriggerSnapshotOrCancel(); e.Handled = true; return;
            case VirtualKey.G: OnCycleGridClick(sender, e); e.Handled = true; return;
            case VirtualKey.M: OnMuteToggle(sender, e); e.Handled = true; return;
        }
        if (k is VirtualKey.W or VirtualKey.A or VirtualKey.S or VirtualKey.D
            or VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right
            or VirtualKey.Q or VirtualKey.E or VirtualKey.R or VirtualKey.F)
        {
            if (_heldKeys.Add(k)) UpdateCombinedVelocity();
            e.Handled = true;
        }
    }

    private void OnRootKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (_heldKeys.Remove(e.Key)) UpdateCombinedVelocity();
    }

    // ------------------------------------------------------------------ UI Event Handlers
    private void OnSelectorBarChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (TabGimbal == null || sender.SelectedItem == null) return;
        TabGimbal.Visibility = ReferenceEquals(sender.SelectedItem, SelGimbal) ? Visibility.Visible : Visibility.Collapsed;
        TabImage.Visibility = ReferenceEquals(sender.SelectedItem, SelImage) ? Visibility.Visible : Visibility.Collapsed;
        TabTracking.Visibility = ReferenceEquals(sender.SelectedItem, SelTracking) ? Visibility.Visible : Visibility.Collapsed;
        TabOutput.Visibility = ReferenceEquals(sender.SelectedItem, SelOutput) ? Visibility.Visible : Visibility.Collapsed;
        TabWifi.Visibility = ReferenceEquals(sender.SelectedItem, SelWifi) ? Visibility.Visible : Visibility.Collapsed;
        TabSettings.Visibility = ReferenceEquals(sender.SelectedItem, SelSettings) ? Visibility.Visible : Visibility.Collapsed;
        if (ReferenceEquals(sender.SelectedItem, SelWifi))
            _ = RefreshWirelessStatusAsync();
        if (ReferenceEquals(sender.SelectedItem, SelOutput))
            EnsureAudioConnectedIfNeeded();
    }

    private void OnJoystickExpanderChanged(object sender, object e)
    {
        if (_suppressUiEvents || _settings == null || JoystickExpander == null) return;
        _settings.JoystickExpanded = JoystickExpander.IsExpanded;
        _settings.ExpandedCards[JoystickExpander.Name] = JoystickExpander.IsExpanded;
        _settings.Save();
    }

    private void OnCardExpanderChanged(object sender, object e)
    {
        if (_suppressUiEvents || _settings == null || sender is not Expander exp || string.IsNullOrEmpty(exp.Name)) return;
        _settings.ExpandedCards[exp.Name] = exp.IsExpanded;
        _settings.Save();
    }

    private void OnTogglePanel(object sender, RoutedEventArgs e)
    {
        bool show = BtnTogglePanel.IsChecked == true;
        InspectorPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InspectorCol.Width = show ? new GridLength(448) : new GridLength(0);
    }

    private void OnPipToggle(object sender, RoutedEventArgs e)
    {
        if (BtnPip.IsChecked == true)
        {
            if (_pip == null)
            {
                _pip = new PipMonitorWindow();
                _pip.RecenterRequested += () => DispatcherQueue.TryEnqueue(() => OnRecenterClick(this, new RoutedEventArgs()));
                _pip.ZoomStepRequested += d => DispatcherQueue.TryEnqueue(() => StepZoom(d));
                _pip.ClosedPip += () => DispatcherQueue.TryEnqueue(() => { _pip = null; BtnPip.IsChecked = false; });
            }
            _pip.Activate();
        }
        else { _pip?.Close(); _pip = null; }
    }

    private async void OnCapsClick(object sender, RoutedEventArgs e)
    {
        if (Content.XamlRoot != null)
            await CapabilityDialog.ShowAsync(Content.XamlRoot, _probeData);
    }

    private async void OnAboutClick(object sender, RoutedEventArgs e)
    {
        if (Content.XamlRoot == null) return;
        string? info = _frameStats.Width > 0
            ? $"{_frameStats.Width}×{_frameStats.Height} {_frameStats.Codec} @ {_frameStats.Fps:0.0} fps ({_frameStats.DecodeMs:0.0} ms)"
            : null;
        await AboutDialog.ShowAsync(Content.XamlRoot, _probeData, info);
    }

    private void OnOpenConfigDir(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(AppSettings.ResolveConfigFile()) ?? AppContext.BaseDirectory;
        OpenFolder(dir);
    }

    private async void OnResetAllSettingsClick(object sender, RoutedEventArgs e)
    {
        if (Content.XamlRoot == null) return;
        var dlg = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = Loc.T("dlg_reset_title"),
            Content = new TextBlock { Text = Loc.T("dlg_reset_msg"), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Loc.T("dlg_reset_ok"),
            CloseButtonText = Loc.T("btn_cancel"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ElementTheme.Dark,
        };
        if (await DialogHelper.ShowSafeAsync(dlg) == ContentDialogResult.Primary)
        {
            _saveTimer.Stop();
            _settingsDirty = false;
            _skipSaveOnExit = true;
            var fresh = new AppSettings();
            fresh.Save();
            SetStatus(Loc.T("st_reset_done"), true);
        }
    }

    private void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        if (_wifi.IsConnected) return;
        Bootstrap();
    }
    private void OnRecenterClick(object sender, RoutedEventArgs e)
    {
        if (_coopMode) return;
        if (_wifi.IsConnected) { _wifi.QueueCommand(OsmoMimo.Core.Hardware.Wifi.Pocket3WifiCommands.GimbalRecenter()); return; }
        _hw.Recenter();
    }
    private void OnSelfieFlipClick(object sender, RoutedEventArgs e)
    {
        if (_coopMode) return;
        if (_wifi.IsConnected) { _wifi.QueueCommand(OsmoMimo.Core.Hardware.Wifi.Pocket3WifiCommands.GimbalSelfieFlip()); return; }
        _hw.SelfieFlip();
    }
    private void OnRollZeroClick(object sender, RoutedEventArgs e) { if (!_coopMode) _hw.MoveTo(roll: 0, speed: 120); }
    private void OnZoomResetClick(object sender, RoutedEventArgs e) => _hw.MoveTo(zoom: 100, speed: 140);
    private void OnSyncPoseClick(object sender, RoutedEventArgs e) => OnPoseUpdated(_hw.GetPose());
    private void StepZoom(double delta)
    {
        if (_wifi.IsConnected)
        {
            StepWifiZoom(delta > 0 ? 0.2 : -0.2);
            return;
        }
        if (!_connected) return;
        int target = Math.Clamp(SlZoom.Value + (int)Math.Round(delta), SlZoom.Minimum, SlZoom.Maximum);
        SlZoom.SetValueSilent(target);
        _axesState = _axesState with { Zoom = target };
        UpdatePoseReadout(_axesState);
        _hw.SetImmediate(zoom: target);
    }

    private void OnDragOptionToggled(object sender, RoutedEventArgs e) => ApplyDragOptions();
    private void OnDragOptionChanged(object sender, RoutedEventArgs e) => ApplyDragOptions();

    private void ApplyDragOptions()
    {
        if (_suppressUiEvents || ChkInvertX == null || ChkInvertY == null || ChkDragIndicator == null || BtnInvertDrag == null || CanvasView == null) return;
        _settings.InvertDragX = ChkInvertX.IsChecked == true;
        _settings.InvertDragY = ChkInvertY.IsChecked == true;
        _settings.ShowDragIndicator = ChkDragIndicator.IsOn;
        BtnInvertDrag.IsChecked = _settings.InvertDragX && _settings.InvertDragY;
        CanvasView.DragInverted = _settings.InvertDragX || _settings.InvertDragY;
        CanvasView.ShowDragIndicator = _settings.ShowDragIndicator;
        _settings.Save();
    }

    private void OnInvertBothToggle(object sender, RoutedEventArgs e)
    {
        bool on = BtnInvertDrag.IsChecked == true;
        ChkInvertX.IsChecked = on;
        ChkInvertY.IsChecked = on;
        ApplyDragOptions();
    }

    private void RebuildPresetButtons()
    {
        PresetGrid.Children.Clear();
        PresetGrid.RowDefinitions.Clear();
        int rows = (_settings.Presets.Count + 1) / 2;
        for (int r = 0; r < rows; r++) PresetGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < _settings.Presets.Count; i++)
        {
            var p = _settings.Presets[i];
            int idx = i;
            var btn = new Button
            {
                Content = Loc.LocalizePresetName(p.Name),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                FontSize = 12,
            };
            ToolTipService.SetToolTip(btn, $"P:{p.Pan}° T:{p.Tilt}° R:{p.Roll}° Z:{p.Zoom / 100.0:F2}×");
            btn.Click += (_, _) =>
            {
                if (!_coopMode) _hw.MoveTo(p.Pan, p.Tilt, p.Roll, p.Zoom, _settings.GimbalSmoothSpeed);
            };
            var menu = new MenuFlyout();
            var mUpdate = new MenuFlyoutItem { Text = Loc.T("menu_preset_overwrite") };
            mUpdate.Click += (_, _) =>
            {
                p.Pan = _axesState.Pan; p.Tilt = _axesState.Tilt; p.Roll = _axesState.Roll; p.Zoom = _axesState.Zoom;
                _settings.Save(); RebuildPresetButtons();
            };
            var mDel = new MenuFlyoutItem { Text = Loc.T("menu_preset_delete") };
            mDel.Click += (_, _) => { _settings.Presets.RemoveAt(idx); _settings.Save(); RebuildPresetButtons(); };
            menu.Items.Add(mUpdate);
            menu.Items.Add(mDel);
            btn.ContextFlyout = menu;
            Grid.SetRow(btn, i / 2);
            Grid.SetColumn(btn, i % 2);
            PresetGrid.Children.Add(btn);
        }
        ApplyPresetButtonsEnabled();
    }

    private async void OnSavePresetClick(object sender, RoutedEventArgs e)
    {
        var tb = new TextBox { PlaceholderText = Loc.T("dlg_preset_placeholder"), Text = Loc.F("dlg_preset_default", _settings.Presets.Count + 1) };
        var dlg = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = Loc.T("dlg_preset_title"),
            Content = tb,
            PrimaryButtonText = Loc.T("btn_save"),
            CloseButtonText = Loc.T("btn_cancel"),
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ElementTheme.Dark,
        };
        if (await DialogHelper.ShowSafeAsync(dlg) == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(tb.Text))
        {
            _settings.Presets.Add(new GimbalPreset
            {
                Name = tb.Text.Trim(), Pan = _axesState.Pan, Tilt = _axesState.Tilt, Roll = _axesState.Roll, Zoom = _axesState.Zoom,
            });
            _settings.Save();
            RebuildPresetButtons();
        }
    }

    private void OnProfileClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string key)
        {
            _settings.Color.Profile = key;
            _settings.Save();
            SyncProfileButtons();
        }
    }

    private void SyncProfileButtons()
    {
        ProfOff.IsChecked = _settings.Color.Profile == "off";
        ProfDlog.IsChecked = _settings.Color.Profile == "dlog_m";
        ProfHlg.IsChecked = _settings.Color.Profile == "hlg";
        ProfLut.IsChecked = _settings.Color.Profile == "lut";
    }

    private async void OnLoadLutClick(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".cube");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        try
        {
            _color.LoadCubeLut(file.Path);
            _settings.Color.LutPath = file.Path;
            _settings.Color.Profile = "lut";
            _settings.Save();
            LutLabel.Text = file.Name;
            SyncProfileButtons();
            SetStatus(Loc.F("st_lut_loaded", file.Name), true);
        }
        catch (Exception ex) { SetStatus(Loc.F("st_lut_fail", ex.Message), true); }
    }

    private void OnResetColorClick(object sender, RoutedEventArgs e)
    {
        _settings.Color.Ev = 0; _settings.Color.Brightness = 0; _settings.Color.Contrast = 0;
        _settings.Color.Saturation = 0; _settings.Color.Gamma = 1.0; _settings.Color.Temperature = 0;
        _settings.Color.Tint = 0; _settings.Color.Sharpness = 0;
        _settings.Save();
        SlEv.SetValueSilent(0); SlBright.SetValueSilent(0); SlContrast.SetValueSilent(0);
        SlSat.SetValueSilent(0); SlGamma.SetValueSilent(100); SlTemp.SetValueSilent(0);
        SlTint.SetValueSilent(0); SlSharp.SetValueSilent(0);
    }

    private void OnGridComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || GridCombo.SelectedIndex < 0) return;
        _settings.Monitor.GridMode = GridModes[GridCombo.SelectedIndex].Key;
        _settings.Save();
        CanvasView.SetMonitorSettings(_settings.Monitor);
    }

    private void OnCycleGridClick(object sender, RoutedEventArgs e)
    {
        int next = (GridCombo.SelectedIndex + 1) % GridModes.Length;
        GridCombo.SelectedIndex = next;
    }

    private static readonly (string LocKey, string Tag)[] HudCornerOptions =
    {
        ("hud_off", "off"), ("hud_tl", "tl"), ("hud_tr", "tr"), ("hud_bl", "bl"), ("hud_br", "br"),
    };

    private static void InitHudPosCombo(ComboBox combo, string selectedTag)
    {
        if (combo.Items.Count == HudCornerOptions.Length)
        {
            for (int i = 0; i < HudCornerOptions.Length; i++)
            {
                if (combo.Items[i] is ComboBoxItem existing)
                    existing.Content = Loc.T(HudCornerOptions[i].LocKey);
            }
        }
        else
        {
            combo.Items.Clear();
            foreach (var opt in HudCornerOptions)
                combo.Items.Add(new ComboBoxItem { Content = Loc.T(opt.LocKey), Tag = opt.Tag });
        }
        int idx = 0;
        for (int i = 0; i < HudCornerOptions.Length; i++)
            if (HudCornerOptions[i].Tag == selectedTag) idx = i;
        if (combo.SelectedIndex != idx) combo.SelectedIndex = idx;
    }

    private static string GetHudPosTag(ComboBox combo, string fallback) =>
        combo.SelectedItem is ComboBoxItem ci && ci.Tag is string tag ? tag : fallback;

    private void OnMonitorToggled(object sender, RoutedEventArgs e) => ApplyMonitorUi();
    private void OnMonitorClick(object sender, RoutedEventArgs e) => ApplyMonitorUi();
    private void OnMonitorChanged(object sender, SelectionChangedEventArgs e) => ApplyMonitorUi();
    private void OnHudPosChanged(object sender, SelectionChangedEventArgs e) => ApplyMonitorUi();

    private void ApplyMonitorUi()
    {
        if (_suppressUiEvents || ChkZebra == null || ChkFalseColor == null || ChkPeaking == null) return;
        var m = _settings.Monitor;
        m.ZebraEnabled = ChkZebra.IsOn;
        m.FalseColor = ChkFalseColor.IsOn;
        m.FocusPeaking = ChkPeaking.IsOn;
        m.PeakingColor = PeakingColorCombo.SelectedIndex switch { 1 => "green", 2 => "cyan", _ => "red" };
        m.ShowHistogram = ChkHist.IsChecked == true;
        m.ShowWaveform = ChkWave.IsChecked == true;
        m.ShowHud = ChkHud.IsChecked == true;
        m.HudPosStreamInfo = GetHudPosTag(HudPosStreamCombo, "br");
        m.HudPosModeSpec = GetHudPosTag(HudPosModeCombo, "tl");
        m.HudPosCamParams = GetHudPosTag(HudPosCamParamsCombo, "br");
        m.HudPosGimbal = GetHudPosTag(HudPosGimbalCombo, "bl");
        m.HudPosBattery = GetHudPosTag(HudPosBatteryCombo, "tr");
        m.HudPosStorage = GetHudPosTag(HudPosStorageCombo, "off");
        m.HudPosTrack = GetHudPosTag(HudPosTrackCombo, "bl");
        m.ShowHudStreamInfo = m.HudPosStreamInfo != "off";
        m.ShowHudModeSpec = m.HudPosModeSpec != "off";
        m.ShowHudCamParams = m.HudPosCamParams != "off";
        m.ShowHudGimbal = m.HudPosGimbal != "off";
        m.ShowHudBattery = m.HudPosBattery != "off";
        m.ShowHudStorage = m.HudPosStorage != "off";
        m.ShowHudTrack = m.HudPosTrack != "off";
        UpdateHudOptionsPanelState();
        _settings.Save();
        UpdateScopeStripVisibility();
        CanvasView.SetMonitorSettings(m);
    }

    private void UpdateHudOptionsPanelState()
    {
        if (HudOptionsPanel == null) return;
        bool on = _settings.Monitor.ShowHud;
        HudOptionsPanel.Opacity = on ? 1.0 : 0.45;
        SetControlsEnabled(on,
            HudPosStreamCombo, HudPosModeCombo, HudPosCamParamsCombo,
            HudPosGimbalCombo, HudPosBatteryCombo, HudPosStorageCombo, HudPosTrackCombo);
    }

    private void UpdateScopeStripVisibility()
    {
        bool h = _settings.Monitor.ShowHistogram, w = _settings.Monitor.ShowWaveform;
        HistBorder.Visibility = h ? Visibility.Visible : Visibility.Collapsed;
        WaveBorder.Visibility = w ? Visibility.Visible : Visibility.Collapsed;
        ScopeStrip.Visibility = (h || w) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMirrorToggle(object sender, RoutedEventArgs e)
    {
        bool m = (ReferenceEquals(sender, PillMirror) ? PillMirror.IsChecked : BtnMirrorH.IsChecked) == true;
        _settings.Color.MirrorH = m;
        PillMirror.IsChecked = m;
        BtnMirrorH.IsChecked = m;
        _settings.Save();
    }

    private void OnFlipVToggle(object sender, RoutedEventArgs e)
    {
        _settings.Color.FlipV = BtnFlipV.IsChecked == true;
        _settings.Save();
    }

    private void OnRotateClick(object sender, RoutedEventArgs e)
    {
        _settings.Color.RotateDeg = (_settings.Color.RotateDeg + 90) % 360;
        BtnRotate.Content = Loc.F("btn_rotate", _settings.Color.RotateDeg);
        _settings.Save();
    }

    private void OnBoxSelectToggle(object sender, RoutedEventArgs e)
    {
        if (_coopMode) SetCoopMode(false);
        bool en = (ReferenceEquals(sender, PillBoxTrack) ? PillBoxTrack.IsChecked
            : ReferenceEquals(sender, BtnWifiBoxSelect) ? BtnWifiBoxSelect.IsChecked
            : BtnBoxSelect.IsChecked) == true;
        if (ReferenceEquals(sender, BtnWifiBoxSelect) && en && _wifi.IsConnected)
            ChkWifiBoxActiveTrack.IsChecked = true;
        CanvasView.BoxSelectMode = en;
        PillBoxTrack.IsChecked = en;
        BtnBoxSelect.IsChecked = en;
        BtnWifiBoxSelect.IsChecked = en;
    }

    private void OnRoiSelected(NormRect rect)
    {
        if (ChkWifiBoxActiveTrack?.IsChecked == true && _wifi.IsConnected)
        {
            CanvasView.BoxSelectMode = false;
            PillBoxTrack.IsChecked = false;
            BtnBoxSelect.IsChecked = false;
            BtnWifiBoxSelect.IsChecked = false;
            double cx = rect.X + rect.Width * 0.5;
            double cy = rect.Y + rect.Height * 0.5;
            byte tid = _wifiTrackId++;
            if (_wifiTrackId == 0) _wifiTrackId = 1;
            byte targetType = GetSelectedWifiTrackTargetType();
            _wifi.QueueCommand(OsmoMimo.Core.Hardware.Wifi.Pocket3WifiCommands.ActiveTrackStart(cx, cy, rect.Width, rect.Height, tid, targetType));
            Task.Delay(250).ContinueWith(_ => _wifi.QueueCommand(OsmoMimo.Core.Hardware.Wifi.Pocket3WifiCommands.ActiveTrackPoll()));
            string tName = targetType == 0x01 ? "人脸" : "智能";
            SetStatus($"已启动机内{tName}跟随", true);
            return;
        }
        Mat? rawSnap;
        lock (_rawFrameLock) rawSnap = _lastRawFrame?.Clone();
        if (rawSnap == null) return;
        if (_coopMode) SetCoopMode(false);
        CanvasView.BoxSelectMode = false;
        PillBoxTrack.IsChecked = false;
        BtnBoxSelect.IsChecked = false;
        BtnWifiBoxSelect.IsChecked = false;
        bool initialized;
        using (rawSnap)
        using (var pv = _color.Process(rawSnap, _settings.Color, applyTransform: true))
        {
            lock (_trackerLock)
            {
                initialized = _tracker.InitObjectRoi(pv, rect, _settings.Tracking.Algorithm);
            }
        }
        if (initialized)
        {
            _settings.Tracking.Mode = "object";
            _settings.Tracking.Enabled = true;
            BtnTrackFace.IsChecked = false;
            TrackStatusLbl.Text = Loc.F("track_obj_locked", _settings.Tracking.Algorithm.ToUpperInvariant());
            SetStatus(Loc.T("st_track_started"), true);
        }
        else SetStatus(Loc.T("st_track_fail"), true);
    }

    private void OnFaceTrackToggle(object sender, RoutedEventArgs e)
    {
        bool en = BtnTrackFace.IsChecked == true;
        if (en)
        {
            if (_coopMode) SetCoopMode(false);
            lock (_trackerLock) { _tracker.Reset(); }
            _settings.Tracking.Mode = "face";
            _settings.Tracking.Enabled = true;
            TrackStatusLbl.Text = Loc.T("track_face_on");
        }
        else StopTracking();
    }

    private void OnStopTrackingClick(object sender, RoutedEventArgs e) => StopTracking();

    private void StopTracking()
    {
        if (_wifi.IsConnected && ChkWifiBoxActiveTrack?.IsChecked == true)
            _wifi.QueueCommand(OsmoMimo.Core.Hardware.Wifi.Pocket3WifiCommands.ActiveTrackStop());
        _settings.Tracking.Enabled = false;
        lock (_trackerLock) { _tracker.Reset(); }
        _hw.SetVelocity(pan: 0, tilt: 0, zoom: 0);
        BtnTrackFace.IsChecked = false;
        BtnBoxSelect.IsChecked = false;
        BtnWifiBoxSelect.IsChecked = false;
        PillBoxTrack.IsChecked = false;
        CanvasView.BoxSelectMode = false;
        TrackStatusLbl.Text = Loc.T("track_idle");
    }

    private void UpdateTrackStatusLabel(TrackResult tr)
    {
        TrackStatusLbl.Text = tr.State switch
        {
            "tracking" => Loc.F("track_fmt", tr.Label),
            "lost" => Loc.F("track_fmt", tr.Label),
            _ => Loc.T("track_idle"),
        };
    }

    private void OnFramingClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string f)
        {
            _settings.Tracking.Framing = f;
            _settings.Save();
            SyncFramingButtons();
        }
    }

    private void SyncFramingButtons()
    {
        FrameLeft.IsChecked = _settings.Tracking.Framing == "left";
        FrameCenter.IsChecked = _settings.Tracking.Framing == "center";
        FrameRight.IsChecked = _settings.Tracking.Framing == "right";
    }

    private void OnTrackingConfigToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.Tracking.AutoZoom = ChkAutoZoom.IsOn;
        _settings.Save();
    }

    private void OnTrackingConfigChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _settings.Tracking.Algorithm = AlgoCombo.SelectedIndex == 1 ? "kcf" : "csrt";
        _settings.Save();
    }

    private void OnCoopToggle(object sender, RoutedEventArgs e) => SetCoopMode(BtnCoopToggle.IsChecked == true);

    private void SetCoopMode(bool enabled)
    {
        if (enabled && _wifi.IsConnected) return;
        if (enabled) StopTracking();
        _coopMode = enabled;
        BtnCoopToggle.IsChecked = enabled;
        BtnCoopToggle.Content = enabled ? Loc.T("btn_coop_off") : Loc.T("btn_coop_on");
        CoopBanner.IsOpen = enabled;
        var pose = _hw.SetPollMode(enabled);
        UpdateProtocolControlStates();
        OnPoseUpdated(pose);
        SetStatus(enabled ? Loc.T("st_coop_on") : Loc.T("st_coop_off"), true);
    }

    private void OnAudioDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || AudioCombo.SelectedItem is not ComboBoxItem ci || ci.Tag is not string id) return;
        _selectedAudioId = id;
        _settings.PreferredAudioDevice = ci.Content?.ToString() ?? "";
        _settings.Save();
        ConnectAudioAsync(id);
    }

    private void OnMuteToggle(object sender, RoutedEventArgs e)
    {
        bool mute = ReferenceEquals(sender, PillMute) ? PillMute.IsChecked == true
            : ReferenceEquals(sender, BtnAudioMute) ? BtnAudioMute.IsChecked == true
            : PillMute.IsChecked != true;
        _hw.SetAudioMute(mute);
        SyncMuteButtons(mute);
    }

    private void SyncMuteButtons(bool muted)
    {
        PillMute.IsChecked = muted;
        PillMuteText.Text = muted ? Loc.T("dock_mic_muted") : Loc.T("dock_mic_on");
        PillMuteIcon.Glyph = muted ? "\uE74F" : "\uE720";
        BtnAudioMute.IsChecked = muted;
    }

    private void OnVcamToggle(object sender, RoutedEventArgs e)
    {
        bool want = (ReferenceEquals(sender, PillVcam) ? PillVcam.IsChecked : BtnVcam.IsChecked) == true;
        if (want)
        {
            int w = _lastRawFrame?.Cols ?? _settings.PreferredWidth;
            int h = _lastRawFrame?.Rows ?? _settings.PreferredHeight;
            var (ok, msg) = _vcam.Start(w, h, _settings.PreferredFps);
            BtnVcam.IsChecked = ok; PillVcam.IsChecked = ok;
            BtnVcam.Content = ok ? Loc.T("btn_vcam_off") : Loc.T("btn_vcam_on");
            SetStatus(ok ? Loc.F("st_vcam_on", msg) : msg, true);
        }
        else
        {
            _vcam.Stop();
            BtnVcam.IsChecked = false; PillVcam.IsChecked = false;
            BtnVcam.Content = Loc.T("btn_vcam_on");
            SetStatus(Loc.T("st_vcam_off"), true);
        }
    }

    private void OnCycleTimerClick(object sender, RoutedEventArgs e)
    {
        if (_wifi.IsConnected)
        {
            if (_albumWin != null) return;
            if (_lastWifiTelemetry.ShootingModeCode != 0x05)
            {
                SetStatus(Loc.T("wifi_timer_photo_only"), true);
                return;
            }
            int cur = (Environment.TickCount64 - _lastWifiCountdownCmdTs < 2000)
                ? _wifiCountdownPending
                : (_lastWifiTelemetry.PhotoCountdownSec ?? 0);
            int nextWifi = cur switch { 0 => 3, 3 => 5, 5 => 7, _ => 0 };
            _wifiCountdownPending = nextWifi;
            _lastWifiCountdownCmdTs = Environment.TickCount64;
            _wifi.QueueCommand(OsmoMimo.Core.Hardware.Wifi.Pocket3WifiCommands.SetPhotoCountdown((byte)nextWifi));
            SyncTimerButton(_settings.Recording.SnapshotTimerSec);
            SetStatus(nextWifi > 0 ? $"已设置机内倒计时：{nextWifi}s" : "已关闭机内倒计时", true);
            return;
        }
        int next = _settings.Recording.SnapshotTimerSec switch { 0 => 3, 3 => 5, 5 => 10, _ => 0 };
        _settings.Recording.SnapshotTimerSec = next;
        _settings.Save();
        SyncTimerButton(next);
        _suppressUiEvents = true;
        SnapTimerCombo.SelectedIndex = next switch { 3 => 1, 5 => 2, 10 => 3, _ => 0 };
        _suppressUiEvents = false;
    }

    private void OnSnapTimerComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents) return;
        int sec = SnapTimerCombo.SelectedIndex switch { 1 => 3, 2 => 5, 3 => 10, _ => 0 };
        _settings.Recording.SnapshotTimerSec = sec;
        _settings.Save();
        SyncTimerButton(sec);
    }

    private void SyncTimerButton(int sec)
    {
        if (_wifi.IsConnected)
        {
            bool isPhotoMode = _lastWifiTelemetry.ShootingModeCode == 0x05;
            int cd = (Environment.TickCount64 - _lastWifiCountdownCmdTs < 2000)
                ? _wifiCountdownPending
                : (_lastWifiTelemetry.PhotoCountdownSec ?? 0);
            PillTimer.IsEnabled = _albumWin == null && isPhotoMode;
            PillTimer.IsChecked = cd > 0;
            PillTimerText.Text = cd > 0 ? $"机内 {cd}s" : "机内定时关";
            ToolTipService.SetToolTip(PillTimer, isPhotoMode
                ? "点击循环设置机内拍照倒计时（关 / 3s / 5s / 7s）"
                : Loc.T("wifi_timer_photo_only"));
            return;
        }
        PillTimer.IsEnabled = true;
        PillTimer.IsChecked = sec > 0;
        PillTimerText.Text = sec > 0 ? Loc.F("dock_timer_on", sec) : Loc.T("dock_timer_off");
        ToolTipService.SetToolTip(PillTimer, Loc.T("tip_timer"));
    }

    private void OnIgnoreComboWheel(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    private void OnOutputToggled(object sender, RoutedEventArgs e) => SaveOutputUi();
    private void OnOutputConfigChanged(object sender, SelectionChangedEventArgs e) => SaveOutputUi();
    private void OnDirTextChanged(object sender, TextChangedEventArgs e) => SaveOutputUi();

    private void SaveOutputUi()
    {
        if (_suppressUiEvents || RecDirEdit == null || SnapDirEdit == null || ChkRecColor == null || ChkRecAudio == null) return;
        _settings.Recording.RecordDir = RecDirEdit.Text.Trim();
        _settings.Recording.SnapshotDir = SnapDirEdit.Text.Trim();
        _settings.Recording.Container = RecContainerCombo.SelectedIndex == 1 ? "mkv" : "mp4";
        _settings.Recording.SnapshotFormat = SnapFmtCombo.SelectedIndex == 1 ? "jpg" : "png";
        _settings.Recording.ApplyColorToRecord = ChkRecColor.IsOn;
        _settings.Recording.RecordAudio = ChkRecAudio.IsOn;
        _settings.Save();
    }

    private async void OnBrowseRecordDir(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path != null) RecDirEdit.Text = path;
    }

    private async void OnBrowseSnapDir(object sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync();
        if (path != null) SnapDirEdit.Text = path;
    }

    private async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private void OnOpenRecordDir(object sender, RoutedEventArgs e) => OpenFolder(RecDirEdit.Text);
    private void OnOpenSnapDir(object sender, RoutedEventArgs e) => OpenFolder(SnapDirEdit.Text);

    private static void OpenFolder(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch { }
    }
}
