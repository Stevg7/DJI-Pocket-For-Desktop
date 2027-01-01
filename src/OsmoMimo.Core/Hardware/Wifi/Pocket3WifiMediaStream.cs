using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using OpenCvSharp;
using OsmoMimo.Core.Media;
using OsmoMimo.Core.Models;

namespace OsmoMimo.Core.Hardware.Wifi;

/// <summary>
/// Reassembles Pocket 3 UDP pktType-0x02 Annex-B H.264 fragments (00 00 01 FF + u32 len + 8B meta + H264)
/// and pipes them into ffmpeg.exe (yuv4mpegpipe) for low-latency dynamic-resolution BGR24 decoding.
/// </summary>
public sealed class Pocket3WifiMediaStream : IDisposable
{
    public event Action<FrameStats>? StatsUpdated;

    private const int MediaFragmentOffset = 20;
    private const int FirstFragmentHeaderSize = 16;
    private const int MaxMessageSize = 8 * 1024 * 1024;
    private const long MaxPartialAgeTicks = 1_500_000_000L; // 1.5s

    private readonly Action<string> _log;
    private readonly object _frameLock = new();
    private readonly object _procLock = new();

    private byte[]? _partial;
    private int _expectedLen;
    private int _partialSize;
    private long _partialStartedTs;
    private ushort _lastMediaSeq;
    private bool _hasLastMediaSeq;
    private int _seqGapDrops;

    private string? _ffmpegPath;
    private Process? _ffmpeg;
    private Stream? _ffmpegIn;
    private Thread? _readerThread;
    private int _decoderGen;
    private int _streamWidth;
    private int _streamHeight;
    private volatile bool _running;
    private bool _seenSps;

    private Mat? _latestFrame;
    private long _latestSeq;
    private int _videoPackets;
    private int _completedMessages;
    private int _malformedPackets;
    private int _droppedPartial;
    private int _joinedMid;
    private long _bytesWritten;
    private long _bpsWindowBytes;
    private long _bpsWindowTs;
    private double _bitrateMbps;
    private int _currentWidth;
    private int _currentHeight;
    private int _decodedFrames;
    private int _fpsFrames;
    private long _fpsWindowTs;
    private int _loggedRawCount;
    private int _loggedMsgCount;
    private int _loggedWriteCount;

    public int VideoPackets => Volatile.Read(ref _videoPackets);
    public int CompletedMessages => Volatile.Read(ref _completedMessages);
    public int MalformedPackets => Volatile.Read(ref _malformedPackets);
    public int DroppedPartial => Volatile.Read(ref _droppedPartial);
    public int JoinedMid => Volatile.Read(ref _joinedMid);
    public int SeqGapDrops => Volatile.Read(ref _seqGapDrops);
    public long BytesWritten => Interlocked.Read(ref _bytesWritten);
    public double BitrateMbps => Volatile.Read(ref _bitrateMbps);
    public int CurrentWidth => Volatile.Read(ref _currentWidth);
    public int CurrentHeight => Volatile.Read(ref _currentHeight);
    public int DecodedFrames => Volatile.Read(ref _decodedFrames);
    public bool IsFfmpegAvailable => FfmpegLocator.IsAvailable();

    public Pocket3WifiMediaStream(Action<string> log)
    {
        _log = log;
    }

    public bool Start(string? logDir = null)
    {
        Stop();
        var ffmpeg = FfmpegLocator.Find();
        if (ffmpeg == null)
        {
            _log("Wi-Fi 图传提示：未找到 ffmpeg.exe，仅启用指令与遥测（无实时预览画面）");
            return false;
        }
        _ffmpegPath = ffmpeg;
        ResetAssembler();
        _seenSps = false;
        _streamWidth = 0;
        _streamHeight = 0;
        _running = true;
        _videoPackets = 0;
        _completedMessages = 0;
        _malformedPackets = 0;
        _droppedPartial = 0;
        _joinedMid = 0;
        _seqGapDrops = 0;
        _hasLastMediaSeq = false;
        _bytesWritten = 0;
        _bpsWindowBytes = 0;
        _bpsWindowTs = Stopwatch.GetTimestamp();
        _bitrateMbps = 0;
        _currentWidth = 0;
        _currentHeight = 0;
        _decodedFrames = 0;
        _loggedRawCount = 0;
        _loggedMsgCount = 0;
        _loggedWriteCount = 0;
        _fpsWindowTs = Stopwatch.GetTimestamp();
        _fpsFrames = 0;

        if (!SpawnDecoder(ffmpeg, out _))
        {
            _running = false;
            return false;
        }
        _log("Wi-Fi H.264 解码器已启动 (ffmpeg yuv4mpegpipe, 动态横竖屏自适应)");
        return true;
    }

