using System;
using System.Runtime.InteropServices;

namespace ElectronNative.Services;

/// <summary>
/// Lightweight direct NVAPI (nvapi64.dll) reader for live GPU Core Voltage (mV)
/// and GPU Hotspot Temperature (°C). Zero kernel drivers, zero external dependencies.
/// </summary>
public sealed class NvApiService
{
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface")]
    private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvInitDel();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvEnumGpusDel([Out] IntPtr[] handles, out int count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGetVoltDel(IntPtr handle, ref NvVoltStatus status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGetThermDel(IntPtr handle, ref NvThermalSensors sensors);

    [StructLayout(LayoutKind.Sequential)]
    private struct NvVoltStatus
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public uint[] Unknown;
        public uint ValueUv;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public uint[] Buf;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvThermalSensors
    {
        public uint Version;
        public uint Mask;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 40)]
        public int[] Temps;
    }

    private IntPtr _gpuHandle = IntPtr.Zero;
    private NvGetVoltDel? _getVoltage;
    private NvGetThermDel? _getThermalSensors;
    private bool _ready;

    public bool IsReady => _ready;

    public NvApiService()
    {
        try
        {
            IntPtr initPtr = QueryInterface(0x0150E828);
            IntPtr enumPtr = QueryInterface(0xE5AC921F);
            if (initPtr == IntPtr.Zero || enumPtr == IntPtr.Zero) return;

            var init = Marshal.GetDelegateForFunctionPointer<NvInitDel>(initPtr);
            if (init() != 0) return;

            var enumGpus = Marshal.GetDelegateForFunctionPointer<NvEnumGpusDel>(enumPtr);
            var handles = new IntPtr[64];
            if (enumGpus(handles, out int count) != 0 || count <= 0) return;

            _gpuHandle = handles[0];

            IntPtr vPtr = QueryInterface(0x465F9BCF);
            if (vPtr != IntPtr.Zero)
                _getVoltage = Marshal.GetDelegateForFunctionPointer<NvGetVoltDel>(vPtr);

            IntPtr tPtr = QueryInterface(0x65FE3AAD);
            if (tPtr != IntPtr.Zero)
                _getThermalSensors = Marshal.GetDelegateForFunctionPointer<NvGetThermDel>(tPtr);

            _ready = _gpuHandle != IntPtr.Zero;
        }
        catch
        {
            _ready = false;
        }
    }

    public (double VoltageMv, double HotspotTempC) ReadSensors()
    {
        if (!_ready) return (0, 0);

        double voltageMv = 0;
        double hotspotC = 0;

        if (_getVoltage != null)
        {
            try
            {
                var st = new NvVoltStatus
                {
                    Version = (uint)((1 << 16) | Marshal.SizeOf<NvVoltStatus>()),
                    Unknown = new uint[8],
                    Buf = new uint[8],
                };
                if (_getVoltage(_gpuHandle, ref st) == 0 && st.ValueUv > 100_000 && st.ValueUv < 2_000_000)
                {
                    voltageMv = Math.Round(st.ValueUv / 1000.0, 1);
                }
            }
            catch { }
        }

        if (_getThermalSensors != null)
        {
            try
            {
                var ts = new NvThermalSensors
                {
                    Version = (uint)((2 << 16) | Marshal.SizeOf<NvThermalSensors>()),
                    Mask = 3u, // Core (index 8) + Hotspot (index 9)
                    Temps = new int[40],
                };
                if (_getThermalSensors(_gpuHandle, ref ts) == 0)
                {
                    double hs = ts.Temps[9] / 256.0;
                    if (hs > 15 && hs < 130)
                        hotspotC = Math.Round(hs, 1);
                }
            }
            catch { }
        }

        return (voltageMv, hotspotC);
    }
}
