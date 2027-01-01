using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using OsmoMimo.Core.Models;

namespace OsmoMimo.Core.Hardware;

/// <summary>
/// In-process native Windows DirectShow (IAMCameraControl/IAMStreamConfig/IKsTopologyInfo/IKsControl)
/// and WASAPI audio meter/volume controller for DJI Osmo Pocket 3.
/// Replaces the legacy PocketBridge.exe subprocess with direct zero-IPC C# events.
/// </summary>
public sealed class PocketHardwareService : IDisposable
{
    public event Action<AxisPose>? PoseUpdated;
    public event Action<AudioMeterSample>? AudioMeterUpdated;
    public event Action<string>? DeviceLost;
    public event Action<string>? AudioDeviceLost;

    #region COM Guids & Interfaces
    private static class Guids
    {
        public static readonly Guid CLSID_SystemDeviceEnum = new("62BE5D10-60EB-11d0-BD3B-00A0C911CE86");
        public static readonly Guid CLSID_VideoInputDeviceCategory = new("860BB310-5D01-11d0-BD3B-00A0C911CE86");
        public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        public static readonly Guid IID_IPropertyBag = new("55272A00-42CB-11CE-8135-00AA004BB851");
        public static readonly Guid IID_IBaseFilter = new("56a86895-0ad4-11ce-b03a-0020af0ba770");
        public static readonly Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
        public static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
        public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        public static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        public static readonly Guid FORMAT_VideoInfo = new("05589f80-c356-11ce-bf01-00aa0055595a");
        public static readonly Guid FORMAT_VideoInfo2 = new("f72a76a0-eb0a-11d0-ace4-0000c0cc16ba");
        public static readonly Guid KSNODETYPE_DEV_SPECIFIC = new("941C7AC0-C559-11D0-8A2B-00A0C9255AC1");
    }

    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator(ref Guid pType, out IEnumMoniker ppEnumMoniker, int dwFlags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string pszPropName, out object pVar, IntPtr pErrorLog);
        [PreserveSig] int Write([MarshalAs(UnmanagedType.LPWStr)] string pszPropName, ref object pVar);
    }

    [ComImport, Guid("C6E13370-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMCameraControl
    {
        [PreserveSig] int GetRange(int property, out int pMin, out int pMax, out int pStep, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int property, int lValue, int flags);
        [PreserveSig] int Get(int property, out int lValue, out int flags);
    }

    [ComImport, Guid("C6E13360-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMVideoProcAmp
    {
        [PreserveSig] int GetRange(int property, out int pMin, out int pMax, out int pStep, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int property, int lValue, int flags);
        [PreserveSig] int Get(int property, out int lValue, out int flags);
    }

    [ComImport, Guid("56a86895-0ad4-11ce-b03a-0020af0ba770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IBaseFilter
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int Stop();
        [PreserveSig] int Pause();
        [PreserveSig] int Run(long tStart);
        [PreserveSig] int GetState(int dwMilliSecsTimeout, out int filtState);
        [PreserveSig] int SetSyncSource(IntPtr pClock);
        [PreserveSig] int GetSyncSource(out IntPtr pClock);
        [PreserveSig] int EnumPins(out IEnumPins ppEnum);
        [PreserveSig] int FindPin([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr ppPin);
        [PreserveSig] int QueryFilterInfo(IntPtr pInfo);
        [PreserveSig] int JoinFilterGraph(IntPtr pGraph, [MarshalAs(UnmanagedType.LPWStr)] string pName);
        [PreserveSig] int QueryVendorInfo([MarshalAs(UnmanagedType.LPWStr)] out string pVendorInfo);
    }

    [ComImport, Guid("56a86892-0ad4-11ce-b03a-0020af0ba770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumPins
    {
        [PreserveSig] int Next(int cPins, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] ppPins, out int pcFetched);
        [PreserveSig] int Skip(int cPins);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumPins ppEnum);
    }

    [ComImport, Guid("C6E13340-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMStreamConfig
    {
        [PreserveSig] int SetFormat(IntPtr pmt);
        [PreserveSig] int GetFormat(out IntPtr ppmt);
        [PreserveSig] int GetNumberOfCapabilities(out int piCount, out int piSize);
        [PreserveSig] int GetStreamCaps(int iIndex, out IntPtr ppmt, IntPtr pScc);
    }

    [ComImport, Guid("720D4AC0-7533-11D0-A5D6-28DB04C10000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsTopologyInfo
    {
        [PreserveSig] int get_NumCategories(out uint pdwNumCategories);
        [PreserveSig] int get_Category(uint dwIndex, out Guid pCategory);
        [PreserveSig] int get_NumConnections(out uint pdwNumConnections);
        [PreserveSig] int get_ConnectionInfo(uint dwIndex, IntPtr pConnectionInfo);
        [PreserveSig] int get_NodeName(uint dwNodeId, [MarshalAs(UnmanagedType.LPWStr)] out string pwchNodeName);
        [PreserveSig] int get_NumNodes(out uint pdwNumNodes);
        [PreserveSig] int get_NodeType(uint dwNodeId, out Guid pNodeType);
        [PreserveSig] int CreateNodeInstance(uint dwNodeId, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object ppvObject);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty(IntPtr property, uint propertyLength, IntPtr propertyData, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsMethod(IntPtr method, uint methodLength, IntPtr methodData, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsEvent(IntPtr ev, uint eventLength, IntPtr eventData, uint dataLength, out uint bytesReturned);
    }

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct VIDEOINFOHEADER { public RECT rcSource, rcTarget; public uint dwBitRate, dwBitErrorRate; public long AvgTimePerFrame; public BITMAPINFOHEADER bmiHeader; }
    [StructLayout(LayoutKind.Sequential)] private struct VIDEOINFOHEADER2 { public RECT rcSource, rcTarget; public uint dwBitRate, dwBitErrorRate; public long AvgTimePerFrame; public uint dwInterlaceFlags, dwCopyProtectFlags, dwPictAspectRatioX, dwPictAspectRatioY, dwControlFlags, dwReserved2; public BITMAPINFOHEADER bmiHeader; }
    [StructLayout(LayoutKind.Sequential)] private struct AMMediaType { public Guid majortype, subtype; public int bFixedSizeSamples, bTemporalCompression; public uint lSampleSize; public Guid formattype; public IntPtr pUnk; public uint cbFormat; public IntPtr pbFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct VIDEO_STREAM_CONFIG_CAPS { public Guid guid; public uint VideoStandard; public SIZE InputSize, MinCroppingSize, MaxCroppingSize; public int CropGranularityX, CropGranularityY, CropAlignX, CropAlignY; public SIZE MinOutputSize, MaxOutputSize; public int OutputGranularityX, OutputGranularityY, StretchTapsX, StretchTapsY, ShrinkTapsX, ShrinkTapsY; public long MinFrameInterval, MaxFrameInterval; public int MinBitsPerSecond, MaxBitsPerSecond; }

    [StructLayout(LayoutKind.Sequential)] private struct PROPERTYKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Explicit)] private struct PROPVARIANT { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr ptrVal; }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
        [PreserveSig] int GetMeteringChannelCount(out uint pnChannelCount);
        [PreserveSig] int GetChannelsPeakValues(uint u32ChannelCount, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] afPeakValues);
        [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, IntPtr pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, IntPtr pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        [PreserveSig] int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);
        [PreserveSig] int VolumeStepUp(IntPtr pguidEventContext);
        [PreserveSig] int VolumeStepDown(IntPtr pguidEventContext);
        [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
        [PreserveSig] int GetVolumeRange(out float pflVolumeMindB, out float pflVolumeMaxdB, out float pflVolumeIncrementdB);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr pv);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);
    #endregion

    private sealed class AxisState
    {
        public string Name = "";
        public int PropertyId;
        public bool Supported;
        public int Min, Max, HwMax, Step = 1, Default, CapsFlags;
        public double Current, TargetVelocity, CurrentVelocity, Target, MoveSpeed = 90.0;
        public bool HasTarget, PendingFinalSend;
        public int LastSent = int.MinValue;
    }

    private static readonly string[] AxisOrder = { "pan", "tilt", "roll", "zoom" };
    private static readonly Dictionary<string, int> AxisPropMap = new()
    {
        ["pan"] = 0, ["tilt"] = 1, ["roll"] = 2, ["zoom"] = 3
    };

    private readonly object _lock = new();
    private readonly object _audioLock = new();
    private readonly Dictionary<string, AxisState> _axes = new();
    private readonly ConcurrentQueue<Action> _motionQueue = new();
    private readonly ConcurrentQueue<Action> _audioQueue = new();

    private volatile bool _running;
    private volatile bool _meterEnabled;
    private volatile bool _telemetryPoll;
    private Thread? _motionThread;
    private Thread? _meterThread;

    private object? _filterObj;
    private IAMCameraControl? _camCtrl;
    private IAMVideoProcAmp? _procAmp;
    private IMMDevice? _audioDevice;
    private IAudioMeterInformation? _audioMeter;
    private IAudioEndpointVolume? _audioVol;
    private IAudioClient? _audioClient;
    private IAudioCaptureClient? _captureClient;
    private int _capChannels;
    private int _capBitsPerSample;
    private bool _capIsFloat;
    private float _meterSmoothL;
    private float _meterSmoothR;

    public string ConnectedVideoName { get; private set; } = "";
    public string ConnectedVideoPath { get; private set; } = "";
    public string ConnectedAudioName { get; private set; } = "";
    public bool IsVideoConnected { get { lock (_lock) return _camCtrl != null; } }
    public bool IsTelemetryPollEnabled => _telemetryPoll;

    public PocketHardwareService()
    {
        foreach (var name in AxisOrder)
        {
            _axes[name] = new AxisState
            {
                Name = name,
                PropertyId = AxisPropMap[name],
            };
        }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _motionThread = new Thread(MotionLoop) { IsBackground = true, Name = "GimbalMotionLoop" };
        _motionThread.SetApartmentState(ApartmentState.MTA);
        _motionThread.Start();

        _meterThread = new Thread(AudioMeterLoop) { IsBackground = true, Name = "AudioMeterLoop" };
        _meterThread.SetApartmentState(ApartmentState.MTA);
        _meterThread.Start();
    }

    public (List<VideoDeviceInfo> Video, List<AudioDeviceInfo> Audio) ListDevices(bool includeFormats = true)
    {
        var vid = InvokeOnMotion(() => { try { return EnumVideoDevices(includeFormats); } catch { return new List<VideoDeviceInfo>(); } });
        var aud = InvokeOnAudio(() => { try { return EnumAudioDevices(); } catch { return new List<AudioDeviceInfo>(); } });
        return (vid, aud);
    }

    public ProbeResult ConnectVideo(string targetPathOrName = "", string requestedProfileId = CameraProfiles.AutoId)
        => InvokeOnMotion(() => ConnectVideoCore(targetPathOrName, requestedProfileId));

    private T InvokeOnMotion<T>(Func<T> func)
    {
        if (Thread.CurrentThread == _motionThread || !_running) return func();
        using var done = new ManualResetEventSlim(false);
        T res = default!;
        Exception? err = null;
        _motionQueue.Enqueue(() =>
        {
            try { res = func(); }
            catch (Exception ex) { err = ex; }
            finally { done.Set(); }
        });
        if (!done.Wait(8000))
            throw new TimeoutException("Motion thread request timed out");
        if (err != null) throw err;
        return res;
    }

    private void EnqueueMotion(Action action)
    {
        if (Thread.CurrentThread == _motionThread) action();
        else _motionQueue.Enqueue(action);
    }

    private T InvokeOnAudio<T>(Func<T> func)
    {
        if (Thread.CurrentThread == _meterThread || !_running) return func();
        using var done = new ManualResetEventSlim(false);
        T res = default!;
        Exception? err = null;
        _audioQueue.Enqueue(() =>
        {
            try { res = func(); }
            catch (Exception ex) { err = ex; }
            finally { done.Set(); }
        });
        if (!done.Wait(5000))
            throw new TimeoutException("Audio thread request timed out");
        if (err != null) throw err;
        return res;
    }

    private void EnqueueAudio(Action action)
    {
        if (Thread.CurrentThread == _meterThread) action();
        else _audioQueue.Enqueue(action);
    }

    private ProbeResult ConnectVideoCore(string targetPathOrName, string requestedProfileId)
    {
        lock (_lock)
        {
            DisconnectVideoUnlocked();
            var devEnum = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(Guids.CLSID_SystemDeviceEnum)!)!;
            Guid cat = Guids.CLSID_VideoInputDeviceCategory;
            if (devEnum.CreateClassEnumerator(ref cat, out var enumMon, 0) != 0 || enumMon == null)
            {
                Marshal.ReleaseComObject(devEnum);
                return new ProbeResult { Ok = false, Error = "No video capture devices found" };
            }

            var mon = new IMoniker[1];
            IMoniker? matched = null;
            string matchedName = "", matchedPath = "";
            int matchedPriority = -1;

            while (enumMon.Next(1, mon, IntPtr.Zero) == 0 && mon[0] != null)
            {
                string name = "", path = "";
                try
                {
                    Guid bagIid = Guids.IID_IPropertyBag;
                    mon[0].BindToStorage(null!, null!, ref bagIid, out var bagObj);
                    var bag = (IPropertyBag)bagObj;
                    if (bag.Read("FriendlyName", out var nv, IntPtr.Zero) == 0 && nv != null) name = nv.ToString() ?? "";
                    if (bag.Read("DevicePath", out var pv, IntPtr.Zero) == 0 && pv != null) path = pv.ToString() ?? "";
                    Marshal.ReleaseComObject(bagObj);
                }
                catch { }

                var (prof, isDji) = CameraProfiles.Detect(name, path);
                bool hit = false;
                int score = -1;
                if (!string.IsNullOrEmpty(targetPathOrName))
                {
                    if (string.Equals(path, targetPathOrName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, targetPathOrName, StringComparison.OrdinalIgnoreCase))
                    {
                        hit = true;
                        score = 1000;
                    }
                }
                else if (isDji)
                {
                    hit = true;
                    score = prof.Priority;
                }

                if (hit && score > matchedPriority)
                {
                    if (matched != null) Marshal.ReleaseComObject(matched);
                    matched = mon[0];
                    matchedName = name;
                    matchedPath = path;
                    matchedPriority = score;
                }
                else
                {
                    Marshal.ReleaseComObject(mon[0]);
                }
            }
            Marshal.ReleaseComObject(enumMon);
            Marshal.ReleaseComObject(devEnum);

            if (matched == null)
                return new ProbeResult { Ok = false, Error = "No matching camera found (enable Webcam mode or select a capture card in Settings)" };

            object? filterObj = null;
            Guid fIid = Guids.IID_IBaseFilter;
            try { matched.BindToObject(null!, null!, ref fIid, out filterObj); }
            catch (Exception ex)
            {
                Marshal.ReleaseComObject(matched);
                return new ProbeResult { Ok = false, Error = $"Failed to bind video device: {ex.Message}" };
            }
            Marshal.ReleaseComObject(matched);
            if (filterObj == null)
                return new ProbeResult { Ok = false, Error = "Failed to bind video device: null filter" };

            _filterObj = filterObj;
            _camCtrl = filterObj as IAMCameraControl;
            _procAmp = filterObj as IAMVideoProcAmp;
            ConnectedVideoName = matchedName;
            ConnectedVideoPath = matchedPath;

            var effectiveProfile = CameraProfiles.ResolveEffective(requestedProfileId, matchedName, matchedPath);
            var probe = new ProbeResult
            {
                Ok = true,
                Name = matchedName,
                Path = matchedPath,
                ProfileId = effectiveProfile.Id,
                ModelName = effectiveProfile.DisplayName,
                ShortTag = effectiveProfile.ShortTag,
                ConnectionBadge = effectiveProfile.ConnectionBadge,
                FilePrefix = effectiveProfile.FilePrefix,
                Verification = effectiveProfile.Verification,
                VideoProcAmpAvailable = _procAmp != null,
                Formats = ReadFormats((IBaseFilter)_filterObj),
                ExtensionUnits = ReadXuGuids(_filterObj),
            };

            if (_camCtrl != null)
            {
                foreach (var name in AxisOrder)
                {
                    var st = _axes[name];
                    int r = _camCtrl.GetRange(st.PropertyId, out int mn, out int mx, out int step, out int def, out int cf);
                    st.Supported = r == 0;
                    if (r == 0)
                    {
                        st.Min = mn; st.Max = mx; st.HwMax = mx; st.Step = step > 0 ? step : 1; st.Default = def; st.CapsFlags = cf;
                        if (_camCtrl.Get(st.PropertyId, out int cur, out _) == 0) { st.Current = cur; st.LastSent = cur; }
                        else { st.Current = def; st.LastSent = def; }
                        st.TargetVelocity = 0; st.CurrentVelocity = 0; st.HasTarget = false; st.PendingFinalSend = false;
                    }
                    probe.Axes[name] = new AxisCapability
                    {
                        Supported = st.Supported, Min = st.Min, Max = st.Max, HwMax = st.HwMax,
                        Step = st.Step, Default = st.Default, CapsFlags = st.CapsFlags, Current = (int)Math.Round(st.Current),
                    };
                }
            }

            string[] extraNames = { "exposure", "iris", "focus", "scanMode", "privacy", "panRel", "tiltRel", "rollRel", "zoomRel" };
            for (int i = 0; i < extraNames.Length; i++)
                probe.ExtraCameraControl[extraNames[i]] = _camCtrl != null && _camCtrl.GetRange(4 + i, out _, out _, out _, out _, out _) == 0;

            string[] ampNames = { "brightness", "contrast", "hue", "saturation", "sharpness", "gamma", "colorEnable", "whiteBalance", "backlightComp", "gain" };
            for (int i = 0; i < ampNames.Length; i++)
                probe.VideoProcAmp[ampNames[i]] = _procAmp != null && _procAmp.GetRange(i, out _, out _, out _, out _, out _) == 0;

            return probe;
        }
    }

    public (bool Ok, string Name, float Volume, bool Muted, string Error) ConnectAudio(string deviceIdOrName = "")
        => InvokeOnAudio(() => ConnectAudioCore(deviceIdOrName));

    private (bool, string, float, bool, string) ConnectAudioCore(string deviceIdOrName)
    {
        lock (_audioLock)
        {
            DisconnectAudioUnlocked();
            var devEnum = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(Guids.CLSID_MMDeviceEnumerator)!)!;
            if (devEnum.EnumAudioEndpoints(1, 1, out var col) != 0 || col == null)
            {
                Marshal.ReleaseComObject(devEnum);
                return (false, "", 1f, false, "无法枚举音频输入设备");
            }
            col.GetCount(out uint count);
            var pkFriendly = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
            IMMDevice? chosen = null;
            string chosenName = "";

            for (uint i = 0; i < count; i++)
            {
                if (col.Item(i, out var dev) != 0 || dev == null) continue;
                dev.GetId(out var id);
                string name = ReadFriendlyName(dev, ref pkFriendly);
                bool hit = !string.IsNullOrEmpty(deviceIdOrName)
                    ? string.Equals(id, deviceIdOrName, StringComparison.OrdinalIgnoreCase)
                      || name.Contains(deviceIdOrName, StringComparison.OrdinalIgnoreCase)
                    : CameraProfiles.IsDjiAudioName(name);
                if (hit && chosen == null) { chosen = dev; chosenName = name; }
                else Marshal.ReleaseComObject(dev);
            }
            Marshal.ReleaseComObject(col);
            Marshal.ReleaseComObject(devEnum);

            if (chosen == null) return (false, "", 1f, false, "未找到目标麦克风");
            _audioDevice = chosen;
            ConnectedAudioName = chosenName;

            Guid meterIid = Guids.IID_IAudioMeterInformation;
            if (chosen.Activate(ref meterIid, 23, IntPtr.Zero, out var meterObj) == 0)
                _audioMeter = meterObj as IAudioMeterInformation;

            Guid volIid = Guids.IID_IAudioEndpointVolume;
            if (chosen.Activate(ref volIid, 23, IntPtr.Zero, out var volObj) == 0)
                _audioVol = volObj as IAudioEndpointVolume;

            // Activate shared-mode capture client so Windows actually streams samples from the USB mic
            // (without an active IAudioClient, IAudioMeterInformation stays stuck at 0.0!)
            try
            {
                Guid acIid = Guids.IID_IAudioClient;
                if (chosen.Activate(ref acIid, 23, IntPtr.Zero, out var acObj) == 0 && acObj is IAudioClient ac)
                {
                    if (ac.GetMixFormat(out IntPtr pFmt) == 0 && pFmt != IntPtr.Zero)
                    {
                        try
                        {
                            ushort tag = (ushort)Marshal.ReadInt16(pFmt, 0);
                            _capChannels = (ushort)Marshal.ReadInt16(pFmt, 2);
                            _capBitsPerSample = (ushort)Marshal.ReadInt16(pFmt, 14);
                            _capIsFloat = tag == 3;
                            if (tag == 0xFFFE)
                            {
                                byte[] sub = new byte[16];
                                Marshal.Copy(IntPtr.Add(pFmt, 24), sub, 0, 16);
                                var g = new Guid(sub);
                                _capIsFloat = g == new Guid("00000003-0000-0010-8000-00aa00389b71");
                            }

                            // 100ms shared-mode buffer (1,000,000 * 100ns)
                            if (ac.Initialize(0, 0, 1_000_000, 0, pFmt, IntPtr.Zero) == 0)
                            {
                                Guid ccIid = Guids.IID_IAudioCaptureClient;
                                if (ac.GetService(ref ccIid, out var ccObj) == 0 && ccObj is IAudioCaptureClient cc)
                                {
                                    if (ac.Start() == 0)
                                    {
                                        _audioClient = ac;
                                        _captureClient = cc;
                                    }
                                    else
                                    {
                                        Marshal.ReleaseComObject(cc);
                                        Marshal.ReleaseComObject(ac);
                                    }
                                }
                                else Marshal.ReleaseComObject(ac);
                            }
                            else Marshal.ReleaseComObject(ac);
                        }
                        finally { CoTaskMemFree(pFmt); }
                    }
                    else Marshal.ReleaseComObject(ac);
                }
            }
            catch { }

            float level = 1f; bool muted = false;
            if (_audioVol != null)
            {
                _audioVol.GetMasterVolumeLevelScalar(out level);
                _audioVol.GetMute(out muted);
            }
            _meterSmoothL = 0f;
            _meterSmoothR = 0f;
            _meterEnabled = true;
            return (true, chosenName, level, muted, "");
        }
    }

    public void SetAudioVolume(float volume)
    {
        float v = Math.Clamp(volume, 0f, 1f);
        EnqueueAudio(() => { lock (_audioLock) { try { _audioVol?.SetMasterVolumeLevelScalar(v, IntPtr.Zero); } catch { } } });
    }

    public void SetAudioMute(bool muted)
    {
        EnqueueAudio(() => { lock (_audioLock) { try { _audioVol?.SetMute(muted, IntPtr.Zero); } catch { } } });
    }

    public void SetVelocity(double? pan = null, double? tilt = null, double? roll = null, double? zoom = null)
    {
        lock (_lock)
        {
            if (_camCtrl == null) return;
            void Apply(string name, double? val)
            {
                if (!val.HasValue) return;
                var st = _axes[name];
                if (!st.Supported) return;
                if (_telemetryPoll && name != "zoom") return;
                st.TargetVelocity = val.Value;
                if (Math.Abs(val.Value) > 0.001) st.HasTarget = false;
            }
            Apply("pan", pan); Apply("tilt", tilt); Apply("roll", roll); Apply("zoom", zoom);
        }
    }

    public void MoveTo(double? pan = null, double? tilt = null, double? roll = null, double? zoom = null, double speed = 95.0)
    {
        lock (_lock)
        {
            if (_camCtrl == null) return;
            double sp = Math.Clamp(speed, 10.0, 360.0);
            void Apply(string name, double? val)
            {
                if (!val.HasValue) return;
                var st = _axes[name];
                if (!st.Supported) return;
                if (_telemetryPoll && name != "zoom") return;
                st.TargetVelocity = 0;
                st.Target = Math.Clamp(val.Value, st.Min, st.Max);
                st.MoveSpeed = name == "zoom" ? sp * 1.8 : sp;
                st.HasTarget = true;
            }
            Apply("pan", pan); Apply("tilt", tilt); Apply("roll", roll); Apply("zoom", zoom);
        }
    }

    public void SetImmediate(double? pan = null, double? tilt = null, double? roll = null, double? zoom = null)
    {
        EnqueueMotion(() =>
        {
            lock (_lock)
            {
                if (_camCtrl == null) return;
                void Apply(string name, double? val)
                {
                    if (!val.HasValue) return;
                    var st = _axes[name];
                    if (!st.Supported) return;
                    if (_telemetryPoll && name != "zoom") return;
                    int iv = (int)Math.Round(Math.Clamp(val.Value, st.Min, st.Max));
                    st.TargetVelocity = 0; st.CurrentVelocity = 0; st.HasTarget = false; st.PendingFinalSend = false;
                    try { if (_camCtrl.Set(st.PropertyId, iv, 2) == 0) { st.Current = iv; st.LastSent = iv; } } catch { }
                }
                Apply("pan", pan); Apply("tilt", tilt); Apply("roll", roll); Apply("zoom", zoom);
            }
        });
    }

    public AxisPose GetPose()
    {
        return InvokeOnMotion(() =>
        {
            lock (_lock)
            {
                if (_camCtrl != null)
                {
                    foreach (var name in AxisOrder)
                    {
                        var st = _axes[name];
                        try
                        {
                            if (st.Supported && _camCtrl.Get(st.PropertyId, out int cur, out _) == 0)
                            {
                                st.Current = cur; st.LastSent = cur;
                            }
                        }
                        catch { }
                    }
                }
                return BuildPoseUnlocked();
            }
        });
    }

    public AxisPose SetPollMode(bool enabled)
    {
        return InvokeOnMotion(() =>
        {
            lock (_lock)
            {
                _telemetryPoll = enabled;
                foreach (var name in AxisOrder)
                {
                    var st = _axes[name];
                    if (!st.Supported) continue;
                    if (name != "zoom")
                    {
                        st.TargetVelocity = 0; st.CurrentVelocity = 0; st.HasTarget = false; st.PendingFinalSend = false;
                    }
                    try
                    {
                        if (_camCtrl != null && _camCtrl.Get(st.PropertyId, out int cur, out _) == 0)
                        {
                            st.Current = cur; st.LastSent = cur;
                        }
                    }
                    catch { }
                }
                return BuildPoseUnlocked();
            }
        });
    }

    public (int Min, int Max, int Current, AxisPose Pose) SetZoomMax(int requestedMax)
    {
        return InvokeOnMotion(() =>
        {
            lock (_lock)
            {
                var z = _axes["zoom"];
                if (!z.Supported) return (100, 400, 100, BuildPoseUnlocked());
                int hwMax = z.HwMax > 0 ? z.HwMax : z.Max;
                z.Max = Math.Clamp(requestedMax, z.Min, hwMax);
                if (z.Target > z.Max) z.Target = z.Max;
                if (z.Current > z.Max)
                {
                    z.Current = z.Max; z.TargetVelocity = 0; z.CurrentVelocity = 0; z.HasTarget = false;
                    try { if (_camCtrl != null && _camCtrl.Set(z.PropertyId, z.Max, 2) == 0) z.LastSent = z.Max; } catch { }
                }
                return (z.Min, z.Max, (int)Math.Round(z.Current), BuildPoseUnlocked());
            }
        });
    }

    public void StopMotion()
    {
        lock (_lock)
        {
            foreach (var st in _axes.Values) { st.TargetVelocity = 0; st.HasTarget = false; }
        }
    }

    public void Recenter(bool includeZoom = false, double speed = 120.0)
    {
        lock (_lock)
        {
            if (_camCtrl == null) return;
            double sp = Math.Clamp(speed, 20.0, 360.0);
            foreach (var name in AxisOrder)
            {
                if (name == "zoom" && !includeZoom) continue;
                if (_telemetryPoll && name != "zoom") continue;
                var st = _axes[name];
                if (!st.Supported) continue;
                st.TargetVelocity = 0; st.Target = st.Default;
                st.MoveSpeed = name == "zoom" ? sp * 2.0 : sp;
                st.HasTarget = true;
            }
        }
    }

    public bool SelfieFlip()
    {
        lock (_lock)
        {
            if (_camCtrl == null || _telemetryPoll) return false;
            var pan = _axes["pan"];
            if (!pan.Supported) return false;
            double target = Math.Clamp(pan.Current < 90.0 ? 180.0 : 0.0, pan.Min, pan.Max);
            pan.TargetVelocity = 0; pan.Target = target; pan.MoveSpeed = 160.0; pan.HasTarget = true;
            return true;
        }
    }

    private AxisPose BuildPoseUnlocked() => new(
        (int)Math.Round(_axes["pan"].Current),
        (int)Math.Round(_axes["tilt"].Current),
        (int)Math.Round(_axes["roll"].Current),
        (int)Math.Round(_axes["zoom"].Current));

    private void MotionLoop()
    {
        timeBeginPeriod(1);
        try
        {
            var sw = Stopwatch.StartNew();
            double lastSec = sw.Elapsed.TotalSeconds;
            double lastPoseEmitSec = lastSec;
            double lastSendSec = lastSec;
            double lastPollSec = lastSec;
            bool poseDirty = false;
            const double tickSec = 1.0 / 60.0;
            const double sendIntervalSec = 1.0 / 45.0;
            const double poseIntervalSec = 1.0 / 25.0;
            const double pollIntervalSec = 0.12;
            var pending = new List<(int PropId, int Val)>(4);

            while (_running)
            {
                while (_motionQueue.TryDequeue(out var job))
                {
                    try { job(); } catch { }
                }

                double now = sw.Elapsed.TotalSeconds;
                double sleepMs = (lastSec + tickSec - now) * 1000.0;
                if (sleepMs >= 1.5) Thread.Sleep((int)sleepMs);
                else if (sleepMs > 0.0) Thread.SpinWait(200);

                now = sw.Elapsed.TotalSeconds;
                double dt = now - lastSec;
                if (dt < 0.002) continue;
                lastSec = now;
                if (dt > 0.08) dt = 0.016;

                bool allowUsbSend = (now - lastSendSec) >= sendIntervalSec;
                bool wantPoll = false, deviceLost = false;
                AxisPose? emitPose = null;
                pending.Clear();
                IAMCameraControl? camRef;

                lock (_lock)
                {
                    if (_camCtrl == null) continue;
                    camRef = _camCtrl;
                    if (_telemetryPoll && (now - lastPollSec) >= pollIntervalSec) wantPoll = true;

                    foreach (var name in AxisOrder)
                    {
                        var st = _axes[name];
                        if (!st.Supported) continue;
                        if (_telemetryPoll && name != "zoom") continue;

                        bool isZoom = name == "zoom";
                        // Critical damped control: leadSec == decelTau keeps p(t)+tau*v(t) constant -> ZERO recoil on release!
                        double accelTau = isZoom ? 0.05 : 0.075;
                        double decelTau = isZoom ? 0.06 : 0.105;
                        double leadSec = isZoom ? 0.05 : 0.105;

                        double desiredVel = 0.0;
                        bool active = false;

                        if (st.HasTarget)
                        {
                            double diff = st.Target - st.Current;
                            if (Math.Abs(diff) <= 0.25 && Math.Abs(st.CurrentVelocity) < 1.5)
                            {
                                st.Current = st.Target; st.CurrentVelocity = 0.0; st.HasTarget = false; st.PendingFinalSend = true;
                            }
                            else
                            {
                                double maxSpd = Math.Max(10.0, st.MoveSpeed);
                                double kP = isZoom ? 6.0 : 5.2;
                                desiredVel = Math.Sign(diff) * Math.Min(maxSpd, Math.Abs(diff) * kP);
                                active = true;
                            }
                        }
                        else
                        {
                            desiredVel = st.TargetVelocity;
                            if (Math.Abs(desiredVel) > 0.01 || Math.Abs(st.CurrentVelocity) > 0.25) active = true;
                            else if (Math.Abs(st.CurrentVelocity) > 0.0) { st.CurrentVelocity = 0.0; st.PendingFinalSend = true; }
                        }

                        if (active)
                        {
                            double tau = (Math.Abs(desiredVel) >= Math.Abs(st.CurrentVelocity) && Math.Sign(desiredVel) == Math.Sign(st.CurrentVelocity))
                                ? accelTau : decelTau;
                            double alpha = 1.0 - Math.Exp(-dt / tau);
                            st.CurrentVelocity += (desiredVel - st.CurrentVelocity) * alpha;
                            double next = st.Current + st.CurrentVelocity * dt;
                            if (next < st.Min)
                            {
                                next = st.Min;
                                if (st.CurrentVelocity < 0) st.CurrentVelocity = 0;
                                if (st.TargetVelocity < 0) st.TargetVelocity = 0;
                                st.HasTarget = false; st.PendingFinalSend = true;
                            }
                            else if (next > st.Max)
                            {
                                next = st.Max;
                                if (st.CurrentVelocity > 0) st.CurrentVelocity = 0;
                                if (st.TargetVelocity > 0) st.TargetVelocity = 0;
                                st.HasTarget = false; st.PendingFinalSend = true;
                            }
                            st.Current = next;

                            double leadPos = st.HasTarget
                                ? st.Current + st.CurrentVelocity * (leadSec * 0.55)
                                : st.Current + st.CurrentVelocity * leadSec;
                            if (st.HasTarget)
                            {
                                if (st.Target >= st.Current && leadPos > st.Target) leadPos = st.Target;
                                if (st.Target <= st.Current && leadPos < st.Target) leadPos = st.Target;
                            }
                            leadPos = Math.Clamp(leadPos, st.Min, st.Max);
                            int sendVal = (int)Math.Round(leadPos);
                            if (allowUsbSend && sendVal != st.LastSent)
                            {
                                pending.Add((st.PropertyId, sendVal));
                                st.LastSent = sendVal;
                                poseDirty = true;
                            }
                        }
                        else if (st.PendingFinalSend)
                        {
                            st.PendingFinalSend = false;
                            int finalVal = (int)Math.Round(Math.Clamp(st.Current, st.Min, st.Max));
                            if (finalVal != st.LastSent)
                            {
                                pending.Add((st.PropertyId, finalVal));
                                st.LastSent = finalVal;
                                poseDirty = true;
                            }
                        }
                    }

                    if (poseDirty && (now - lastPoseEmitSec) >= poseIntervalSec)
                    {
                        emitPose = BuildPoseUnlocked();
                        lastPoseEmitSec = now;
                        poseDirty = false;
                    }
                }

                // USB SET_CUR strictly outside _lock
                if (pending.Count > 0 && camRef != null)
                {
                    lastSendSec = now;
                    foreach (var (propId, val) in pending)
                    {
                        int hr;
                        try { hr = camRef.Set(propId, val, 2); }
                        catch { deviceLost = true; break; }
                        uint uhr = unchecked((uint)hr);
                        if (uhr is 0x8007048F or 0x8007001F or 0x80070006)
                        {
                            deviceLost = true;
                            break;
                        }
                    }
                }

                if (wantPoll && camRef != null && !deviceLost)
                {
                    lastPollSec = now;
                    int[] polled = new int[3];
                    bool[] ok = new bool[3];
                    for (int i = 0; i < 3; i++)
                    {
                        try { if (camRef.Get(i, out polled[i], out _) == 0) ok[i] = true; }
                        catch { deviceLost = true; break; }
                    }
                    if (!deviceLost)
                    {
                        lock (_lock)
                        {
                            string[] names = { "pan", "tilt", "roll" };
                            bool diff = false;
                            for (int i = 0; i < 3; i++)
                            {
                                if (!ok[i]) continue;
                                var st = _axes[names[i]];
                                if (st.Supported && Math.Abs(st.Current - polled[i]) >= 0.5)
                                {
                                    st.Current = polled[i]; st.LastSent = polled[i]; diff = true;
                                }
                            }
                            if (diff) emitPose = BuildPoseUnlocked();
                        }
                    }
                }

                if (deviceLost)
                {
                    string lostName = string.IsNullOrEmpty(ConnectedVideoName) ? "Camera" : ConnectedVideoName;
                    lock (_lock) DisconnectVideoUnlocked();
                    DeviceLost?.Invoke(lostName);
                }
                else if (emitPose.HasValue)
                {
                    PoseUpdated?.Invoke(emitPose.Value);
                }
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private unsafe void AudioMeterLoop()
    {
        while (_running)
        {
            while (_audioQueue.TryDequeue(out var ajob))
            {
                try { ajob(); } catch { }
            }
            Thread.Sleep(25);
            if (!_meterEnabled) continue;
            float peak = 0f, left = 0f, right = 0f;
            bool muted = false, ok = false, audioLost = false;
            string lostAudioName = "";
            lock (_audioLock)
            {
                if (_captureClient != null && _capChannels > 0)
                {
                    float pktL = 0f, pktR = 0f;
                    bool gotAny = false;
                    try
                    {
                        while (true)
                        {
                            int nhr = _captureClient.GetNextPacketSize(out uint pktFrames);
                            if (unchecked((uint)nhr) is 0x88890004 or 0x88890010)
                            {
                                audioLost = true;
                                lostAudioName = ConnectedAudioName;
                                break;
                            }
                            if (nhr != 0 || pktFrames == 0) break;
                            int ghr = _captureClient.GetBuffer(out IntPtr dataPtr, out uint frames, out uint flags, out _, out _);
                            if (unchecked((uint)ghr) is 0x88890004 or 0x88890010)
                            {
                                audioLost = true;
                                lostAudioName = ConnectedAudioName;
                                break;
                            }
                            if (ghr != 0) break;
                            try
                            {
                                gotAny = true;
                                if ((flags & 2u) == 0 && dataPtr != IntPtr.Zero) // not SILENT
                                {
                                    int ch = _capChannels;
                                    if (_capIsFloat && _capBitsPerSample == 32)
                                    {
                                        float* fp = (float*)dataPtr;
                                        for (uint i = 0; i < frames; i++)
                                        {
                                            float sL = Math.Abs(fp[i * ch]);
                                            float sR = ch >= 2 ? Math.Abs(fp[i * ch + 1]) : sL;
                                            if (sL > pktL) pktL = sL;
                                            if (sR > pktR) pktR = sR;
                                        }
                                    }
                                    else if (!_capIsFloat && _capBitsPerSample == 16)
                                    {
                                        short* sp = (short*)dataPtr;
                                        for (uint i = 0; i < frames; i++)
                                        {
                                            float sL = Math.Abs(sp[i * ch]) / 32768f;
                                            float sR = ch >= 2 ? Math.Abs(sp[i * ch + 1]) / 32768f : sL;
                                            if (sL > pktL) pktL = sL;
                                            if (sR > pktR) pktR = sR;
                                        }
                                    }
                                    else if (!_capIsFloat && _capBitsPerSample == 24)
                                    {
                                        byte* bp = (byte*)dataPtr;
                                        int stride = ch * 3;
                                        for (uint i = 0; i < frames; i++)
                                        {
                                            byte* f = bp + i * stride;
                                            int vL = (f[0] | (f[1] << 8) | (f[2] << 16));
                                            if ((vL & 0x800000) != 0) vL |= unchecked((int)0xFF000000);
                                            float sL = Math.Abs(vL) / 8388608f;
                                            float sR = sL;
                                            if (ch >= 2)
                                            {
                                                int vR = (f[3] | (f[4] << 8) | (f[5] << 16));
                                                if ((vR & 0x800000) != 0) vR |= unchecked((int)0xFF000000);
                                                sR = Math.Abs(vR) / 8388608f;
                                            }
                                            if (sL > pktL) pktL = sL;
                                            if (sR > pktR) pktR = sR;
                                        }
                                    }
                                    else if (!_capIsFloat && _capBitsPerSample == 32)
                                    {
                                        int* ip = (int*)dataPtr;
                                        for (uint i = 0; i < frames; i++)
                                        {
                                            float sL = Math.Abs(ip[i * ch] / 2147483648f);
                                            float sR = ch >= 2 ? Math.Abs(ip[i * ch + 1] / 2147483648f) : sL;
                                            if (sL > pktL) pktL = sL;
                                            if (sR > pktR) pktR = sR;
                                        }
                                    }
                                }
                            }
                            finally { _captureClient.ReleaseBuffer(frames); }
                        }
                    }
                    catch { }

                    if (audioLost)
                    {
                        DisconnectAudioUnlocked();
                    }
                    else
                    {
                        // Fast attack, smooth ballistics release (~30Hz UI cadence)
                        _meterSmoothL = pktL >= _meterSmoothL ? pktL : _meterSmoothL * 0.78f;
                        _meterSmoothR = pktR >= _meterSmoothR ? pktR : _meterSmoothR * 0.78f;
                        if (_meterSmoothL < 0.0005f) _meterSmoothL = 0f;
                        if (_meterSmoothR < 0.0005f) _meterSmoothR = 0f;
                        if (gotAny || _meterSmoothL > 0f || _meterSmoothR > 0f)
                        {
                            left = Math.Clamp(_meterSmoothL, 0f, 1f);
                            right = Math.Clamp(_meterSmoothR, 0f, 1f);
                            peak = Math.Max(left, right);
                            ok = true;
                        }
                    }
                }
                else if (_audioMeter != null)
                {
                    if (_audioMeter.GetMeteringChannelCount(out uint ch) == 0 && ch >= 2)
                    {
                        var vals = new float[Math.Min(ch, 8u)];
                        if (_audioMeter.GetChannelsPeakValues((uint)vals.Length, vals) == 0)
                        {
                            left = vals[0]; right = vals[1]; peak = Math.Max(left, right); ok = true;
                        }
                    }
                    else if (_audioMeter.GetPeakValue(out peak) == 0)
                    {
                        left = peak; right = peak; ok = true;
                    }
                }
                if (_audioVol != null) _audioVol.GetMute(out muted);
            }
            if (audioLost)
            {
                AudioMeterUpdated?.Invoke(new AudioMeterSample(0f, 0f, 0f, true));
                AudioDeviceLost?.Invoke(string.IsNullOrEmpty(lostAudioName) ? "Audio" : lostAudioName);
            }
            else if (ok)
            {
                AudioMeterUpdated?.Invoke(new AudioMeterSample(peak, left, right, muted));
            }
        }
    }

    private static string ReadFriendlyName(IMMDevice dev, ref PROPERTYKEY pk)
    {
        try
        {
            if (dev.OpenPropertyStore(0, out var ps) == 0 && ps != null)
            {
                string name = "";
                if (ps.GetValue(ref pk, out var pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 31 && pv.ptrVal != IntPtr.Zero)
                            name = Marshal.PtrToStringUni(pv.ptrVal) ?? "";
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
                Marshal.ReleaseComObject(ps);
                return name;
            }
        }
        catch { }
        return "";
    }

    private static List<VideoDeviceInfo> EnumVideoDevices(bool includeFormats)
    {
        var list = new List<VideoDeviceInfo>();
        var devEnum = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(Guids.CLSID_SystemDeviceEnum)!)!;
        Guid cat = Guids.CLSID_VideoInputDeviceCategory;
        if (devEnum.CreateClassEnumerator(ref cat, out var enumMon, 0) != 0 || enumMon == null)
        {
            Marshal.ReleaseComObject(devEnum);
            return list;
        }
        var mon = new IMoniker[1];
        while (enumMon.Next(1, mon, IntPtr.Zero) == 0 && mon[0] != null)
        {
            string name = "", path = "";
            try
            {
                Guid bagIid = Guids.IID_IPropertyBag;
                mon[0].BindToStorage(null!, null!, ref bagIid, out var bagObj);
                var bag = (IPropertyBag)bagObj;
                if (bag.Read("FriendlyName", out var nv, IntPtr.Zero) == 0 && nv != null) name = nv.ToString() ?? "";
                if (bag.Read("DevicePath", out var pv, IntPtr.Zero) == 0 && pv != null) path = pv.ToString() ?? "";
                Marshal.ReleaseComObject(bagObj);
            }
            catch { }

            var (prof, isDji) = CameraProfiles.Detect(name, path);
            var info = new VideoDeviceInfo
            {
                Name = name,
                Path = path,
                IsDjiDevice = isDji,
                ProfileId = prof.Id,
                ModelName = prof.DisplayName,
                Priority = prof.Priority,
            };
            if (includeFormats && !string.IsNullOrEmpty(path))
            {
                try
                {
                    Guid fIid = Guids.IID_IBaseFilter;
                    mon[0].BindToObject(null!, null!, ref fIid, out var filterObj);
                    if (filterObj != null)
                    {
                        info.Formats = ReadFormats((IBaseFilter)filterObj);
                        Marshal.ReleaseComObject(filterObj);
                    }
                }
                catch { }
            }
            list.Add(info);
            Marshal.ReleaseComObject(mon[0]);
        }
        Marshal.ReleaseComObject(enumMon);
        Marshal.ReleaseComObject(devEnum);
        return list;
    }

    private static List<AudioDeviceInfo> EnumAudioDevices()
    {
        var list = new List<AudioDeviceInfo>();
        var devEnum = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(Guids.CLSID_MMDeviceEnumerator)!)!;
        if (devEnum.EnumAudioEndpoints(1, 1, out var col) == 0 && col != null)
        {
            col.GetCount(out uint count);
            var pkFriendly = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
            for (uint i = 0; i < count; i++)
            {
                if (col.Item(i, out var dev) != 0 || dev == null) continue;
                dev.GetId(out var id);
                string name = ReadFriendlyName(dev, ref pkFriendly);
                list.Add(new AudioDeviceInfo
                {
                    Id = id ?? "",
                    Name = name,
                    IsDjiAudio = CameraProfiles.IsDjiAudioName(name),
                });
                Marshal.ReleaseComObject(dev);
            }
            Marshal.ReleaseComObject(col);
        }
        Marshal.ReleaseComObject(devEnum);
        return list;
    }

    private static string SubtypeName(Guid g)
    {
        byte[] b = g.ToByteArray();
        if (b[4] == 0x00 && b[5] == 0x00 && b[6] == 0x10 && b[7] == 0x00 && b[8] == 0x80 && b[9] == 0x00 && b[10] == 0x00 && b[11] == 0xaa && b[12] == 0x00 && b[13] == 0x38 && b[14] == 0x9b && b[15] == 0x71)
            return new string(new[] { (char)b[0], (char)b[1], (char)b[2], (char)b[3] });
        return g.ToString();
    }

    private static List<StreamFormatInfo> ReadFormats(IBaseFilter filter)
    {
        var result = new List<StreamFormatInfo>();
        var seen = new HashSet<string>();
        if (filter.EnumPins(out var ep) != 0 || ep == null) return result;
        var pins = new IntPtr[1];
        while (ep.Next(1, pins, out int pf) == 0 && pf > 0)
        {
            object pinObj = Marshal.GetObjectForIUnknown(pins[0]);
            Marshal.Release(pins[0]);
            if (pinObj is IAMStreamConfig sc && sc.GetNumberOfCapabilities(out int count, out int size) == 0 && count > 0 && size >= Marshal.SizeOf<VIDEO_STREAM_CONFIG_CAPS>())
            {
                IntPtr sccPtr = Marshal.AllocCoTaskMem(size);
                for (int i = 0; i < count; i++)
                {
                    if (sc.GetStreamCaps(i, out IntPtr pmt, sccPtr) != 0 || pmt == IntPtr.Zero) continue;
                    var mt = Marshal.PtrToStructure<AMMediaType>(pmt);
                    var scc = Marshal.PtrToStructure<VIDEO_STREAM_CONFIG_CAPS>(sccPtr);
                    int w = 0, h = 0; double fps = 0;
                    if (mt.formattype == Guids.FORMAT_VideoInfo && mt.pbFormat != IntPtr.Zero)
                    {
                        var vih = Marshal.PtrToStructure<VIDEOINFOHEADER>(mt.pbFormat);
                        w = vih.bmiHeader.biWidth; h = Math.Abs(vih.bmiHeader.biHeight);
                        if (vih.AvgTimePerFrame > 0) fps = 10000000.0 / vih.AvgTimePerFrame;
                    }
                    else if (mt.formattype == Guids.FORMAT_VideoInfo2 && mt.pbFormat != IntPtr.Zero)
                    {
                        var vih2 = Marshal.PtrToStructure<VIDEOINFOHEADER2>(mt.pbFormat);
                        w = vih2.bmiHeader.biWidth; h = Math.Abs(vih2.bmiHeader.biHeight);
                        if (vih2.AvgTimePerFrame > 0) fps = 10000000.0 / vih2.AvgTimePerFrame;
                    }
                    string codec = SubtypeName(mt.subtype);
                    double minFps = scc.MaxFrameInterval > 0 ? Math.Round(10000000.0 / scc.MaxFrameInterval) : Math.Round(fps);
                    double maxFps = scc.MinFrameInterval > 0 ? Math.Round(10000000.0 / scc.MinFrameInterval) : Math.Round(fps);
                    if (w > 0 && h > 0 && seen.Add($"{codec}|{w}x{h}|{minFps}-{maxFps}"))
                    {
                        result.Add(new StreamFormatInfo
                        {
                            Codec = codec, Width = w, Height = h,
                            DefaultFps = Math.Round(fps), MinFps = minFps, MaxFps = maxFps,
                        });
                    }
                    if (mt.pUnk != IntPtr.Zero) Marshal.Release(mt.pUnk);
                    if (mt.pbFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(mt.pbFormat);
                    Marshal.FreeCoTaskMem(pmt);
                }
                Marshal.FreeCoTaskMem(sccPtr);
            }
            Marshal.ReleaseComObject(pinObj);
        }
        Marshal.ReleaseComObject(ep);
        return result;
    }

    private static List<string> ReadXuGuids(object filterObj)
    {
        var result = new List<string>();
        try
        {
            if (filterObj is not IKsTopologyInfo topo || filterObj is not IKsControl fksc) return result;
            if (topo.get_NumNodes(out uint numNodes) != 0) return result;
            IntPtr propBuf = Marshal.AllocCoTaskMem(32);
            try
            {
                for (uint n = 0; n < numNodes; n++)
                {
                    if (topo.get_NodeType(n, out var nt) == 0 && nt == Guids.KSNODETYPE_DEV_SPECIFIC)
                    {
                        Marshal.Copy(new byte[32], 0, propBuf, 32);
                        Marshal.WriteInt32(propBuf, 20, unchecked((int)(0x100 | 0x10000000)));
                        Marshal.WriteInt32(propBuf, 24, (int)n);
                        fksc.KsProperty(propBuf, 32, IntPtr.Zero, 0, out uint br);
                        if (br >= 16 && br <= 4096)
                        {
                            IntPtr dataBuf = Marshal.AllocCoTaskMem((int)br);
                            try
                            {
                                if (fksc.KsProperty(propBuf, 32, dataBuf, br, out br) == 0)
                                {
                                    var gb = new byte[16];
                                    for (int off = 0; off + 16 <= br; off += 16)
                                    {
                                        Marshal.Copy(IntPtr.Add(dataBuf, off), gb, 0, 16);
                                        result.Add(new Guid(gb).ToString());
                                    }
                                }
                            }
                            finally { Marshal.FreeCoTaskMem(dataBuf); }
                        }
                    }
                }
            }
            finally { Marshal.FreeCoTaskMem(propBuf); }
        }
        catch { }
        return result;
    }

    public void DisconnectVideo()
    {
        lock (_lock) DisconnectVideoUnlocked();
    }

    private void DisconnectVideoUnlocked()
    {
        if (_filterObj != null)
        {
            try { Marshal.ReleaseComObject(_filterObj); } catch { }
            _filterObj = null;
        }
        _camCtrl = null; _procAmp = null;
        ConnectedVideoName = ""; ConnectedVideoPath = "";
        foreach (var st in _axes.Values)
        {
            st.Supported = false; st.TargetVelocity = 0; st.CurrentVelocity = 0;
            st.HasTarget = false; st.PendingFinalSend = false; st.LastSent = int.MinValue;
        }
    }

    private void DisconnectAudioUnlocked()
    {
        _meterEnabled = false;
        if (_audioClient != null)
        {
            try { _audioClient.Stop(); } catch { }
        }
        if (_captureClient != null) { try { Marshal.ReleaseComObject(_captureClient); } catch { } _captureClient = null; }
        if (_audioClient != null) { try { Marshal.ReleaseComObject(_audioClient); } catch { } _audioClient = null; }
        if (_audioMeter != null) { try { Marshal.ReleaseComObject(_audioMeter); } catch { } _audioMeter = null; }
        if (_audioVol != null) { try { Marshal.ReleaseComObject(_audioVol); } catch { } _audioVol = null; }
        if (_audioDevice != null) { try { Marshal.ReleaseComObject(_audioDevice); } catch { } _audioDevice = null; }
        _capChannels = 0;
        _meterSmoothL = 0f;
        _meterSmoothR = 0f;
        ConnectedAudioName = "";
    }

    public void Dispose()
    {
        _running = false;
        _motionThread?.Join(1000);
        _meterThread?.Join(1000);
        lock (_lock) DisconnectVideoUnlocked();
        lock (_audioLock) DisconnectAudioUnlocked();
    }
}
