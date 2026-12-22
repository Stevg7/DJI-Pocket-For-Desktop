// PocketBridge.cs - Native Windows DirectShow (UVC IAMCameraControl/IAMStreamConfig)
// and WASAPI Audio Meter/Volume bridge for DJI Osmo Pocket 3.
// Compiled with built-in .NET Framework 4.x csc.exe (C# 5 compatible, zero external deps).
// Protocol: UTF-8 JSON lines over stdin -> stdout.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace PocketBridge
{
    internal static class Guids
    {
        public static readonly Guid CLSID_SystemDeviceEnum = new Guid("62BE5D10-60EB-11d0-BD3B-00A0C911CE86");
        public static readonly Guid CLSID_VideoInputDeviceCategory = new Guid("860BB310-5D01-11d0-BD3B-00A0C911CE86");
        public static readonly Guid CLSID_AudioInputDeviceCategory = new Guid("33D9A762-90C8-11d0-BD43-00A0C911CE86");
        public static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");

        public static readonly Guid IID_IPropertyBag = new Guid("55272A00-42CB-11CE-8135-00AA004BB851");
        public static readonly Guid IID_IBaseFilter = new Guid("56a86895-0ad4-11ce-b03a-0020af0ba770");
        public static readonly Guid IID_IAudioMeterInformation = new Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064");
        public static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");

        public static readonly Guid FORMAT_VideoInfo = new Guid("05589f80-c356-11ce-bf01-00aa0055595a");
        public static readonly Guid FORMAT_VideoInfo2 = new Guid("f72a76a0-eb0a-11d0-ace4-0000c0cc16ba");
        public static readonly Guid KSNODETYPE_DEV_SPECIFIC = new Guid("941C7AC0-C559-11D0-8A2B-00A0C9255AC1");
    }

    #region DirectShow COM Interfaces
    [ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICreateDevEnum
    {
        [PreserveSig] int CreateClassEnumerator(ref Guid pType, out IEnumMoniker ppEnumMoniker, int dwFlags);
    }

    [ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyBag
    {
        [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string pszPropName, out object pVar, IntPtr pErrorLog);
        [PreserveSig] int Write([MarshalAs(UnmanagedType.LPWStr)] string pszPropName, ref object pVar);
    }

    [ComImport, Guid("C6E13370-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAMCameraControl
    {
        [PreserveSig] int GetRange(int Property, out int pMin, out int pMax, out int pSteppingDelta, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int Property, int lValue, int Flags);
        [PreserveSig] int Get(int Property, out int lValue, out int Flags);
    }

    [ComImport, Guid("C6E13360-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAMVideoProcAmp
    {
        [PreserveSig] int GetRange(int Property, out int pMin, out int pMax, out int pSteppingDelta, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int Property, int lValue, int Flags);
        [PreserveSig] int Get(int Property, out int lValue, out int Flags);
    }

    [ComImport, Guid("56a86895-0ad4-11ce-b03a-0020af0ba770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IBaseFilter
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int Stop();
        [PreserveSig] int Pause();
        [PreserveSig] int Run(long tStart);
        [PreserveSig] int GetState(int dwMilliSecsTimeout, out int filtState);
        [PreserveSig] int SetSyncSource(IntPtr pClock);
        [PreserveSig] int GetSyncSource(out IntPtr pClock);
        [PreserveSig] int EnumPins(out IEnumPins ppEnum);
        [PreserveSig] int FindPin([MarshalAs(UnmanagedType.LPWStr)] string Id, out IntPtr ppPin);
        [PreserveSig] int QueryFilterInfo(IntPtr pInfo);
        [PreserveSig] int JoinFilterGraph(IntPtr pGraph, [MarshalAs(UnmanagedType.LPWStr)] string pName);
        [PreserveSig] int QueryVendorInfo([MarshalAs(UnmanagedType.LPWStr)] out string pVendorInfo);
    }

    [ComImport, Guid("56a86892-0ad4-11ce-b03a-0020af0ba770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumPins
    {
        [PreserveSig] int Next(int cPins, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] ppPins, out int pcFetched);
        [PreserveSig] int Skip(int cPins);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumPins ppEnum);
    }

    [ComImport, Guid("C6E13340-30AC-11d0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAMStreamConfig
    {
        [PreserveSig] int SetFormat(IntPtr pmt);
        [PreserveSig] int GetFormat(out IntPtr ppmt);
        [PreserveSig] int GetNumberOfCapabilities(out int piCount, out int piSize);
        [PreserveSig] int GetStreamCaps(int iIndex, out IntPtr ppmt, IntPtr pSCC);
    }

    [ComImport, Guid("720D4AC0-7533-11D0-A5D6-28DB04C10000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IKsTopologyInfo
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
    interface IKsControl
    {
        [PreserveSig] int KsProperty(IntPtr Property, uint PropertyLength, IntPtr PropertyData, uint DataLength, out uint BytesReturned);
        [PreserveSig] int KsMethod(IntPtr Method, uint MethodLength, IntPtr MethodData, uint DataLength, out uint BytesReturned);
        [PreserveSig] int KsEvent(IntPtr Event, uint EventLength, IntPtr EventData, uint DataLength, out uint BytesReturned);
    }

    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] struct VIDEOINFOHEADER { public RECT rcSource, rcTarget; public uint dwBitRate, dwBitErrorRate; public long AvgTimePerFrame; public BITMAPINFOHEADER bmiHeader; }
    [StructLayout(LayoutKind.Sequential)] struct VIDEOINFOHEADER2 { public RECT rcSource, rcTarget; public uint dwBitRate, dwBitErrorRate; public long AvgTimePerFrame; public uint dwInterlaceFlags, dwCopyProtectFlags, dwPictAspectRatioX, dwPictAspectRatioY, dwControlFlags, dwReserved2; public BITMAPINFOHEADER bmiHeader; }
    [StructLayout(LayoutKind.Sequential)] struct AMMediaType { public Guid majortype, subtype; public int bFixedSizeSamples, bTemporalCompression; public uint lSampleSize; public Guid formattype; public IntPtr pUnk; public uint cbFormat; public IntPtr pbFormat; }
    [StructLayout(LayoutKind.Sequential)] struct VIDEO_STREAM_CONFIG_CAPS { public Guid guid; public uint VideoStandard; public SIZE InputSize, MinCroppingSize, MaxCroppingSize; public int CropGranularityX, CropGranularityY, CropAlignX, CropAlignY; public SIZE MinOutputSize, MaxOutputSize; public int OutputGranularityX, OutputGranularityY, StretchTapsX, StretchTapsY, ShrinkTapsX, ShrinkTapsY; public long MinFrameInterval, MaxFrameInterval; public int MinBitsPerSecond, MaxBitsPerSecond; }
    #endregion

    #region WASAPI CoreAudio COM Interfaces
    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Explicit)]
    struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptrVal;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
        [PreserveSig] int GetMeteringChannelCount(out uint pnChannelCount);
        [PreserveSig] int GetChannelsPeakValues(uint u32ChannelCount, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] afPeakValues);
        [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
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
    #endregion

    internal sealed class AxisState
    {
        public string Name;
        public int PropertyId;
        public bool Supported;
        public int Min;
        public int Max;
        public int HwMax;
        public int Step;
        public int Default;
        public int CapsFlags;
        public double Current;           // integrated smooth virtual position
        public double TargetVelocity;    // desired velocity (units/s) from joystick/keys
        public double CurrentVelocity;   // ramped velocity (units/s) with inertia
        public bool HasTarget;
        public double Target;
        public double MoveSpeed;         // max units/s for smooth preset/recenter moves
        public int LastSent;
        public bool PendingFinalSend;
    }

    internal sealed class BridgeService : IDisposable
    {
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);

        private readonly object _lock = new object();
        private readonly object _audioLock = new object();
        private readonly object _outLock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private volatile bool _running = true;
        private Thread _motionThread;
        private Thread _meterThread;

        private object _filterObj;
        private IAMCameraControl _camCtrl;
        private IAMVideoProcAmp _procAmp;
        private string _connectedName = "";
        private string _connectedPath = "";
        private readonly Dictionary<string, AxisState> _axes = new Dictionary<string, AxisState>();

        private IMMDevice _audioDevice;
        private IAudioMeterInformation _audioMeter;
        private IAudioEndpointVolume _audioVol;
        private string _audioDeviceId = "";
        private string _audioDeviceName = "";
        private volatile bool _meterEnabled = false;
        private volatile bool _telemetryPoll = false;

        private static readonly string[] AxisOrder = { "pan", "tilt", "roll", "zoom" };
        private static readonly Dictionary<string, int> AxisPropMap = new Dictionary<string, int>
        {
            { "pan", 0 }, { "tilt", 1 }, { "roll", 2 }, { "zoom", 3 }
        };

        public BridgeService()
        {
            _json.MaxJsonLength = 4 * 1024 * 1024;
            InitAxisMap();
        }

        private void InitAxisMap()
        {
            foreach (var name in AxisOrder)
            {
                _axes[name] = new AxisState
                {
                    Name = name,
                    PropertyId = AxisPropMap[name],
                    Supported = false,
                    Min = 0, Max = 0, Step = 1, Default = 0,
                    Current = 0, TargetVelocity = 0, CurrentVelocity = 0,
                    HasTarget = false, Target = 0, MoveSpeed = 90.0,
                    LastSent = int.MinValue, PendingFinalSend = false
                };
            }
        }

        public void Start()
        {
            _motionThread = new Thread(MotionLoop) { IsBackground = true, Name = "GimbalMotionLoop" };
            _motionThread.SetApartmentState(ApartmentState.MTA);
            _motionThread.Start();

            _meterThread = new Thread(AudioMeterLoop) { IsBackground = true, Name = "AudioMeterLoop" };
            _meterThread.SetApartmentState(ApartmentState.MTA);
            _meterThread.Start();

            Emit(new Dictionary<string, object>
            {
                { "event", "ready" },
                { "version", "1.0.0" },
                { "pid", System.Diagnostics.Process.GetCurrentProcess().Id }
            });
        }

        private void Emit(object payload)
        {
            string line = _json.Serialize(payload);
            lock (_outLock)
            {
                Console.Out.WriteLine(line);
                Console.Out.Flush();
            }
        }

        private static string SubtypeName(Guid g)
        {
            byte[] b = g.ToByteArray();
            if (b[4]==0x00 && b[5]==0x00 && b[6]==0x10 && b[7]==0x00 && b[8]==0x80 && b[9]==0x00 && b[10]==0x00 && b[11]==0xaa && b[12]==0x00 && b[13]==0x38 && b[14]==0x9b && b[15]==0x71)
                return new string(new char[] { (char)b[0], (char)b[1], (char)b[2], (char)b[3] });
            return g.ToString();
        }

        private static List<Dictionary<string, object>> EnumVideoDevices(bool includeFormats)
        {
            var list = new List<Dictionary<string, object>>();
            var devEnum = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(Guids.CLSID_SystemDeviceEnum));
            IEnumMoniker enumMon;
            Guid cat = Guids.CLSID_VideoInputDeviceCategory;
            if (devEnum.CreateClassEnumerator(ref cat, out enumMon, 0) != 0 || enumMon == null)
            {
                Marshal.ReleaseComObject(devEnum);
                return list;
            }
            IMoniker[] mon = new IMoniker[1];
            while (enumMon.Next(1, mon, IntPtr.Zero) == 0 && mon[0] != null)
            {
                string name = "", path = "";
                try
                {
                    object bagObj; Guid bagIid = Guids.IID_IPropertyBag;
                    mon[0].BindToStorage(null, null, ref bagIid, out bagObj);
                    var bag = (IPropertyBag)bagObj;
                    object val;
                    if (bag.Read("FriendlyName", out val, IntPtr.Zero) == 0 && val != null) name = val.ToString();
                    if (bag.Read("DevicePath", out val, IntPtr.Zero) == 0 && val != null) path = val.ToString();
                    Marshal.ReleaseComObject(bagObj);
                }
                catch { }

                bool isPocket3 = path.IndexOf("vid_2ca3&pid_0023", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 name.IndexOf("OsmoPocket3", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isDji = path.IndexOf("vid_2ca3", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             name.IndexOf("Osmo", StringComparison.OrdinalIgnoreCase) >= 0;

                var item = new Dictionary<string, object>
                {
                    { "name", name },
                    { "path", path },
                    { "isPocket3", isPocket3 },
                    { "isDji", isDji },
                    { "isVirtual", name.IndexOf("Virtual Camera", StringComparison.OrdinalIgnoreCase) >= 0 }
                };

                if (includeFormats && !string.IsNullOrEmpty(path))
                {
                    try
                    {
                        try
                        {
                            object filterObj; Guid fIid = Guids.IID_IBaseFilter;
                            mon[0].BindToObject(null, null, ref fIid, out filterObj);
                            if (filterObj != null)
                            {
                                item["formats"] = ReadFormats((IBaseFilter)filterObj);
                                Marshal.ReleaseComObject(filterObj);
                            }
                        }
                        catch { item["formats"] = new List<object>(); }
                    }
                    catch { item["formats"] = new List<object>(); }
                }

                list.Add(item);
                Marshal.ReleaseComObject(mon[0]);
            }
            Marshal.ReleaseComObject(enumMon);
            Marshal.ReleaseComObject(devEnum);
            return list;
        }

        private static List<Dictionary<string, object>> ReadFormats(IBaseFilter filter)
        {
            var result = new List<Dictionary<string, object>>();
            var seen = new HashSet<string>();
            IEnumPins ep;
            if (filter.EnumPins(out ep) != 0 || ep == null) return result;
            IntPtr[] pins = new IntPtr[1];
            int pf;
            while (ep.Next(1, pins, out pf) == 0 && pf > 0)
            {
                object pinObj = Marshal.GetObjectForIUnknown(pins[0]);
                Marshal.Release(pins[0]);
                var sc = pinObj as IAMStreamConfig;
                if (sc != null)
                {
                    int count, size;
                    if (sc.GetNumberOfCapabilities(out count, out size) == 0 && count > 0 && size >= Marshal.SizeOf(typeof(VIDEO_STREAM_CONFIG_CAPS)))
                    {
                        IntPtr sccPtr = Marshal.AllocCoTaskMem(size);
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr pmt;
                            if (sc.GetStreamCaps(i, out pmt, sccPtr) == 0 && pmt != IntPtr.Zero)
                            {
                                var mt = (AMMediaType)Marshal.PtrToStructure(pmt, typeof(AMMediaType));
                                var scc = (VIDEO_STREAM_CONFIG_CAPS)Marshal.PtrToStructure(sccPtr, typeof(VIDEO_STREAM_CONFIG_CAPS));
                                int w = 0, h = 0; double fps = 0;
                                if (mt.formattype == Guids.FORMAT_VideoInfo && mt.pbFormat != IntPtr.Zero)
                                {
                                    var vih = (VIDEOINFOHEADER)Marshal.PtrToStructure(mt.pbFormat, typeof(VIDEOINFOHEADER));
                                    w = vih.bmiHeader.biWidth; h = Math.Abs(vih.bmiHeader.biHeight);
                                    if (vih.AvgTimePerFrame > 0) fps = 10000000.0 / vih.AvgTimePerFrame;
                                }
                                else if (mt.formattype == Guids.FORMAT_VideoInfo2 && mt.pbFormat != IntPtr.Zero)
                                {
                                    var vih2 = (VIDEOINFOHEADER2)Marshal.PtrToStructure(mt.pbFormat, typeof(VIDEOINFOHEADER2));
                                    w = vih2.bmiHeader.biWidth; h = Math.Abs(vih2.bmiHeader.biHeight);
                                    if (vih2.AvgTimePerFrame > 0) fps = 10000000.0 / vih2.AvgTimePerFrame;
                                }
                                string codec = SubtypeName(mt.subtype);
                                double minFps = scc.MaxFrameInterval > 0 ? Math.Round(10000000.0 / scc.MaxFrameInterval) : Math.Round(fps);
                                double maxFps = scc.MinFrameInterval > 0 ? Math.Round(10000000.0 / scc.MinFrameInterval) : Math.Round(fps);
                                if (w > 0 && h > 0)
                                {
                                    string key = codec + "|" + w + "x" + h + "|" + minFps + "-" + maxFps;
                                    if (seen.Add(key))
                                    {
                                        result.Add(new Dictionary<string, object>
                                        {
                                            { "codec", codec },
                                            { "width", w },
                                            { "height", h },
                                            { "defaultFps", Math.Round(fps) },
                                            { "minFps", minFps },
                                            { "maxFps", maxFps },
                                            { "vertical", h > w }
                                        });
                                    }
                                }
                                if (mt.pbFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(mt.pbFormat);
                                Marshal.FreeCoTaskMem(pmt);
                            }
                        }
                        Marshal.FreeCoTaskMem(sccPtr);
                    }
                }
                Marshal.ReleaseComObject(pinObj);
            }
            Marshal.ReleaseComObject(ep);
            return result;
        }

        private static List<Dictionary<string, object>> EnumAudioCaptureDevices()
        {
            var list = new List<Dictionary<string, object>>();
            var devEnum = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(Guids.CLSID_MMDeviceEnumerator));
            IMMDeviceCollection col;
            // eCapture = 1, DEVICE_STATE_ACTIVE = 1
            if (devEnum.EnumAudioEndpoints(1, 1, out col) == 0 && col != null)
            {
                uint count;
                col.GetCount(out count);
                var pkFriendly = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev;
                    if (col.Item(i, out dev) == 0 && dev != null)
                    {
                        string id = "", name = "";
                        dev.GetId(out id);
                        try
                        {
                            IPropertyStore ps;
                            if (dev.OpenPropertyStore(0, out ps) == 0 && ps != null)
                            {
                                PROPVARIANT pv;
                                if (ps.GetValue(ref pkFriendly, out pv) == 0 && pv.vt == 31 && pv.ptrVal != IntPtr.Zero)
                                    name = Marshal.PtrToStringUni(pv.ptrVal);
                                Marshal.ReleaseComObject(ps);
                            }
                        }
                        catch { }
                        list.Add(new Dictionary<string, object>
                        {
                            { "id", id },
                            { "name", name },
                            { "isPocket3", name.IndexOf("OsmoPocket3", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Osmo", StringComparison.OrdinalIgnoreCase) >= 0 }
                        });
                        Marshal.ReleaseComObject(dev);
                    }
                }
                Marshal.ReleaseComObject(col);
            }
            Marshal.ReleaseComObject(devEnum);
            return list;
        }

        private Dictionary<string, object> ConnectVideo(string targetPathOrName)
        {
            lock (_lock)
            {
                DisconnectVideoUnlocked();

                var devEnum = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(Guids.CLSID_SystemDeviceEnum));
                IEnumMoniker enumMon;
                Guid cat = Guids.CLSID_VideoInputDeviceCategory;
                if (devEnum.CreateClassEnumerator(ref cat, out enumMon, 0) != 0 || enumMon == null)
                {
                    Marshal.ReleaseComObject(devEnum);
                    return new Dictionary<string, object> { { "ok", false }, { "error", "未检测到任何视频采集设备" } };
                }

                IMoniker[] mon = new IMoniker[1];
                IMoniker matched = null;
                string matchedName = "", matchedPath = "";
                while (enumMon.Next(1, mon, IntPtr.Zero) == 0 && mon[0] != null)
                {
                    string name = "", path = "";
                    try
                    {
                        object bagObj; Guid bagIid = Guids.IID_IPropertyBag;
                        mon[0].BindToStorage(null, null, ref bagIid, out bagObj);
                        var bag = (IPropertyBag)bagObj;
                        object val;
                        if (bag.Read("FriendlyName", out val, IntPtr.Zero) == 0 && val != null) name = val.ToString();
                        if (bag.Read("DevicePath", out val, IntPtr.Zero) == 0 && val != null) path = val.ToString();
                        Marshal.ReleaseComObject(bagObj);
                    }
                    catch { }

                    bool hit = false;
                    if (!string.IsNullOrEmpty(targetPathOrName))
                    {
                        hit = string.Equals(path, targetPathOrName, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(name, targetPathOrName, StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        hit = path.IndexOf("vid_2ca3&pid_0023", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              name.IndexOf("OsmoPocket3", StringComparison.OrdinalIgnoreCase) >= 0;
                    }

                    if (hit && matched == null)
                    {
                        matched = mon[0];
                        matchedName = name;
                        matchedPath = path;
                    }
                    else
                    {
                        Marshal.ReleaseComObject(mon[0]);
                    }
                }
                Marshal.ReleaseComObject(enumMon);
                Marshal.ReleaseComObject(devEnum);

                if (matched == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "未找到目标摄像头（请确认 Pocket 3 已连接并选择 Webcam 模式）" } };

                object filterObj = null; Guid fIid = Guids.IID_IBaseFilter;
                try
                {
                    matched.BindToObject(null, null, ref fIid, out filterObj);
                }
                catch (Exception ex)
                {
                    Marshal.ReleaseComObject(matched);
                    return new Dictionary<string, object> { { "ok", false }, { "error", "绑定视频设备失败: " + ex.Message } };
                }
                Marshal.ReleaseComObject(matched);
                if (filterObj == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "绑定视频设备失败: 返回空对象" } };

                _filterObj = filterObj;
                _camCtrl = filterObj as IAMCameraControl;
                _procAmp = filterObj as IAMVideoProcAmp;
                _connectedName = matchedName;
                _connectedPath = matchedPath;

                var caps = new Dictionary<string, object>();
                if (_camCtrl != null)
                {
                    foreach (var name in AxisOrder)
                    {
                        var st = _axes[name];
                        int mn, mx, step, def, cf;
                        int r = _camCtrl.GetRange(st.PropertyId, out mn, out mx, out step, out def, out cf);
                        st.Supported = (r == 0);
                        if (r == 0)
                        {
                            st.Min = mn; st.Max = mx; st.HwMax = mx; st.Step = step > 0 ? step : 1; st.Default = def; st.CapsFlags = cf;
                            int cur, fl;
                            if (_camCtrl.Get(st.PropertyId, out cur, out fl) == 0)
                            {
                                st.Current = cur;
                                st.LastSent = cur;
                            }
                            else
                            {
                                st.Current = def;
                                st.LastSent = def;
                            }
                            st.TargetVelocity = 0;
                            st.CurrentVelocity = 0;
                            st.HasTarget = false;
                            st.PendingFinalSend = false;
                        }
                        caps[name] = new Dictionary<string, object>
                        {
                            { "supported", st.Supported },
                            { "min", st.Min },
                            { "max", st.Max },
                            { "step", st.Step },
                            { "default", st.Default },
                            { "capsFlags", st.CapsFlags },
                            { "current", (int)Math.Round(st.Current) }
                        };
                    }
                }

                // Probe extended camera control / procAmp / XU summary for capability diagnostics
                var extraCam = new Dictionary<string, bool>();
                string[] extraNames = { "exposure", "iris", "focus", "scanMode", "privacy", "panRel", "tiltRel", "rollRel", "zoomRel" };
                int[] extraIds = { 4, 5, 6, 7, 8, 9, 10, 11, 12 };
                for (int i = 0; i < extraIds.Length; i++)
                {
                    int mn, mx, step, def, cf;
                    extraCam[extraNames[i]] = (_camCtrl != null && _camCtrl.GetRange(extraIds[i], out mn, out mx, out step, out def, out cf) == 0);
                }

                var procAmpCaps = new Dictionary<string, bool>();
                string[] ampNames = { "brightness", "contrast", "hue", "saturation", "sharpness", "gamma", "colorEnable", "whiteBalance", "backlightComp", "gain" };
                for (int i = 0; i < ampNames.Length; i++)
                {
                    int mn, mx, step, def, cf;
                    procAmpCaps[ampNames[i]] = (_procAmp != null && _procAmp.GetRange(i, out mn, out mx, out step, out def, out cf) == 0);
                }

                var formats = ReadFormats((IBaseFilter)_filterObj);
                var xuGuids = ReadXuGuids(_filterObj);

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "name", _connectedName },
                    { "path", _connectedPath },
                    { "axes", caps },
                    { "extraCameraControl", extraCam },
                    { "videoProcAmpAvailable", _procAmp != null },
                    { "videoProcAmp", procAmpCaps },
                    { "extensionUnits", xuGuids },
                    { "formats", formats }
                };
            }
        }

        private static List<string> ReadXuGuids(object filterObj)
        {
            var result = new List<string>();
            try
            {
                var topo = filterObj as IKsTopologyInfo;
                var fksc = filterObj as IKsControl;
                if (topo == null || fksc == null) return result;
                uint numNodes;
                if (topo.get_NumNodes(out numNodes) != 0) return result;
                IntPtr propBuf = Marshal.AllocCoTaskMem(32);
                for (uint n = 0; n < numNodes; n++)
                {
                    Guid nt;
                    if (topo.get_NodeType(n, out nt) == 0 && nt == Guids.KSNODETYPE_DEV_SPECIFIC)
                    {
                        Marshal.Copy(new byte[32], 0, propBuf, 32);
                        Marshal.WriteInt32(propBuf, 20, unchecked((int)(0x100 | 0x10000000)));
                        Marshal.WriteInt32(propBuf, 24, (int)n);
                        uint br = 0;
                        fksc.KsProperty(propBuf, 32, IntPtr.Zero, 0, out br);
                        if (br >= 16 && br <= 4096)
                        {
                            IntPtr dataBuf = Marshal.AllocCoTaskMem((int)br);
                            if (fksc.KsProperty(propBuf, 32, dataBuf, br, out br) == 0)
                            {
                                byte[] gb = new byte[16];
                                for (int off = 0; off + 16 <= br; off += 16)
                                {
                                    Marshal.Copy(IntPtr.Add(dataBuf, off), gb, 0, 16);
                                    result.Add(new Guid(gb).ToString());
                                }
                            }
                            Marshal.FreeCoTaskMem(dataBuf);
                        }
                    }
                }
                Marshal.FreeCoTaskMem(propBuf);
            }
            catch { }
            return result;
        }

        private void DisconnectVideoUnlocked()
        {
            if (_filterObj != null)
            {
                try { Marshal.ReleaseComObject(_filterObj); } catch { }
                _filterObj = null;
            }
            _camCtrl = null;
            _procAmp = null;
            _connectedName = "";
            _connectedPath = "";
            foreach (var st in _axes.Values)
            {
                st.Supported = false;
                st.TargetVelocity = 0;
                st.CurrentVelocity = 0;
                st.HasTarget = false;
                st.PendingFinalSend = false;
                st.LastSent = int.MinValue;
            }
        }

        private Dictionary<string, object> ConnectAudio(string deviceIdOrName)
        {
            lock (_audioLock)
            {
                DisconnectAudioUnlocked();
                var devEnum = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(Guids.CLSID_MMDeviceEnumerator));
                IMMDeviceCollection col;
                if (devEnum.EnumAudioEndpoints(1, 1, out col) != 0 || col == null)
                {
                    Marshal.ReleaseComObject(devEnum);
                    return new Dictionary<string, object> { { "ok", false }, { "error", "无法枚举音频输入设备" } };
                }

                uint count; col.GetCount(out count);
                var pkFriendly = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
                IMMDevice chosen = null;
                string chosenId = "", chosenName = "";

                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev;
                    if (col.Item(i, out dev) == 0 && dev != null)
                    {
                        string id = "", name = "";
                        dev.GetId(out id);
                        try
                        {
                            IPropertyStore ps;
                            if (dev.OpenPropertyStore(0, out ps) == 0 && ps != null)
                            {
                                PROPVARIANT pv;
                                if (ps.GetValue(ref pkFriendly, out pv) == 0 && pv.vt == 31 && pv.ptrVal != IntPtr.Zero)
                                    name = Marshal.PtrToStringUni(pv.ptrVal);
                                Marshal.ReleaseComObject(ps);
                            }
                        }
                        catch { }

                        bool hit = false;
                        if (!string.IsNullOrEmpty(deviceIdOrName))
                            hit = string.Equals(id, deviceIdOrName, StringComparison.OrdinalIgnoreCase) ||
                                  name.IndexOf(deviceIdOrName, StringComparison.OrdinalIgnoreCase) >= 0;
                        else
                            hit = name.IndexOf("OsmoPocket3", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (hit && chosen == null)
                        {
                            chosen = dev; chosenId = id; chosenName = name;
                        }
                        else Marshal.ReleaseComObject(dev);
                    }
                }
                Marshal.ReleaseComObject(col);
                Marshal.ReleaseComObject(devEnum);

                if (chosen == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "未找到目标麦克风" } };

                _audioDevice = chosen;
                _audioDeviceId = chosenId;
                _audioDeviceName = chosenName;

                object meterObj; Guid meterIid = Guids.IID_IAudioMeterInformation;
                if (chosen.Activate(ref meterIid, 23, IntPtr.Zero, out meterObj) == 0)
                    _audioMeter = meterObj as IAudioMeterInformation;

                object volObj; Guid volIid = Guids.IID_IAudioEndpointVolume;
                if (chosen.Activate(ref volIid, 23, IntPtr.Zero, out volObj) == 0)
                    _audioVol = volObj as IAudioEndpointVolume;

                float level = 1.0f; bool muted = false;
                if (_audioVol != null)
                {
                    _audioVol.GetMasterVolumeLevelScalar(out level);
                    _audioVol.GetMute(out muted);
                }
                _meterEnabled = true;

                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "id", _audioDeviceId },
                    { "name", _audioDeviceName },
                    { "volume", Math.Round(level, 3) },
                    { "muted", muted }
                };
            }
        }

        private void DisconnectAudioUnlocked()
        {
            _meterEnabled = false;
            if (_audioMeter != null) { try { Marshal.ReleaseComObject(_audioMeter); } catch { } _audioMeter = null; }
            if (_audioVol != null) { try { Marshal.ReleaseComObject(_audioVol); } catch { } _audioVol = null; }
            if (_audioDevice != null) { try { Marshal.ReleaseComObject(_audioDevice); } catch { } _audioDevice = null; }
            _audioDeviceId = "";
            _audioDeviceName = "";
        }

        private void MotionLoop()
        {
            timeBeginPeriod(1);
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                double lastSec = sw.Elapsed.TotalSeconds;
                double lastPoseEmitSec = lastSec;
                double lastSendSec = lastSec;
                double lastPollSec = lastSec;
                bool poseDirty = false;
                const double tickSec = 1.0 / 60.0;        // 60Hz integration loop with 1ms Windows timer precision
                const double sendIntervalSec = 1.0 / 45.0; // ~45Hz evenly paced USB target updates
                const double poseIntervalSec = 1.0 / 25.0; // 25Hz UI telemetry updates (no Qt spam)
                const double pollIntervalSec = 0.12;       // ~8Hz read-only angle sync in camera ActiveTrack co-op mode

                var pendingCommands = new List<KeyValuePair<int, int>>(4);

                while (_running)
                {
                    double now = sw.Elapsed.TotalSeconds;
                    double sleepMs = (lastSec + tickSec - now) * 1000.0;
                    if (sleepMs >= 1.5)
                        Thread.Sleep((int)sleepMs);
                    else if (sleepMs > 0.0)
                        Thread.SpinWait(200);

                    now = sw.Elapsed.TotalSeconds;
                    double dt = now - lastSec;
                    if (dt < 0.002) continue;
                    lastSec = now;
                    if (dt > 0.08) dt = 0.016;

                    bool allowUsbSend = (now - lastSendSec) >= sendIntervalSec;
                    bool wantPoll = false;
                    bool deviceLost = false;
                    Dictionary<string, int> snapshot = null;
                    pendingCommands.Clear();
                    IAMCameraControl camRef = null;

                    lock (_lock)
                    {
                        if (_camCtrl == null) continue;
                        camRef = _camCtrl;
                        if (_telemetryPoll && (now - lastPollSec) >= pollIntervalSec)
                            wantPoll = true;

                        foreach (var name in AxisOrder)
                        {
                            var st = _axes[name];
                            if (!st.Supported) continue;
                            if (_telemetryPoll && name != "zoom") continue;

                            bool isZoom = (name == "zoom");
                            // Critical control-theory property: setting lookahead leadSec == decelTau
                            // ensures p(t) + lead*v(t) stays constant during exponential deceleration,
                            // giving buttery-smooth coasts with ZERO reverse recoil on joystick release!
                            double accelTau = isZoom ? 0.05 : 0.075;
                            double decelTau = isZoom ? 0.06 : 0.105;
                            double leadSec  = isZoom ? 0.05 : 0.105;

                            double desiredVel = 0.0;
                            bool active = false;

                            if (st.HasTarget)
                            {
                                double diff = st.Target - st.Current;
                                double absDiff = Math.Abs(diff);
                                if (absDiff <= 0.25 && Math.Abs(st.CurrentVelocity) < 1.5)
                                {
                                    st.Current = st.Target;
                                    st.CurrentVelocity = 0.0;
                                    st.HasTarget = false;
                                    st.PendingFinalSend = true;
                                }
                                else
                                {
                                    // Smooth ease-in / ease-out velocity toward target
                                    double maxSpd = Math.Max(10.0, st.MoveSpeed);
                                    double kP = isZoom ? 6.0 : 5.2;
                                    desiredVel = Math.Sign(diff) * Math.Min(maxSpd, Math.Max(0.0, absDiff * kP));
                                    active = true;
                                }
                            }
                            else
                            {
                                desiredVel = st.TargetVelocity;
                                if (Math.Abs(desiredVel) > 0.01 || Math.Abs(st.CurrentVelocity) > 0.25)
                                {
                                    active = true;
                                }
                                else if (Math.Abs(st.CurrentVelocity) > 0.0)
                                {
                                    st.CurrentVelocity = 0.0;
                                    st.PendingFinalSend = true;
                                }
                            }

                            if (active)
                            {
                                double tau = (Math.Abs(desiredVel) >= Math.Abs(st.CurrentVelocity) &&
                                              Math.Sign(desiredVel) == Math.Sign(st.CurrentVelocity))
                                             ? accelTau : decelTau;
                                double alpha = 1.0 - Math.Exp(-dt / tau);
                                st.CurrentVelocity += (desiredVel - st.CurrentVelocity) * alpha;

                                double next = st.Current + st.CurrentVelocity * dt;
                                if (next < st.Min)
                                {
                                    next = st.Min;
                                    if (st.CurrentVelocity < 0) st.CurrentVelocity = 0;
                                    if (st.TargetVelocity < 0) st.TargetVelocity = 0;
                                    st.HasTarget = false;
                                    st.PendingFinalSend = true;
                                }
                                else if (next > st.Max)
                                {
                                    next = st.Max;
                                    if (st.CurrentVelocity > 0) st.CurrentVelocity = 0;
                                    if (st.TargetVelocity > 0) st.TargetVelocity = 0;
                                    st.HasTarget = false;
                                    st.PendingFinalSend = true;
                                }
                                st.Current = next;

                                // Predictive continuous target smooths out Pocket 3's ~80-100ms internal servo poll
                                double leadPos = st.HasTarget
                                    ? st.Current + st.CurrentVelocity * (leadSec * 0.55)
                                    : st.Current + st.CurrentVelocity * leadSec;
                                // Never overshoot preset target
                                if (st.HasTarget)
                                {
                                    if (st.Target >= st.Current && leadPos > st.Target) leadPos = st.Target;
                                    if (st.Target <= st.Current && leadPos < st.Target) leadPos = st.Target;
                                }
                                if (leadPos < st.Min) leadPos = st.Min;
                                if (leadPos > st.Max) leadPos = st.Max;

                                int sendVal = (int)Math.Round(leadPos);
                                if (allowUsbSend && sendVal != st.LastSent)
                                {
                                    pendingCommands.Add(new KeyValuePair<int, int>(st.PropertyId, sendVal));
                                    st.LastSent = sendVal;
                                    poseDirty = true;
                                }
                            }
                            else if (st.PendingFinalSend)
                            {
                                st.PendingFinalSend = false;
                                int finalVal = (int)Math.Round(Math.Max(st.Min, Math.Min(st.Max, st.Current)));
                                if (finalVal != st.LastSent)
                                {
                                    pendingCommands.Add(new KeyValuePair<int, int>(st.PropertyId, finalVal));
                                    st.LastSent = finalVal;
                                    poseDirty = true;
                                }
                            }
                        }

                        if (poseDirty && (now - lastPoseEmitSec) >= poseIntervalSec)
                        {
                            snapshot = BuildStateUnlocked();
                            lastPoseEmitSec = now;
                            poseDirty = false;
                        }
                    }

                    // Perform synchronous USB SET_CUR transfers OUTSIDE _lock so stdin velocity updates never stall!
                    if (pendingCommands.Count > 0 && camRef != null)
                    {
                        lastSendSec = now;
                        foreach (var cmd in pendingCommands)
                        {
                            int hr = 0;
                            try
                            {
                                hr = camRef.Set(cmd.Key, cmd.Value, 2); // CameraControl_Flags_Manual = 2
                            }
                            catch
                            {
                                deviceLost = true;
                                break;
                            }
                            if (unchecked((uint)hr) == 0x8007048F || unchecked((uint)hr) == 0x8007001F || unchecked((uint)hr) == 0x80070006)
                            {
                                deviceLost = true;
                                break;
                            }
                        }
                    }

                    // Read-only hardware angle polling during on-camera ActiveTrack co-op mode
                    if (wantPoll && camRef != null && !deviceLost)
                    {
                        lastPollSec = now;
                        int[] polled = new int[3];
                        bool[] polledOk = new bool[3];
                        int[] pollIds = { 0, 1, 2 }; // pan, tilt, roll
                        for (int i = 0; i < 3; i++)
                        {
                            int cur, fl;
                            try
                            {
                                if (camRef.Get(pollIds[i], out cur, out fl) == 0)
                                {
                                    polled[i] = cur;
                                    polledOk[i] = true;
                                }
                            }
                            catch { deviceLost = true; break; }
                        }
                        if (!deviceLost)
                        {
                            lock (_lock)
                            {
                                string[] pollNames = { "pan", "tilt", "roll" };
                                bool anyDiff = false;
                                for (int i = 0; i < 3; i++)
                                {
                                    if (!polledOk[i]) continue;
                                    var st = _axes[pollNames[i]];
                                    if (!st.Supported) continue;
                                    if (Math.Abs(st.Current - polled[i]) >= 0.5)
                                    {
                                        st.Current = polled[i];
                                        st.LastSent = polled[i];
                                        anyDiff = true;
                                    }
                                }
                                if (anyDiff) snapshot = BuildStateUnlocked();
                            }
                        }
                    }

                    if (deviceLost)
                    {
                        lock (_lock) { DisconnectVideoUnlocked(); }
                        Emit(new Dictionary<string, object> { { "event", "device_lost" }, { "reason", "Pocket 3 连接已断开" } });
                    }
                    else if (snapshot != null)
                    {
                        Emit(new Dictionary<string, object> { { "event", "pose" }, { "axes", snapshot } });
                    }
                }
            }
            finally
            {
                timeEndPeriod(1);
            }
        }

        private void AudioMeterLoop()
        {
            while (_running)
            {
                Thread.Sleep(33); // ~30Hz peak meter
                if (!_meterEnabled) continue;
                float peak = 0f, left = 0f, right = 0f;
                bool muted = false;
                bool ok = false;
                lock (_audioLock)
                {
                    if (_audioMeter != null)
                    {
                        uint ch = 0;
                        if (_audioMeter.GetMeteringChannelCount(out ch) == 0 && ch >= 2)
                        {
                            float[] vals = new float[Math.Min(ch, 8u)];
                            if (_audioMeter.GetChannelsPeakValues((uint)vals.Length, vals) == 0)
                            {
                                left = vals[0];
                                right = vals[1];
                                peak = Math.Max(left, right);
                                ok = true;
                            }
                        }
                        else if (_audioMeter.GetPeakValue(out peak) == 0)
                        {
                            left = peak; right = peak; ok = true;
                        }
                        if (_audioVol != null) _audioVol.GetMute(out muted);
                    }
                }
                if (ok)
                {
                    Emit(new Dictionary<string, object>
                    {
                        { "event", "audio_meter" },
                        { "peak", Math.Round(peak, 4) },
                        { "left", Math.Round(left, 4) },
                        { "right", Math.Round(right, 4) },
                        { "muted", muted }
                    });
                }
            }
        }

        private Dictionary<string, int> BuildStateUnlocked()
        {
            var d = new Dictionary<string, int>();
            foreach (var name in AxisOrder)
                d[name] = (int)Math.Round(_axes[name].Current);
            return d;
        }

        private static double GetDouble(Dictionary<string, object> dict, string key, double defVal)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return defVal;
            return Convert.ToDouble(dict[key], CultureInfo.InvariantCulture);
        }

        private static string GetString(Dictionary<string, object> dict, string key, string defVal)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return defVal;
            return dict[key].ToString();
        }

        private static bool GetBool(Dictionary<string, object> dict, string key, bool defVal)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return defVal;
            return Convert.ToBoolean(dict[key], CultureInfo.InvariantCulture);
        }

        public void HandleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            object id = null;
            try
            {
                var req = _json.Deserialize<Dictionary<string, object>>(line);
                if (req == null) return;
                if (req.ContainsKey("id")) id = req["id"];
                string cmd = GetString(req, "cmd", "");

                Dictionary<string, object> res;
                switch (cmd)
                {
                    case "ping":
                        res = new Dictionary<string, object> { { "ok", true }, { "pong", true } };
                        break;

                    case "list_devices":
                        bool withFmt = GetBool(req, "formats", true);
                        res = new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "video", EnumVideoDevices(withFmt) },
                            { "audio", EnumAudioCaptureDevices() }
                        };
                        break;

                    case "connect":
                        res = ConnectVideo(GetString(req, "device", ""));
                        break;

                    case "disconnect":
                        lock (_lock) { DisconnectVideoUnlocked(); }
                        res = new Dictionary<string, object> { { "ok", true } };
                        break;

                    case "connect_audio":
                        res = ConnectAudio(GetString(req, "device", ""));
                        break;

                    case "disconnect_audio":
                        lock (_audioLock) { DisconnectAudioUnlocked(); }
                        res = new Dictionary<string, object> { { "ok", true } };
                        break;

                    case "set_audio_volume":
                        lock (_audioLock)
                        {
                            if (_audioVol == null) { res = new Dictionary<string, object> { { "ok", false }, { "error", "音频设备未连接" } }; break; }
                            float v = (float)Math.Max(0.0, Math.Min(1.0, GetDouble(req, "volume", 1.0)));
                            int hr = _audioVol.SetMasterVolumeLevelScalar(v, IntPtr.Zero);
                            res = new Dictionary<string, object> { { "ok", hr == 0 }, { "volume", Math.Round(v, 3) } };
                        }
                        break;

                    case "set_audio_mute":
                        lock (_audioLock)
                        {
                            if (_audioVol == null) { res = new Dictionary<string, object> { { "ok", false }, { "error", "音频设备未连接" } }; break; }
                            bool m = GetBool(req, "muted", false);
                            int hr = _audioVol.SetMute(m, IntPtr.Zero);
                            res = new Dictionary<string, object> { { "ok", hr == 0 }, { "muted", m } };
                        }
                        break;

                    case "get":
                        lock (_lock)
                        {
                            if (_camCtrl == null) { res = new Dictionary<string, object> { { "ok", false }, { "error", "未连接设备" } }; break; }
                            var vals = new Dictionary<string, int>();
                            foreach (var name in AxisOrder)
                            {
                                var st = _axes[name];
                                if (st.Supported)
                                {
                                    int cur, fl;
                                    if (_camCtrl.Get(st.PropertyId, out cur, out fl) == 0)
                                    {
                                        st.Current = cur;
                                        st.LastSent = cur;
                                    }
                                    vals[name] = (int)Math.Round(st.Current);
                                }
                            }
                            res = new Dictionary<string, object> { { "ok", true }, { "axes", vals } };
                        }
                        break;

                    case "set":
                        lock (_lock)
                        {
                            if (_camCtrl == null) { res = new Dictionary<string, object> { { "ok", false }, { "error", "未连接设备" } }; break; }
                            var errors = new List<string>();
                            foreach (var name in AxisOrder)
                            {
                                if (!req.ContainsKey(name) || req[name] == null) continue;
                                var st = _axes[name];
                                if (!st.Supported) continue;
                                if (_telemetryPoll && name != "zoom") continue;
                                double v = Math.Max(st.Min, Math.Min(st.Max, GetDouble(req, name, st.Current)));
                                st.TargetVelocity = 0;
                                st.CurrentVelocity = 0;
                                st.HasTarget = false;
                                st.PendingFinalSend = false;
                                int iv = (int)Math.Round(v);
                                int hr = _camCtrl.Set(st.PropertyId, iv, 2);
                                if (hr == 0)
                                {
                                    st.Current = iv;
                                    st.LastSent = iv;
                                }
                                else
                                {
                                    errors.Add(string.Format("{0}:0x{1:X8}", name, hr));
                                }
                            }
                            res = new Dictionary<string, object>
                            {
                                { "ok", errors.Count == 0 },
                                { "axes", BuildStateUnlocked() },
                                { "errors", errors }
                            };
                        }
                        break;

                    case "move_to":
                        lock (_lock)
                        {
                            if (_camCtrl == null) { res = new Dictionary<string, object> { { "ok", false }, { "error", "未连接设备" } }; break; }
                            double speed = Math.Max(10.0, Math.Min(360.0, GetDouble(req, "speed", 95.0)));
                            foreach (var name in AxisOrder)
                            {
                                if (!req.ContainsKey(name) || req[name] == null) continue;
                                var st = _axes[name];
                                if (!st.Supported) continue;
                                if (_telemetryPoll && name != "zoom") continue;
                                st.TargetVelocity = 0;
                                st.Target = Math.Max(st.Min, Math.Min(st.Max, GetDouble(req, name, st.Current)));
                                st.MoveSpeed = (name == "zoom") ? speed * 1.8 : speed;
                                st.HasTarget = true;
                            }
                            res = new Dictionary<string, object> { { "ok", true } };
                        }
                        break;

                    case "velocity":
                        lock (_lock)
                        {
                            if (_camCtrl == null) { res = new Dictionary<string, object> { { "ok", false }, { "error", "未连接设备" } }; break; }
                            foreach (var name in AxisOrder)
                            {
                                if (!req.ContainsKey(name) || req[name] == null) continue;
                                var st = _axes[name];
                                if (!st.Supported) continue;
                                if (_telemetryPoll && name != "zoom") continue;
                                double tv = GetDouble(req, name, 0.0);
                                st.TargetVelocity = tv;
                                if (Math.Abs(tv) > 0.001) st.HasTarget = false;
                            }
                            res = new Dictionary<string, object> { { "ok", true } };
                        }
                        // Fire-and-forget velocity updates skip stdout echo when no id is sent
                        if (id == null) return;
                        break;

                    case "set_poll":
                        lock (_lock)
                        {
                            bool en = GetBool(req, "enabled", false);
                            _telemetryPoll = en;
                            var vals = new Dictionary<string, int>();
                            foreach (var name in AxisOrder)
                            {
                                var st = _axes[name];
                                if (!st.Supported) continue;
                                if (name != "zoom")
                                {
                                    st.TargetVelocity = 0;
                                    st.CurrentVelocity = 0;
                                    st.HasTarget = false;
                                    st.PendingFinalSend = false;
                                }
                                // Sync real hardware angle on both enter & exit so resuming PC control never snaps back!
                                if (_camCtrl != null)
                                {
                                    int cur, fl;
                                    if (_camCtrl.Get(st.PropertyId, out cur, out fl) == 0)
                                    {
                                        st.Current = cur;
                                        st.LastSent = cur;
                                    }
                                }
                                vals[name] = (int)Math.Round(st.Current);
                            }
                            res = new Dictionary<string, object>
                            {
                                { "ok", true },
                                { "enabled", _telemetryPoll },
                                { "axes", vals }
                            };
                        }
                        break;

                    case "set_zoom_max":
                        lock (_lock)
                        {
                            var z = _axes["zoom"];
                            if (!z.Supported) { res = new Dictionary<string, object> { { "ok", false }, { "error", "Zoom 不支持" } }; break; }
                            int hwMax = z.HwMax > 0 ? z.HwMax : z.Max;
                            int requested = (int)Math.Round(GetDouble(req, "max", hwMax));
                            z.Max = Math.Max(z.Min, Math.Min(hwMax, requested));
                            if (z.Target > z.Max) z.Target = z.Max;
                            if (z.Current > z.Max)
                            {
                                z.Current = z.Max;
                                z.TargetVelocity = 0;
                                z.CurrentVelocity = 0;
                                z.HasTarget = false;
                                if (_camCtrl != null)
                                {
                                    if (_camCtrl.Set(z.PropertyId, z.Max, 2) == 0) z.LastSent = z.Max;
                                }
                            }
                            res = new Dictionary<string, object>
                            {
                                { "ok", true },
                                { "min", z.Min },
                                { "max", z.Max },
                                { "current", (int)Math.Round(z.Current) },
                                { "axes", BuildStateUnlocked() }
                            };
                        }
                        break;

                    case "stop":
                        lock (_lock)
                        {
                            foreach (var st in _axes.Values)
                            {
                                st.TargetVelocity = 0;
                                st.HasTarget = false;
                            }
                            res = new Dictionary<string, object> { { "ok", true }, { "axes", BuildStateUnlocked() } };
                        }
                        break;

                    case "recenter":
                        lock (_lock)
                        {
                            if (_camCtrl == null) { res = new Dictionary<string, object> { { "ok", false }, { "error", "未连接设备" } }; break; }
                            bool includeZoom = GetBool(req, "zoom", false);
                            double speed = Math.Max(20.0, Math.Min(360.0, GetDouble(req, "speed", 120.0)));
                            foreach (var name in AxisOrder)
                            {
                                if (name == "zoom" && !includeZoom) continue;
                                if (_telemetryPoll && name != "zoom") continue;
                                var st = _axes[name];
                                if (!st.Supported) continue;
                                st.TargetVelocity = 0;
                                st.Target = st.Default;
                                st.MoveSpeed = (name == "zoom") ? speed * 2.0 : speed;
                                st.HasTarget = true;
                            }
                            res = new Dictionary<string, object> { { "ok", true } };
                        }
                        break;

                    case "selfie_flip":
                        lock (_lock)
                        {
                            if (_camCtrl == null) { res = new Dictionary<string, object> { { "ok", false }, { "error", "未连接设备" } }; break; }
                            if (_telemetryPoll) { res = new Dictionary<string, object> { { "ok", false }, { "error", "机内跟随协同模式已锁定云台控制" } }; break; }
                            var pan = _axes["pan"];
                            if (pan.Supported)
                            {
                                double target = (pan.Current < 90.0) ? 180.0 : 0.0;
                                target = Math.Max(pan.Min, Math.Min(pan.Max, target));
                                pan.TargetVelocity = 0;
                                pan.Target = target;
                                pan.MoveSpeed = 160.0;
                                pan.HasTarget = true;
                                res = new Dictionary<string, object> { { "ok", true }, { "targetPan", target } };
                            }
                            else
                            {
                                res = new Dictionary<string, object> { { "ok", false }, { "error", "Pan 轴不支持" } };
                            }
                        }
                        break;

                    case "quit":
                        _running = false;
                        res = new Dictionary<string, object> { { "ok", true } };
                        break;

                    default:
                        res = new Dictionary<string, object> { { "ok", false }, { "error", "未知命令: " + cmd } };
                        break;
                }

                if (id != null) res["id"] = id;
                Emit(res);
            }
            catch (Exception ex)
            {
                var err = new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", ex.Message }
                };
                if (id != null) err["id"] = id;
                Emit(err);
            }
        }

        public void Dispose()
        {
            _running = false;
            lock (_lock) { DisconnectVideoUnlocked(); }
            lock (_audioLock) { DisconnectAudioUnlocked(); }
        }
    }

    internal static class Program
    {
        [MTAThread]
        static void Main(string[] args)
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            using (var svc = new BridgeService())
            {
                svc.Start();
                string line;
                while ((line = Console.In.ReadLine()) != null)
                {
                    svc.HandleLine(line);
                    if (line.IndexOf("\"quit\"", StringComparison.OrdinalIgnoreCase) >= 0)
                        break;
                }
            }
        }
    }
}
