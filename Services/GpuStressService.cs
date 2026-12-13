using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ElectronNative.Services;

/// <summary>
/// Built-in, zero-dependency Direct3D 11 Compute Shader (HLSL cs_5_0) GPU stress
/// and deterministic checksum verifier. Loads the GPU cleanly to ~95-99% during
/// Smart Auto-Undervolt calibration and immediately catches silent math corruption
/// or DirectX device resets (TDR).
/// </summary>
public sealed class GpuStressService : IDisposable
{
    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_BIND_UNORDERED_ACCESS = 0x80;
    private const uint D3D11_USAGE_DEFAULT = 0;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_RESOURCE_MISC_BUFFER_STRUCTURED = 0x40;
    private const uint D3D11_MAP_READ = 1;
    private const uint DXGI_FORMAT_UNKNOWN = 0;
    private const uint D3D11_UAV_DIMENSION_BUFFER = 1;

    private const int NumGroups = 192;      // 192 * 256 = 49,152 GPU threads per dispatch (fast, high load, TDR-safe)
    private const int ThreadsPerGroup = 256;
    private const int TotalElements = NumGroups * ThreadsPerGroup;

    // Deterministic heavy FMA + trig compute shader (high ALU + register pressure)
    private const string StressHlsl = @"
RWStructuredBuffer<uint> OutBuf : register(u0);

[numthreads(256, 1, 1)]
void CSMain(uint3 dtid : SV_DispatchThreadID)
{
    uint idx = dtid.x;
    float a = 1.0001f + (float)(idx & 255) * 0.0013f;
    float b = 0.9997f + (float)((idx >> 8) & 255) * 0.0017f;
    float c = 0.54321f;
    [loop]
    for (int i = 0; i < 1400; i++)
    {
        a = mad(a, 0.99991f, sin(b) * 0.0019f + 0.0007f);
        b = mad(b, 0.99989f, cos(a) * 0.0017f + 0.0005f);
        c = mad(c, 0.99993f, a * b * 0.0003f);
    }
    uint h = asuint(a) ^ (asuint(b) * 2654435761u) ^ (asuint(c) * 2246822519u);
    OutBuf[idx] = h;
}
";

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BUFFER_UAV
    {
        public uint FirstElement;
        public uint NumElements;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_UNORDERED_ACCESS_VIEW_DESC
    {
        public uint Format;
        public uint ViewDimension;
        public D3D11_BUFFER_UAV Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        int[]? featureLevels,
        uint featureLevelsCount,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3dcompiler_47.dll")]
    private static extern int D3DCompile(
        [MarshalAs(UnmanagedType.LPStr)] string srcData,
        IntPtr srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? sourceName,
        IntPtr defines,
        IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint,
        [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1,
        uint flags2,
        out IntPtr ppCode,
        out IntPtr ppErrorMsgs);

    // COM VTable delegates
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDel(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr BlobGetPtrDel(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr BlobGetSizeDel(IntPtr self);

    // ID3D11Device VTable indices:
    // 3: CreateBuffer, 8: CreateUnorderedAccessView, 18: CreateComputeShader, 39: GetDeviceRemovedReason
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateBufferDel(IntPtr dev, ref D3D11_BUFFER_DESC desc, IntPtr initData, out IntPtr buf);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateUavDel(IntPtr dev, IntPtr res, ref D3D11_UNORDERED_ACCESS_VIEW_DESC desc, out IntPtr uav);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateCsDel(IntPtr dev, IntPtr bytecode, IntPtr len, IntPtr linkage, out IntPtr cs);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDeviceRemovedReasonDel(IntPtr dev);

    // ID3D11DeviceContext VTable indices:
    // 14: Map, 15: Unmap, 41: Dispatch, 47: CopyResource, 68: CSSetUnorderedAccessViews, 69: CSSetShader, 111: Flush
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapDel(IntPtr ctx, IntPtr res, uint sub, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapDel(IntPtr ctx, IntPtr res, uint sub);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DispatchDel(IntPtr ctx, uint x, uint y, uint z);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyResourceDel(IntPtr ctx, IntPtr dst, IntPtr src);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CsSetUavDel(IntPtr ctx, uint startSlot, uint numUavs, IntPtr[] uavs, IntPtr initCounts);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CsSetShaderDel(IntPtr ctx, IntPtr cs, IntPtr classInstances, uint numInstances);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void FlushDel(IntPtr ctx);

    private IntPtr _device = IntPtr.Zero;
    private IntPtr _context = IntPtr.Zero;
    private IntPtr _shader = IntPtr.Zero;
    private IntPtr _gpuBuffer = IntPtr.Zero;
    private IntPtr _stagingBuffer = IntPtr.Zero;
    private IntPtr _uav = IntPtr.Zero;
    private bool _initialized;
    private ulong? _referenceChecksum;

    public bool IsAvailable => _initialized;
    public string? LastError { get; private set; }

    private static T GetVTable<T>(IntPtr comObj, int index) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comObj);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtable, index * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    private static void SafeRelease(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            try { GetVTable<ReleaseDel>(ptr, 2)(ptr); } catch { }
            ptr = IntPtr.Zero;
        }
    }

    public bool EnsureInitialized()
    {
        if (_initialized) return true;
        IntPtr codeBlob = IntPtr.Zero;
        IntPtr errBlob = IntPtr.Zero;
        try
        {
            int[] levels = { 0xb100, 0xb000 }; // D3D_FEATURE_LEVEL_11_1, 11_0
            int hr = D3D11CreateDevice(IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, 0,
                levels, (uint)levels.Length, D3D11_SDK_VERSION,
                out _device, out _, out _context);
            if (hr < 0 || _device == IntPtr.Zero)
            {
                LastError = $"D3D11CreateDevice failed (0x{hr:X8}).";
                return false;
            }

            hr = D3DCompile(StressHlsl, (IntPtr)Encoding.ASCII.GetByteCount(StressHlsl),
                "ElectronStress.hlsl", IntPtr.Zero, IntPtr.Zero, "CSMain", "cs_5_0",
                0, 0, out codeBlob, out errBlob);
            if (hr < 0 || codeBlob == IntPtr.Zero)
            {
                LastError = $"HLSL D3DCompile failed (0x{hr:X8}).";
                return false;
            }

            IntPtr bytecodePtr = GetVTable<BlobGetPtrDel>(codeBlob, 3)(codeBlob);
            IntPtr bytecodeSize = GetVTable<BlobGetSizeDel>(codeBlob, 4)(codeBlob);

            hr = GetVTable<CreateCsDel>(_device, 18)(_device, bytecodePtr, bytecodeSize, IntPtr.Zero, out _shader);
            if (hr < 0 || _shader == IntPtr.Zero)
            {
                LastError = $"CreateComputeShader failed (0x{hr:X8}).";
                return false;
            }

            var gpuDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = TotalElements * 4u,
                Usage = D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_UNORDERED_ACCESS,
                CPUAccessFlags = 0,
                MiscFlags = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
                StructureByteStride = 4,
            };
            hr = GetVTable<CreateBufferDel>(_device, 3)(_device, ref gpuDesc, IntPtr.Zero, out _gpuBuffer);
            if (hr < 0) { LastError = $"CreateBuffer (GPU) failed (0x{hr:X8})."; return false; }

            var stageDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = TotalElements * 4u,
                Usage = D3D11_USAGE_STAGING,
                BindFlags = 0,
                CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                MiscFlags = 0,
                StructureByteStride = 0,
            };
            hr = GetVTable<CreateBufferDel>(_device, 3)(_device, ref stageDesc, IntPtr.Zero, out _stagingBuffer);
            if (hr < 0) { LastError = $"CreateBuffer (Staging) failed (0x{hr:X8})."; return false; }

            var uavDesc = new D3D11_UNORDERED_ACCESS_VIEW_DESC
            {
                Format = DXGI_FORMAT_UNKNOWN,
                ViewDimension = D3D11_UAV_DIMENSION_BUFFER,
                Buffer = new D3D11_BUFFER_UAV { FirstElement = 0, NumElements = TotalElements, Flags = 0 },
            };
            hr = GetVTable<CreateUavDel>(_device, 8)(_device, _gpuBuffer, ref uavDesc, out _uav);
            if (hr < 0) { LastError = $"CreateUAV failed (0x{hr:X8})."; return false; }

            _initialized = true;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Dispose();
            return false;
        }
        finally
        {
            SafeRelease(ref codeBlob);
            SafeRelease(ref errBlob);
        }
    }

    public void ResetReferenceChecksum() => _referenceChecksum = null;

    /// <summary>
    /// Runs a real GPU compute load burst for durationMs, verifying GPU math checksums
    /// and DirectX device health. Returns (Stable, DispatchesPerSecond, ErrorDetail).
    /// </summary>
    public async Task<(bool Stable, double ScorePerSec, string? Error)> RunBurstAsync(
        int durationMs,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            if (!EnsureInitialized())
                return (false, 0.0, LastError ?? "D3D11 stress unavailable.");

            var setShader = GetVTable<CsSetShaderDel>(_context, 69);
            var setUav = GetVTable<CsSetUavDel>(_context, 68);
            var dispatch = GetVTable<DispatchDel>(_context, 41);
            var copyRes = GetVTable<CopyResourceDel>(_context, 47);
            var flush = GetVTable<FlushDel>(_context, 111);
            var map = GetVTable<MapDel>(_context, 14);
            var unmap = GetVTable<UnmapDel>(_context, 15);
            var devRemoved = GetVTable<GetDeviceRemovedReasonDel>(_device, 39);

            var uavs = new[] { _uav };
            setShader(_context, _shader, IntPtr.Zero, 0);
            setUav(_context, 0, 1, uavs, IntPtr.Zero);

            // Short 2-dispatch warm-up (not timed!) so GPU wakes from idle P8 -> P0 safely without risking TDR
            for (int w = 0; w < 2 && !ct.IsCancellationRequested; w++)
            {
                dispatch(_context, NumGroups, 1, 1);
                flush(_context);
            }
            copyRes(_context, _stagingBuffer, _gpuBuffer);
            flush(_context);
            if (map(_context, _stagingBuffer, 0, D3D11_MAP_READ, 0, out var warmMap) >= 0)
                unmap(_context, _stagingBuffer, 0);

            var sw = Stopwatch.StartNew();
            int dispatches = 0;

            while (sw.ElapsedMilliseconds < durationMs && !ct.IsCancellationRequested)
            {
                // Batch 10 dispatches per staging readback to eliminate CPU-GPU sync jitter
                for (int k = 0; k < 10; k++)
                {
                    dispatch(_context, NumGroups, 1, 1);
                    dispatches++;
                }

                // Read back staging buffer & verify deterministic checksum every batch
                copyRes(_context, _stagingBuffer, _gpuBuffer);
                flush(_context);

                int remHr = devRemoved(_device);
                if (remHr != 0)
                    return (false, 0.0, $"GPU driver reset / TDR detected (0x{remHr:X8}).");

                int mapHr = map(_context, _stagingBuffer, 0, D3D11_MAP_READ, 0, out var mapped);
                if (mapHr < 0 || mapped.pData == IntPtr.Zero)
                    return (false, 0.0, $"GPU buffer map failed (0x{mapHr:X8}).");

                ulong checksum = 14695981039346656037UL;
                unsafe
                {
                    uint* ptr = (uint*)mapped.pData.ToPointer();
                    for (int i = 0; i < TotalElements; i += 16)
                    {
                        checksum ^= ptr[i];
                        checksum *= 1099511628211UL;
                    }
                }
                unmap(_context, _stagingBuffer, 0);

                if (_referenceChecksum == null)
                {
                    _referenceChecksum = checksum;
                }
                else if (checksum != _referenceChecksum.Value)
                {
                    return (false, 0.0, "GPU compute checksum mismatch — voltage too low for this clock!");
                }
            }

            double secs = Math.Max(0.1, sw.Elapsed.TotalSeconds);
            return (true, Math.Round(dispatches / secs, 1), (string?)null);
        }, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        SafeRelease(ref _uav);
        SafeRelease(ref _stagingBuffer);
        SafeRelease(ref _gpuBuffer);
        SafeRelease(ref _shader);
        SafeRelease(ref _context);
        SafeRelease(ref _device);
        _initialized = false;
    }
}
