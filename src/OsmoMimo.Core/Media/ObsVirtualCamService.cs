using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using OpenCvSharp;

namespace OsmoMimo.Core.Media;

/// <summary>
/// Byte-exact C# writer for OBS Studio's Windows Virtual Camera shared memory queue ("OBSVirtualCamVideo").
/// Layout matches obs-studio/plugins/win-dshow/shared-memory-queue.c & pyvirtualcam:
///   - queue_header: Pack=8 (MSVC x64 default), 4-byte pad at 0x24, uint64 interval at 0x28, aligned to 96 bytes.
///   - frame_header: 32 bytes (uint64 timestamp at +0, reserved padding +8..+31), NV12 payload at +32.
///   - write_idx & read_idx increment monotonically; slot = idx % 3.
/// </summary>
public sealed class ObsVirtualCamService : IDisposable
{
    private const string VideoQueueName = "OBSVirtualCamVideo";
    private const string ObsVcamClsid = "{A3FCE0F5-3493-419F-958A-ABA1250EC20B}";
    private const uint QueueTypeVideo = 0;
    private const uint StateInvalid = 0;
    private const uint StateStarting = 1;
    private const uint StateReady = 2;
    private const uint StateStopping = 3;
    private const uint FrameHeaderSize = 32u;

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct QueueHeader
    {
        public uint WriteIdx;   // 0x00
        public uint ReadIdx;    // 0x04
        public uint State;      // 0x08
        public uint Offset0;    // 0x0C
        public uint Offset1;    // 0x10
        public uint Offset2;    // 0x14
        public uint Type;       // 0x18
        public uint Cx;         // 0x1C
        public uint Cy;         // 0x20
        public uint Pad;        // 0x24 (explicit 4-byte alignment padding for uint64 interval)
        public ulong Interval;  // 0x28
        public uint R0, R1, R2, R3, R4, R5, R6, R7; // 0x30..0x4F
    }

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private int _width, _height;
    private uint _headerSize, _frameSize;
    private readonly uint[] _offsets = new uint[3];
    private uint _writeIdx;
    private bool _wroteFirstFrame;
    private long _startTicks;
    private byte[]? _nv12Buf;
    private volatile bool _active;

    public bool IsActive => _active;
    public string DeviceName => _active ? "OBS Virtual Camera" : "";

    public static bool IsObsVirtualCamInstalled()
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{ObsVcamClsid}");
            if (key != null) return true;
            using var key32 = Registry.ClassesRoot.OpenSubKey($@"WOW6432Node\CLSID\{ObsVcamClsid}");
            return key32 != null;
        }
        catch { return false; }
    }

    private static uint Align32(uint size) => (size + 31u) & ~31u;

    public (bool Ok, string Message) Start(int width, int height, int fps = 30)
    {
        Stop();
        if (!IsObsVirtualCamInstalled())
            return (false, "未检测到已注册的 OBS Virtual Camera（请先安装 OBS Studio）");

        // NV12 requires even dimensions
        int w = Math.Max(64, width & ~1);
        int h = Math.Max(64, height & ~1);
        int safeFps = Math.Clamp(fps, 15, 60);

        uint ySize = (uint)(w * h);
        uint uvSize = ySize / 2;
        uint payloadSize = ySize + uvSize;
        _headerSize = Align32((uint)Marshal.SizeOf<QueueHeader>()); // 80 -> 96 bytes
        _frameSize = Align32(FrameHeaderSize + payloadSize);        // 32 + payload, aligned to 32
        uint totalSize = _headerSize + _frameSize * 3u;

        _offsets[0] = _headerSize;
        _offsets[1] = _headerSize + _frameSize;
        _offsets[2] = _headerSize + _frameSize * 2u;

        try
        {
            _mmf = MemoryMappedFile.CreateOrOpen(VideoQueueName, totalSize, MemoryMappedFileAccess.ReadWrite);
            _view = _mmf.CreateViewAccessor(0, totalSize, MemoryMappedFileAccess.ReadWrite);

            // Clear header area first so reserved/padding bytes are strictly zero
            _view.WriteArray(0, new byte[_headerSize], 0, (int)_headerSize);

            var hdr = new QueueHeader
            {
                WriteIdx = 0,
                ReadIdx = 0,
                State = StateStarting,
                Offset0 = _offsets[0],
                Offset1 = _offsets[1],
                Offset2 = _offsets[2],
                Type = QueueTypeVideo,
                Cx = (uint)w,
                Cy = (uint)h,
                Pad = 0,
                Interval = (ulong)(10_000_000L / safeFps),
            };
            _view.Write(0, ref hdr);

            _width = w;
            _height = h;
            _writeIdx = 0;
            _wroteFirstFrame = false;
            _nv12Buf = new byte[payloadSize];
            _startTicks = Stopwatch.GetTimestamp();
            _active = true;
            return (true, "OBS Virtual Camera");
        }
        catch (Exception ex)
        {
            Stop();
            return (false, $"启动虚拟摄像头失败: {ex.Message}");
        }
    }

    public unsafe void Send(Mat bgr)
    {
        if (!_active || _view == null || _nv12Buf == null) return;
        try
        {
            Mat src = bgr;
            Mat? resized = null;
            if (bgr.Cols != _width || bgr.Rows != _height)
            {
                resized = new Mat();
                Cv2.Resize(bgr, resized, new Size(_width, _height), 0, 0, InterpolationFlags.Linear);
                src = resized;
            }
            try
            {
                using var i420 = new Mat();
                Cv2.CvtColor(src, i420, ColorConversionCodes.BGR2YUV_I420);

                int yLen = _width * _height;
                int uvPlaneLen = yLen / 4;
                byte* p = (byte*)i420.DataPointer;
                // Copy Y plane directly
                Marshal.Copy((IntPtr)p, _nv12Buf, 0, yLen);
                // Interleave U and V into NV12 UV plane
                byte* uPtr = p + yLen;
                byte* vPtr = uPtr + uvPlaneLen;
                int dst = yLen;
                for (int i = 0; i < uvPlaneLen; i++)
                {
                    _nv12Buf[dst++] = uPtr[i];
                    _nv12Buf[dst++] = vPtr[i];
                }

                uint nextIdx = _writeIdx + 1u;
                uint slot = nextIdx % 3u;
                uint off = _offsets[slot];
                ulong ts = (ulong)((Stopwatch.GetTimestamp() - _startTicks) * 10_000_000.0 / Stopwatch.Frequency);
                _view.Write(off, ts);
                _view.WriteArray(off + FrameHeaderSize, _nv12Buf, 0, _nv12Buf.Length);

                _writeIdx = nextIdx;
                Interlocked.MemoryBarrier();
                _view.Write(0, _writeIdx); // write_idx (0x00)
                _view.Write(4, _writeIdx); // read_idx  (0x04)
                if (!_wroteFirstFrame)
                {
                    _wroteFirstFrame = true;
                    _view.Write(8, StateReady); // state (0x08) -> READY after first valid frame
                }
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch { }
    }

    public void Stop()
    {
        _active = false;
        _wroteFirstFrame = false;
        if (_view != null)
        {
            try
            {
                _view.Write(8, StateStopping);
                _view.Write(8, StateInvalid);
            }
            catch { }
            try { _view.Dispose(); } catch { }
            _view = null;
        }
        if (_mmf != null)
        {
            try { _mmf.Dispose(); } catch { }
            _mmf = null;
        }
        _nv12Buf = null;
    }

    public void Dispose() => Stop();
}