    private bool SpawnDecoder(string ffmpegPath, out Process? oldProc)
    {
        oldProc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var a = psi.ArgumentList;
            a.Add("-hide_banner");
            a.Add("-loglevel"); a.Add("error");
            // NOTE: Do NOT pass -fflags nobuffer with ffmpeg 9 + raw h264 -> yuv4mpegpipe:
            // it leaves frame timing unset (F1200000:1) and causes yuv4mpegpipe to emit 0 frames.
            a.Add("-flags"); a.Add("low_delay");
            a.Add("-probesize"); a.Add("32768");
            a.Add("-analyzeduration"); a.Add("0");
            a.Add("-f"); a.Add("h264");
            a.Add("-i"); a.Add("pipe:0");
            a.Add("-fps_mode"); a.Add("passthrough");
            // Pocket 3 H.264 live view is BT.709 limited-range; convert accurately for OpenCV YUV2BGR_I420 (BT.601).
            a.Add("-vf"); a.Add("scale=in_color_matrix=bt709:out_color_matrix=bt601:in_range=tv:out_range=tv:flags=accurate_rnd+full_chroma_int+bicubic");
            a.Add("-f"); a.Add("yuv4mpegpipe");
            a.Add("-pix_fmt"); a.Add("yuv420p");
            a.Add("pipe:1");

            var proc = Process.Start(psi);
            if (proc == null) return false;
            int gen;
            lock (_procLock)
            {
                oldProc = _ffmpeg;
                gen = Interlocked.Increment(ref _decoderGen);
                _ffmpeg = proc;
                _ffmpegIn = proc.StandardInput.BaseStream;
            }
            proc.ErrorDataReceived += (_, e) =>
            {
                if (_running && gen == Volatile.Read(ref _decoderGen) && !string.IsNullOrWhiteSpace(e.Data))
                    _log($"[ffmpeg-wifi] {e.Data}");
            };
            proc.BeginErrorReadLine();

            var stdout = proc.StandardOutput.BaseStream;
            _readerThread = new Thread(() => ReadY4mLoop(gen, stdout))
            {
                IsBackground = true,
                Name = $"Pocket3WifiY4mReader-{gen}",
            };
            _readerThread.Start();
            return true;
        }
        catch (Exception ex)
        {
            _log($"Wi-Fi H.264 解码器启动失败: {ex.Message}");
            return false;
        }
    }

    private static void DisposeProcessAsync(Process? proc)
    {
        if (proc == null) return;
        Task.Run(() =>
        {
            try { proc.StandardInput.BaseStream.Close(); } catch { }
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { proc.Dispose(); } catch { }
        });
    }

    public void FeedDatagram(byte[] datagram)
    {
        Interlocked.Increment(ref _videoPackets);
        if (_loggedRawCount < 3)
        {
            _loggedRawCount++;
            int take = Math.Min(datagram.Length, 56);
            _log($"[vid-raw#{_loggedRawCount}] len={datagram.Length} head={Convert.ToHexString(datagram.AsSpan(0, take))}");
        }
        if (datagram.Length < MediaFragmentOffset || datagram[6] != 0x02)
        {
            Interlocked.Increment(ref _malformedPackets);
            return;
        }
        ushort pktSeq = BinaryPrimitives.ReadUInt16LittleEndian(datagram.AsSpan(4, 2));

        long nowTs = Stopwatch.GetTimestamp();
        if (_partial != null && (nowTs - _partialStartedTs) * (1_000_000_000.0 / Stopwatch.Frequency) > MaxPartialAgeTicks)
        {
            Interlocked.Increment(ref _droppedPartial);
            ResetAssembler();
        }

        int fragSize = datagram.Length - MediaFragmentOffset;
        bool isFirst = fragSize >= 4
            && datagram[MediaFragmentOffset] == 0x00
            && datagram[MediaFragmentOffset + 1] == 0x00
            && datagram[MediaFragmentOffset + 2] == 0x01
            && datagram[MediaFragmentOffset + 3] == 0xFF;

        if (isFirst)
        {
            if (_partial != null)
            {
                Interlocked.Increment(ref _droppedPartial);
                ResetAssembler();
            }
            if (fragSize < FirstFragmentHeaderSize)
            {
                Interlocked.Increment(ref _malformedPackets);
                return;
            }
            uint announced = BinaryPrimitives.ReadUInt32LittleEndian(datagram.AsSpan(MediaFragmentOffset + 4, 4));
            if (announced == 0 || announced > MaxMessageSize)
            {
                Interlocked.Increment(ref _malformedPackets);
                return;
            }
            _expectedLen = (int)announced;
            _partial = new byte[_expectedLen];
            _partialSize = 0;
            _partialStartedTs = nowTs;
            _lastMediaSeq = pktSeq;
            _hasLastMediaSeq = true;
            AppendFragment(datagram, MediaFragmentOffset + FirstFragmentHeaderSize);
        }
        else
        {
            if (_partial == null || fragSize <= 0)
            {
                Interlocked.Increment(ref _joinedMid);
                return;
            }
            // Pocket 3 UDP media packet sequence advances by +8 per datagram; drop partial on gap to avoid splicing frames.
            if (_hasLastMediaSeq)
            {
                if (pktSeq == _lastMediaSeq)
                    return; // duplicate datagram
                ushort expectedSeq = unchecked((ushort)(_lastMediaSeq + 8));
                if (pktSeq != expectedSeq)
                {
                    Interlocked.Increment(ref _seqGapDrops);
                    Interlocked.Increment(ref _droppedPartial);
                    ResetAssembler();
                    return;
                }
            }
            _lastMediaSeq = pktSeq;
            _hasLastMediaSeq = true;
            AppendFragment(datagram, MediaFragmentOffset);
        }

        if (_partial != null && _partialSize >= _expectedLen)
        {
            var complete = _partial;
            ResetAssembler();
            Interlocked.Increment(ref _completedMessages);
            if (_loggedMsgCount < 10)
            {
                _loggedMsgCount++;
                int headLen = Math.Min(complete.Length, 24);
                _log($"[vid-msg#{_loggedMsgCount}] len={complete.Length} nals=[{SummarizeNals(complete)}] head={Convert.ToHexString(complete.AsSpan(0, headLen))}");
            }
            WriteAccessUnit(complete);
        }
    }

    private static string SummarizeNals(byte[] data)
    {
        var tags = new List<string>(6);
        for (int i = 0; i + 4 < data.Length && tags.Count < 6; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                int nalOff = -1;
                if (data[i + 2] == 1) nalOff = i + 3;
                else if (i + 5 < data.Length && data[i + 2] == 0 && data[i + 3] == 1) nalOff = i + 4;
                if (nalOff >= 0 && nalOff < data.Length)
                {
                    byte hdr = data[nalOff];
                    tags.Add($"0x{hdr:X2}(h264={hdr & 0x1F}/h265={(hdr >> 1) & 0x3F})");
                    i = nalOff;
                }
            }
        }
        return tags.Count == 0 ? "none" : string.Join(",", tags);
    }

    private void AppendFragment(byte[] src, int offset)
    {
        if (_partial == null) return;
        int avail = src.Length - offset;
        if (avail <= 0) return;
        int copy = Math.Min(avail, _expectedLen - _partialSize);
        Buffer.BlockCopy(src, offset, _partial, _partialSize, copy);
        _partialSize += copy;
    }

    private void ResetAssembler()
    {
        _partial = null;
        _expectedLen = 0;
        _partialSize = 0;
        _hasLastMediaSeq = false;
    }

    private void WriteAccessUnit(byte[] h264)
    {
        if (!_running) return;
        bool hasValidDims = TryParseSpsDimensions(h264, out int spsW, out int spsH);
        bool hasSps = hasValidDims || ContainsSpsNal(h264);
        if (!_seenSps)
        {
            if (!hasSps) return;
            _seenSps = true;
            _streamWidth = hasValidDims ? spsW : 0;
            _streamHeight = hasValidDims ? spsH : 0;
            _log(hasValidDims
                ? $"Wi-Fi H.264 收到首个 SPS/IDR 关键帧 ({h264.Length} B, {spsW}×{spsH})"
                : $"Wi-Fi H.264 收到首个 SPS/IDR 关键帧 ({h264.Length} B, 分辨率待解码)");
        }
        else if (hasValidDims && spsW > 0 && spsH > 0)
        {
            if (_streamWidth == 0 || _streamHeight == 0)
            {
                _streamWidth = spsW;
                _streamHeight = spsH;
            }
            else if ((spsW != _streamWidth || spsH != _streamHeight) && _ffmpegPath != null)
            {
                // ffmpeg yuv4mpegpipe locks output dimensions at the initial YUV4MPEG2 header and stretches
                // subsequent frames if orientation changes (e.g. 720x1280 <-> 1280x720). Respawn cleanly on SPS.
                _log($"Wi-Fi 图传分辨率切换 {_streamWidth}×{_streamHeight} -> {spsW}×{spsH}，无缝重建解码器");
                _streamWidth = spsW;
                _streamHeight = spsH;
                if (SpawnDecoder(_ffmpegPath, out var oldProc))
                    DisposeProcessAsync(oldProc);
            }
        }

        Stream? stdin;
        lock (_procLock) stdin = _ffmpegIn;
        if (stdin == null) return;
        try
        {
            stdin.Write(h264, 0, h264.Length);
            stdin.Flush();
            long total = Interlocked.Add(ref _bytesWritten, h264.Length);
            long winBytes = Interlocked.Add(ref _bpsWindowBytes, h264.Length);
            long nowTs = Stopwatch.GetTimestamp();
            double elapsed = (nowTs - _bpsWindowTs) / (double)Stopwatch.Frequency;
            if (elapsed >= 1.0)
            {
                Volatile.Write(ref _bitrateMbps, (winBytes * 8.0 / elapsed) / 1_000_000.0);
                Interlocked.Exchange(ref _bpsWindowBytes, 0);
                _bpsWindowTs = nowTs;
            }
            if (_loggedWriteCount < 5)
            {
                _loggedWriteCount++;
                _log($"[vid-wr#{_loggedWriteCount}] +{h264.Length}B total={total}B");
            }
        }
        catch (Exception ex)
        {
            if (_running) _log($"Wi-Fi ffmpeg stdin 写入失败: {ex.Message}");
        }
    }

    public static bool ContainsSpsNal(byte[] data)
    {
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            int nalOff = -1;
            if (data[i + 2] == 1) nalOff = i + 3;
            else if (i + 5 < data.Length && data[i + 2] == 0 && data[i + 3] == 1) nalOff = i + 4;
            if (nalOff >= 0 && nalOff < data.Length && (data[nalOff] & 0x1F) == 7)
                return true;
        }
        return false;
    }

    public static bool TryParseSpsDimensions(byte[] data, out int width, out int height)
    {
        width = 0;
        height = 0;
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            int nalOff = -1;
            if (data[i + 2] == 1) nalOff = i + 3;
            else if (i + 5 < data.Length && data[i + 2] == 0 && data[i + 3] == 1) nalOff = i + 4;
            if (nalOff < 0 || nalOff >= data.Length) continue;
            if ((data[nalOff] & 0x1F) != 7) { i = nalOff; continue; }

            // Extract RBSP up to the next start code (strip emulation prevention 00 00 03 -> 00 00)
            int nalEnd = data.Length;
            for (int j = nalOff + 1; j + 2 < data.Length; j++)
            {
                if (data[j] == 0 && data[j + 1] == 0 && (data[j + 2] == 1 || (j + 3 < data.Length && data[j + 2] == 0 && data[j + 3] == 1)))
                {
                    nalEnd = j;
                    break;
                }
            }
            var rbsp = new byte[nalEnd - nalOff - 1];
            int rLen = 0;
            for (int j = nalOff + 1; j < nalEnd; j++)
            {
                if (j + 2 < nalEnd && data[j] == 0 && data[j + 1] == 0 && data[j + 2] == 3)
                {
                    rbsp[rLen++] = 0;
                    rbsp[rLen++] = 0;
                    j += 2;
                }
                else
                {
                    rbsp[rLen++] = data[j];
                }
            }

            if (TryDecodeSpsRbsp(rbsp.AsSpan(0, rLen), out width, out height))
                return true;
            width = 0;
            height = 0;
            return false;
        }
        return false;
    }

    private static bool TryDecodeSpsRbsp(ReadOnlySpan<byte> rbsp, out int width, out int height)
    {
        width = 0;
        height = 0;
        var br = new BitReader(rbsp);
        if (!br.TryReadBits(8, out uint profileIdc)) return false;
        if (!br.TryReadBits(16, out _)) return false; // constraint flags + level_idc
        if (!br.TryReadUe(out _)) return false;       // seq_parameter_set_id

        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            if (!br.TryReadUe(out uint chromaFormatIdc)) return false;
            if (chromaFormatIdc == 3 && !br.TryReadBits(1, out _)) return false;
            if (!br.TryReadUe(out _) || !br.TryReadUe(out _) || !br.TryReadBits(1, out _)) return false;
            if (!br.TryReadBits(1, out uint seqScalingMatrix)) return false;
            if (seqScalingMatrix != 0)
            {
                int listCount = chromaFormatIdc != 3 ? 8 : 12;
                for (int k = 0; k < listCount; k++)
                {
                    if (!br.TryReadBits(1, out uint present)) return false;
                    if (present == 0) continue;
                    int size = k < 6 ? 16 : 64;
                    int lastScale = 8, nextScale = 8;
                    for (int s = 0; s < size; s++)
                    {
                        if (nextScale != 0)
                        {
                            if (!br.TryReadSe(out int delta)) return false;
                            nextScale = (lastScale + delta + 256) % 256;
                        }
                        lastScale = nextScale == 0 ? lastScale : nextScale;
                    }
                }
            }
        }

        if (!br.TryReadUe(out _)) return false; // log2_max_frame_num_minus4
        if (!br.TryReadUe(out uint pocType)) return false;
        if (pocType == 0)
        {
            if (!br.TryReadUe(out _)) return false;
        }
        else if (pocType == 1)
        {
            if (!br.TryReadBits(1, out _) || !br.TryReadSe(out _) || !br.TryReadSe(out _)) return false;
            if (!br.TryReadUe(out uint numRef)) return false;
            for (uint k = 0; k < numRef; k++)
                if (!br.TryReadSe(out _)) return false;
        }

        if (!br.TryReadUe(out _)) return false;       // max_num_ref_frames
        if (!br.TryReadBits(1, out _)) return false;  // gaps_in_frame_num_value_allowed_flag
        if (!br.TryReadUe(out uint picW)) return false;
        if (!br.TryReadUe(out uint picH)) return false;
        if (!br.TryReadBits(1, out uint frameMbsOnly)) return false;
        if (frameMbsOnly == 0 && !br.TryReadBits(1, out _)) return false;
        if (!br.TryReadBits(1, out _)) return false;  // direct_8x8_inference_flag
        if (!br.TryReadBits(1, out uint cropFlag)) return false;

        uint cropL = 0, cropR = 0, cropT = 0, cropB = 0;
        if (cropFlag != 0)
        {
            if (!br.TryReadUe(out cropL) || !br.TryReadUe(out cropR) || !br.TryReadUe(out cropT) || !br.TryReadUe(out cropB))
                return false;
        }

        int w = (int)((picW + 1) * 16 - 2 * (cropL + cropR));
        int h = (int)((2 - frameMbsOnly) * (picH + 1) * 16 - 2 * (cropT + cropB));
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return false;
        width = w;
        height = h;
        return true;
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _bitPos;
        public BitReader(ReadOnlySpan<byte> data) { _data = data; _bitPos = 0; }

        public bool TryReadBits(int count, out uint value)
        {
            value = 0;
            if (_bitPos + count > _data.Length * 8) return false;
            for (int i = 0; i < count; i++)
            {
                int b = (_data[_bitPos >> 3] >> (7 - (_bitPos & 7))) & 1;
                value = (value << 1) | (uint)b;
                _bitPos++;
            }
            return true;
        }

        public bool TryReadUe(out uint value)
        {
            value = 0;
            int zeros = 0;
            while (true)
            {
                if (!TryReadBits(1, out uint bit)) return false;
                if (bit == 1) break;
                if (++zeros > 31) return false;
            }
            if (zeros == 0) { value = 0; return true; }
            if (!TryReadBits(zeros, out uint tail)) return false;
            value = ((1u << zeros) - 1u) + tail;
            return true;
        }

        public bool TryReadSe(out int value)
        {
            value = 0;
            if (!TryReadUe(out uint k)) return false;
            value = (k & 1) != 0 ? (int)((k + 1) >> 1) : -(int)(k >> 1);
            return true;
        }
    }

    private void ReadY4mLoop(int gen, Stream stream)
    {
        try
        {
            string? header = ReadAsciiLine(stream);
            if (string.IsNullOrEmpty(header) || !header.StartsWith("YUV4MPEG2", StringComparison.Ordinal))
            {
                if (_running && gen == Volatile.Read(ref _decoderGen))
                    _log($"Wi-Fi Y4M 流头异常: {header ?? "<null>"}");
                return;
            }
            int w = 0, h = 0;
            ParseY4mDims(header, ref w, ref h);
            if (w <= 0 || h <= 0) return;

            byte[] planeBuf = new byte[w * h * 3 / 2];
            while (_running && gen == Volatile.Read(ref _decoderGen))
            {
                string? frameHdr = ReadAsciiLine(stream);
                if (frameHdr == null) break;
                if (frameHdr.StartsWith("YUV4MPEG2", StringComparison.Ordinal))
                {
                    ParseY4mDims(frameHdr, ref w, ref h);
                    if (w > 0 && h > 0) planeBuf = new byte[w * h * 3 / 2];
                    continue;
                }
                if (!frameHdr.StartsWith("FRAME", StringComparison.Ordinal)) continue;

                int need = w * h * 3 / 2;
                if (planeBuf.Length != need) planeBuf = new byte[need];
                if (!ReadExact(stream, planeBuf, need)) break;
                if (!_running || gen != Volatile.Read(ref _decoderGen)) break;

                using var i420 = Mat.FromPixelData(h * 3 / 2, w, MatType.CV_8UC1, planeBuf);
                var bgr = new Mat();
                Cv2.CvtColor(i420, bgr, ColorConversionCodes.YUV2BGR_I420);

                lock (_frameLock)
                {
                    if (!_running || gen != Volatile.Read(ref _decoderGen)) { bgr.Dispose(); break; }
                    _latestFrame?.Dispose();
                    _latestFrame = bgr;
                    _latestSeq++;
                }

                Volatile.Write(ref _currentWidth, w);
                Volatile.Write(ref _currentHeight, h);
                int total = Interlocked.Increment(ref _decodedFrames);
                _fpsFrames++;
                long now = Stopwatch.GetTimestamp();
                double elapsed = (now - _fpsWindowTs) / (double)Stopwatch.Frequency;
                if (elapsed >= 0.8 || total == 1)
                {
                    double fps = elapsed > 0.05 ? _fpsFrames / elapsed : 0;
                    _fpsFrames = 0;
                    _fpsWindowTs = now;
                    StatsUpdated?.Invoke(new FrameStats(fps, w, h, "WiFi-H264", 0));
                }
            }
        }
        catch (Exception ex)
        {
            if (_running && gen == Volatile.Read(ref _decoderGen))
                _log($"Wi-Fi Y4M 读取异常: {ex.Message}");
        }
    }

    public bool TryAcquireLatestFrame(ref long lastSeq, out Mat? mat)
    {
        lock (_frameLock)
        {
            if (_latestFrame == null || _latestSeq == lastSeq)
            {
                mat = null;
                return false;
            }
            lastSeq = _latestSeq;
            mat = _latestFrame.Clone();
            return true;
        }
    }

    private static void ParseY4mDims(string line, ref int w, ref int h)
    {
        foreach (var tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Length > 1 && tok[0] == 'W' && int.TryParse(tok.AsSpan(1), out int tw)) w = tw;
            else if (tok.Length > 1 && tok[0] == 'H' && int.TryParse(tok.AsSpan(1), out int th)) h = th;
        }
    }

    private static string? ReadAsciiLine(Stream s)
    {
        var sb = new StringBuilder(64);
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0) return sb.Length == 0 ? null : sb.ToString();
            if (b == '\n') return sb.ToString();
            if (b != '\r' && sb.Length < 512) sb.Append((char)b);
        }
    }

    private static bool ReadExact(Stream s, byte[] buf, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buf, read, count - read);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    public void Stop()
    {
        _running = false;
        Interlocked.Increment(ref _decoderGen);
        Process? proc;
        Stream? stdin;
        lock (_procLock)
        {
            proc = _ffmpeg;
            stdin = _ffmpegIn;
            _ffmpeg = null;
            _ffmpegIn = null;
        }
        try { stdin?.Close(); } catch { }
        try
        {
            if (proc != null && !proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
        _readerThread?.Join(500);
        _readerThread = null;
        try { proc?.Dispose(); } catch { }
        ResetAssembler();
        lock (_frameLock)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }
    }

    public void Dispose() => Stop();
}
