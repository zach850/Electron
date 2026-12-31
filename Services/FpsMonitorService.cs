using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ElectronNative.Services;

/// <summary>
/// 100% In-House Next-Gen Native Windows Kernel ETW FPS, 1% / 0.1% Low, Frametime, HW Flip &amp; Stutter Engine.
/// - Kernel-Side Event-ID Filtering (ENABLE_TRACE_PARAMETERS_VERSION_2 + EVENT_FILTER_TYPE_EVENT_ID)
///   so Windows drops non-present events INSIDE the kernel before touching our ring buffers.
/// - Lock-Free Single-Producer / Single-Consumer 1024-frame circular ring buffers (0 locks on hot path).
/// - Hardware Flip &amp; MPO tracking (DXGI 55 + DxgKrnl 168/252/259) for DLSS/FSR Frame Gen FPS +
///   live HW Independent Flip vs. DWM Composed latency detection.
/// - Exact QPC (100 ns) hardware timestamps, zero external binaries, zero DLL injection.
/// </summary>
public sealed class FpsMonitorService : IDisposable
{
    private const string SessionName = "ElectronFPS";

    // Official Windows Kernel ETW Provider GUIDs
    private static readonly Guid ProviderDxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid ProviderDxgKrnl = new("802EC45A-1E99-4B83-9920-87C98277BA9D");
    private static readonly Guid ProviderD3D9 = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");

    // Exact verified kernel masks (from Windows wevtutil provider manifests)
    private const ulong DxgiD3d9AnalyticMask = 0x8000000000000002UL;
    private const ulong DxgKrnlPresentKeyword = 0x0000000008000000UL;

    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
    private const uint ENABLE_TRACE_PARAMETERS_VERSION_2 = 2;
    private const uint EVENT_FILTER_TYPE_EVENT_ID = 0x80000200;
    private const uint ERROR_SUCCESS = 0;
    private const uint ERROR_ACCESS_DENIED = 5;
    private const uint ERROR_ALREADY_EXISTS = 183;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private static readonly ulong INVALID_PROCESSTRACE_HANDLE = ulong.MaxValue;

    public readonly record struct FpsSample(
        double Fps,
        double OnePercentLow,
        double ZeroPointOnePercentLow,
        double FrametimeMs,
        double GpuBusyMs,
        double CpuBusyMs,
        string? ProcessName,
        string PresentMode,
        double BaseFps = 0,
        bool IsLsfgActive = false);

    #region Win32 ETW & Process Native Interop (Exact x64 Blittable Layouts)

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext; // 1 = QPC
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_FILTER_DESCRIPTOR
    {
        public ulong Ptr;
        public uint Size;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENABLE_TRACE_PARAMETERS
    {
        public uint Version;
        public uint EnableProperty;
        public uint ControlFlags;
        public Guid SourceId;
        public IntPtr EnableFilterDesc;
        public uint FilterDescCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public ushort ProcessorIndex;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint BufferContext;
    }

    [StructLayout(LayoutKind.Explicit, Size = 172)]
    private struct TIME_ZONE_INFORMATION
    {
        [FieldOffset(0)] public int Bias;
        [FieldOffset(168)] public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(ref EVENT_RECORD eventRecord);

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_LOGFILEW
    {
        public IntPtr LogFileName;
        public IntPtr LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong traceHandle, string instanceName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong traceHandle, string instanceName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceFrequency(out long lpFrequency);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    #endregion

    private const uint STILL_ACTIVE = 259;

    private static readonly HashSet<string> BrowserApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "brave.exe", "firefox.exe", "opera.exe", "opera_gx.exe", "vivaldi.exe", "zen.exe", "waterfox.exe",
    };

    private static readonly HashSet<string> IgnoredDesktopApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe", "Electron.exe", "explorer.exe", "SearchHost.exe", "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe", "TextInputHost.exe", "ShellHost.exe", "ApplicationFrameHost.exe",
        "SystemSettings.exe", "Taskmgr.exe", "CrossDeviceResume.exe", "LockApp.exe",
        "SnippingTool.exe", "ScreenClippingHost.exe", "CalculatorApp.exe", "Notepad.exe", "mspaint.exe",
        "Microsoft.Photos.exe", "Photos.exe", "WinStore.App.exe", "YourPhone.exe",
        "Code.exe", "devenv.exe", "Antigravity.exe", "Cursor.exe", "WindowsTerminal.exe", "powershell.exe", "pwsh.exe",
        "Discord.exe", "Spotify.exe", "SpotifyWebHelper.exe", "Slack.exe", "Teams.exe", "ms-teams.exe", "Telegram.exe", "WhatsApp.exe", "Signal.exe",
        "Notion.exe", "Obsidian.exe", "Figma.exe", "Postman.exe",
        "chrome.exe", "msedge.exe", "msedgewebview2.exe", "brave.exe", "firefox.exe", "opera.exe", "opera_gx.exe", "vivaldi.exe", "zen.exe", "waterfox.exe",
        "iCloudHome.exe", "iCloudServices.exe", "iCloudDrive.exe", "iCloudPhotos.exe", "ApplePhotoStreams.exe",
        "OneDrive.exe", "Dropbox.exe", "GoogleDriveFS.exe",
        "Creative Cloud.exe", "CCXProcess.exe", "AdobeIPCBroker.exe",
        "steam.exe", "steamwebhelper.exe", "GameOverlayUI.exe", "EpicGamesLauncher.exe", "EpicWebHelper.exe", "EALauncher.exe", "EADesktop.exe",
        "Battle.net.exe", "RiotClientUx.exe", "RiotClientServices.exe", "XboxPcApp.exe", "UbisoftConnect.exe", "upc.exe", "GalaxyClient.exe", "Playnite.DesktopApp.exe",
        "NVIDIA Overlay.exe", "NVIDIA App.exe", "NVIDIA Share.exe", "nvcontainer.exe", "GameBar.exe", "GameBarFTServer.exe", "XboxGameBarWidgets.exe",
        "lghub.exe", "lghub_system_tray.exe", "LogiOptionsPlus.exe", "logioptionsplus_agent.exe",
        "SteelSeriesGG.exe", "iCUE.exe", "ArmouryCrate.exe", "NZXT CAM.exe",
        "RazerCentral.exe", "Razer Synapse 3.exe", "RazerAppEngine.exe",
        "StreamDeck.exe", "ElgatoAudioControlServer.exe", "ShareX.exe",
        "PowerToys.exe", "PowerToys.FancyZones.exe", "PowerToys.PowerLauncher.exe", "PowerToys.Settings.exe",
        "wallpaper32.exe", "wallpaper64.exe", "LosslessScaling.exe", "Overwolf.exe", "OverwolfBrowser.exe", "Medal.exe", "MedalEncoder.exe",
        "obs64.exe", "PDFMonitor.exe", "Widgets.exe", "PhoneExperienceHost.exe",
        "MSIAfterburner.exe", "RTSS.exe", "PresentMon.exe", "EncoderServer.exe",
        "CrashReportClient.exe", "UnrealCEFSubProcess.exe", "System", "Idle",
    };

    public static bool IsIgnoredDesktopApp(string? exeName) =>
        string.IsNullOrWhiteSpace(exeName) || IgnoredDesktopApps.Contains(exeName.Trim());

    public static bool IsBrowserExe(string? exeName) =>
        !string.IsNullOrWhiteSpace(exeName) && BrowserApps.Contains(exeName.Trim());

    private static readonly string[] CloudGamingTitleMarkers =
    {
        "Amazon Luna", "GeForce NOW", "Xbox Cloud Gaming", "Boosteroid", "PlayStation Cloud", "Shadow PC", "xCloud",
    };

    /// <summary>
    /// Returns true if a browser window title identifies an active cloud-gaming platform
    /// (e.g. Amazon Luna, GeForce NOW, Xbox Cloud Gaming) so FPS tracking works even windowed/maximized.
    /// </summary>
    public static bool IsCloudGamingWindowTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        foreach (var marker in CloudGamingTitleMarkers)
        {
            if (title.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when a window's bounds cover its full monitor (borderless/HTML5 fullscreen browser).
    /// </summary>
    public static bool IsWindowCoveringMonitor(
        int winLeft, int winTop, int winRight, int winBottom,
        int monLeft, int monTop, int monRight, int monBottom,
        int tolerancePx = 4) =>
        (winRight - winLeft) >= 640 &&
        (winBottom - winTop) >= 360 &&
        winLeft <= monLeft + tolerancePx &&
        winTop <= monTop + tolerancePx &&
        winRight >= monRight - tolerancePx &&
        winBottom >= monBottom - tolerancePx;

    public static bool IsLosslessScalingExe(string? exeName) =>
        !string.IsNullOrWhiteSpace(exeName) &&
        exeName.Trim().Equals("LosslessScaling.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Rejects sporadic 1-9 FPS redraws from unrecognized desktop utilities when no known game is active,
    /// while still tracking known/preferred games even during low-FPS loading screens.
    /// </summary>
    public static bool ShouldAcceptProcessSample(bool isPreferred, int recentFramesIn2s, double fps) =>
        isPreferred
            ? recentFramesIn2s >= 3 && fps >= 1.0
            : recentFramesIn2s >= 16 && fps >= 10.0;

    /// <summary>
    /// Decides whether LosslessScaling.exe's ETW swapchain present rate represents active frame generation
    /// over a live game or browser cloud-gaming stream (requiring sustained presents above base FPS).
    /// </summary>
    public static bool ShouldTreatAsActiveLsfgOutput(double baseFps, double lsfgFps, int lsfgRecentFrames) =>
        baseFps >= 5.0 &&
        lsfgRecentFrames >= 10 &&
        lsfgFps >= Math.Max(baseFps * 1.15, baseFps + 4.0);

    /// <summary>
    /// Detects active Lossless Scaling frame generation when scaling a browser/cloud stream or video window
    /// whose underlying base swapchain bypassed DXGI present capture (e.g. Amazon Luna / GeForce NOW in Chrome).
    /// Requires HW Flip or sustained high-rate output so idle WinUI settings repaints are ignored.
    /// </summary>
    public static bool ShouldTreatAsStandaloneLsfgOutput(double lsfgFps, int lsfgRecentFrames, bool isHwFlip) =>
        (isHwFlip && lsfgRecentFrames >= 30 && lsfgFps >= 35.0) ||
        (lsfgRecentFrames >= 60 && lsfgFps >= 45.0);

    /// <summary>
    /// Lock-free Single-Producer (ETW callback thread) / Single-Consumer (Telemetry timer thread)
    /// 1024-slot power-of-2 ring buffer per active PID. Zero locks on the hot ETW callback path!
    /// </summary>
    private sealed class PidTracker
    {
        public const int RingCapacity = 1024;
        public const int RingMask = RingCapacity - 1;

        public readonly string ExeName;
        public readonly bool IsExcluded;
        public readonly bool IsLsfgOverlay;
        public readonly bool IsBrowser;

        // Producer-only fields (written solely by ProcessTrace thread)
        public long LastDxgiPresentQpc;
        public long LastFrameQpc;
        public long ActivePresentStartQpc;
        public double LastPresentWaitMs;
        public double RollingAvgMs = 16.6;
        public long LastHwFlipQpc;
        public long LastHwFlipFrameQpc;

        // Lock-free published ring state (Volatile.Write by producer, Volatile.Read by consumer)
        public long WriteSeq;
        public long FlipWriteSeq;
        public long LastPublishedFrameQpc;
        public long LastPublishedHwFlipQpc;
        public long LastSeenEventQpc;

        // App-Present ring buffers (DXGI / DxgKrnl Present / D3D9)
        public readonly long[] FrameQpcs = new long[RingCapacity];
        public readonly double[] FrameMs = new double[RingCapacity];
        public readonly double[] CpuBusyMs = new double[RingCapacity];
        public readonly double[] PresentWaitMs = new double[RingCapacity];

        // Hardware Scanout Flip ring buffer (DxgKrnl Flip 168 / MPO Flip 252 / DXGI MPO 55 — catches DLSS/FSR Frame Gen!)
        public readonly long[] FlipQpcs = new long[RingCapacity];
        public readonly double[] FlipMs = new double[RingCapacity];

        public PidTracker(string exeName, bool isExcluded, bool isLsfgOverlay = false, bool isBrowser = false)
        {
            ExeName = exeName;
            IsExcluded = isExcluded;
            IsLsfgOverlay = isLsfgOverlay;
            IsBrowser = isBrowser;
        }
    }

    private readonly string _logPath;
    private readonly ConcurrentDictionary<uint, PidTracker> _pids = new();
    private readonly List<double> _scratchFrames = new(256);
    private readonly List<double> _scratchLongWindow = new(1024);
    private readonly List<double> _scratchFlips = new(256);
    private readonly List<double> _scratchLsfgFrames = new(256);
    private readonly List<double> _scratchLsfgLongWindow = new(1024);
    private readonly List<double> _scratchLsfgFlips = new(256);
    private readonly List<double> _scratchBrowserFrames = new(256);
    private readonly List<double> _scratchBrowserFlips = new(256);
    private readonly double _qpcToMs;
    private readonly long _qpcFreq;

    private ulong _sessionHandle;
    private ulong _traceHandle = INVALID_PROCESSTRACE_HANDLE;
    private Thread? _consumerThread;
    private EventRecordCallback? _pinnedCallback;
    private IntPtr _loggerNamePtr = IntPtr.Zero;

    private volatile bool _running;
    private DateTime _lastStartAttempt = DateTime.MinValue;
    private long _lastPruneQpc;
    private long _eventsProcessed;
    private long _framesCaptured;
    private int _pendingCpuStutters;
    private int _pendingGpuStutters;
    private long _pendingWorstSpikeTenths; // lock-free fixed-point tenths of ms
    private string _statusMessage = "Built-in Native Kernel ETW Engine (ready)";

    public bool IsInstalled => true;
    public bool IsRunning => _running;
    public bool IsBlockedByAntiCheat { get; private set; }
    public bool UserPaused { get; set; }
    public string StatusMessage => _statusMessage;

    public FpsMonitorService(string dataDir)
    {
        _logPath = Path.Combine(dataDir, "etw-fps.log");
        QueryPerformanceFrequency(out _qpcFreq);
        if (_qpcFreq <= 0) _qpcFreq = 10_000_000;
        _qpcToMs = 1000.0 / _qpcFreq;

        // Clean up any legacy external PresentMon.exe left from older Electron versions
        try
        {
            string oldPm = Path.Combine(dataDir, "tools", "PresentMon.exe");
            if (File.Exists(oldPm)) File.Delete(oldPm);
        }
        catch { }
    }

    private void AppendLog(string msg)
    {
        try
        {
            File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
        }
        catch { }
    }

    private static IntPtr AllocSessionProperties(out int totalBytes)
    {
        int structSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int nameBytes = (SessionName.Length + 1) * 2 + 64;
        totalBytes = structSize + nameBytes;
        IntPtr mem = Marshal.AllocHGlobal(totalBytes);
        for (int i = 0; i < totalBytes; i++) Marshal.WriteByte(mem, i, 0);

        var props = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER
            {
                BufferSize = (uint)totalBytes,
                ClientContext = 1, // QPC exact 100ns hardware timer
                Flags = WNODE_FLAG_TRACED_GUID,
            },
            BufferSize = 64,
            MinimumBuffers = 4,
            MaximumBuffers = 16,
            LogFileMode = EVENT_TRACE_REAL_TIME_MODE,
            FlushTimer = 1,
            LoggerNameOffset = (uint)structSize,
            LogFileNameOffset = 0,
        };
        Marshal.StructureToPtr(props, mem, false);
        return mem;
    }

    /// <summary>
    /// Enables an ETW provider with kernel-side EVENT_FILTER_TYPE_EVENT_ID allowlist filtering
    /// so Windows drops all unrelated events inside the kernel before writing buffer bytes.
    /// Automatically falls back to keyword-only filtering if a provider rejects ID filters.
    /// </summary>
    private static (uint Rc, bool KernelIdFiltered) EnableProviderWithEventIdFilter(
        ulong sessionHandle,
        Guid providerId,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        ushort[] eventIds)
    {
        // Build EVENT_FILTER_EVENT_ID: [BYTE FilterIn=1][BYTE Reserved=0][USHORT Count][USHORT Events[Count]]
        int idBufSize = 4 + (eventIds.Length * 2);
        IntPtr idBuf = Marshal.AllocHGlobal(idBufSize);
        IntPtr descPtr = Marshal.AllocHGlobal(Marshal.SizeOf<EVENT_FILTER_DESCRIPTOR>());
        IntPtr paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<ENABLE_TRACE_PARAMETERS>());
        try
        {
            Marshal.WriteByte(idBuf, 0, 1); // FilterIn = TRUE (allowlist)
            Marshal.WriteByte(idBuf, 1, 0);
            Marshal.WriteInt16(idBuf, 2, (short)eventIds.Length);
            for (int i = 0; i < eventIds.Length; i++)
                Marshal.WriteInt16(idBuf, 4 + (i * 2), (short)eventIds[i]);

            var desc = new EVENT_FILTER_DESCRIPTOR
            {
                Ptr = (ulong)idBuf.ToInt64(),
                Size = (uint)idBufSize,
                Type = EVENT_FILTER_TYPE_EVENT_ID,
            };
            Marshal.StructureToPtr(desc, descPtr, false);

            var enableParams = new ENABLE_TRACE_PARAMETERS
            {
                Version = ENABLE_TRACE_PARAMETERS_VERSION_2,
                EnableProperty = 0,
                ControlFlags = 0,
                SourceId = Guid.Empty,
                EnableFilterDesc = descPtr,
                FilterDescCount = 1,
            };
            Marshal.StructureToPtr(enableParams, paramsPtr, false);

            Guid g = providerId;
            uint rc = EnableTraceEx2(sessionHandle, ref g, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                level, matchAnyKeyword, matchAllKeyword, 0, paramsPtr);
            if (rc == ERROR_SUCCESS)
                return (ERROR_SUCCESS, true);

            // Clean fallback to keyword-only filtering if provider doesn't accept EventId filters
            uint fallbackRc = EnableTraceEx2(sessionHandle, ref g, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                level, matchAnyKeyword, matchAllKeyword, 0, IntPtr.Zero);
            return (fallbackRc, false);
        }
        finally
        {
            Marshal.FreeHGlobal(paramsPtr);
            Marshal.FreeHGlobal(descPtr);
            Marshal.FreeHGlobal(idBuf);
        }
    }

    private void StopExistingKernelSession()
    {
        IntPtr props = AllocSessionProperties(out _);
        try
        {
            ControlTraceW(0, SessionName, props, EVENT_TRACE_CONTROL_STOP);
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(props);
        }
    }

    public (bool Ok, string Message) Start()
    {
        if (_running)
            return (true, _statusMessage);

        if ((DateTime.UtcNow - _lastStartAttempt).TotalSeconds < 3.0)
            return (false, _statusMessage);
        _lastStartAttempt = DateTime.UtcNow;

        if (!NvmlService.IsAdministrator())
        {
            _statusMessage = "Requires Administrator privileges to read kernel ETW frame events";
            return (false, _statusMessage);
        }

        try
        {
            try { File.WriteAllText(_logPath, ""); } catch { }
            StopExistingKernelSession();

            IntPtr props = AllocSessionProperties(out _);
            uint rc;
            try
            {
                rc = StartTraceW(out _sessionHandle, SessionName, props);
                if (rc == ERROR_ALREADY_EXISTS)
                {
                    StopExistingKernelSession();
                    rc = StartTraceW(out _sessionHandle, SessionName, props);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(props);
            }

            if (rc != ERROR_SUCCESS)
            {
                if (rc == ERROR_ACCESS_DENIED)
                {
                    IsBlockedByAntiCheat = true;
                    _statusMessage = "Anti-cheat locked ETW — restart game while Electron is already open";
                }
                else
                {
                    _statusMessage = $"Kernel ETW StartTrace failed (error {rc})";
                }
                AppendLog($"StartTraceW failed: rc={rc}");
                return (false, _statusMessage);
            }

            // Enable DXGI (Present + MPO), DxgKrnl (Present + Flip + MPO Flip), and D3D9 with Kernel Event-ID allowlists!
            var dxgiRes = EnableProviderWithEventIdFilter(
                _sessionHandle, ProviderDxgi, 255, DxgiD3d9AnalyticMask, DxgiD3d9AnalyticMask,
                new ushort[] { 42, 43, 55, 56 });
            var dxgkRes = EnableProviderWithEventIdFilter(
                _sessionHandle, ProviderDxgKrnl, 4, DxgKrnlPresentKeyword, DxgKrnlPresentKeyword,
                new ushort[] { 168, 184, 252, 259 });
            var d3d9Res = EnableProviderWithEventIdFilter(
                _sessionHandle, ProviderD3D9, 255, DxgiD3d9AnalyticMask, DxgiD3d9AnalyticMask,
                new ushort[] { 1, 2 });

            int lfSize = Marshal.SizeOf<EVENT_TRACE_LOGFILEW>();
            int cbOff = (int)Marshal.OffsetOf<EVENT_TRACE_LOGFILEW>(nameof(EVENT_TRACE_LOGFILEW.EventRecordCallback));
            AppendLog(
                $"Session started (handle={_sessionHandle}, logfileSize={lfSize}, cbOffset={cbOff}) " +
                $"DXGI={dxgiRes.Rc}(idFilter={dxgiRes.KernelIdFiltered}), " +
                $"DxgKrnl={dxgkRes.Rc}(idFilter={dxgkRes.KernelIdFiltered}), " +
                $"D3D9={d3d9Res.Rc}(idFilter={d3d9Res.KernelIdFiltered})");

            _pinnedCallback = OnEventRecord;
            _loggerNamePtr = Marshal.StringToHGlobalUni(SessionName);

            var logfile = new EVENT_TRACE_LOGFILEW
            {
                LoggerName = _loggerNamePtr,
                ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_pinnedCallback),
            };

            _traceHandle = OpenTraceW(ref logfile);
            if (_traceHandle == INVALID_PROCESSTRACE_HANDLE || _traceHandle == 0)
            {
                int err = Marshal.GetLastWin32Error();
                Stop();
                _statusMessage = $"Kernel ETW OpenTrace failed (error {err})";
                AppendLog(_statusMessage);
                return (false, _statusMessage);
            }

            Interlocked.Exchange(ref _eventsProcessed, 0);
            Interlocked.Exchange(ref _framesCaptured, 0);
            _running = true;
            IsBlockedByAntiCheat = false;
            bool anyIdFilter = dxgiRes.KernelIdFiltered || dxgkRes.KernelIdFiltered;
            _statusMessage = anyIdFilter
                ? "Live (Built-In Kernel ETW • ID-Filtered • Lock-Free)"
                : "Live (Built-In Kernel ETW • Lock-Free)";

            ulong traceCopy = _traceHandle;
            _consumerThread = new Thread(() =>
            {
                try
                {
                    ProcessTrace(new[] { traceCopy }, 1, IntPtr.Zero, IntPtr.Zero);
                }
                catch (Exception ex)
                {
                    AppendLog($"ProcessTrace exception: {ex.Message}");
                }
                finally
                {
                    _running = false;
                }
            })
            {
                IsBackground = true,
                Name = "ElectronNativeEtwFps",
                Priority = ThreadPriority.BelowNormal,
            };
            _consumerThread.Start();

            return (true, _statusMessage);
        }
        catch (Exception ex)
        {
            _running = false;
            _statusMessage = $"ETW start error: {ex.Message}";
            AppendLog(_statusMessage);
            return (false, _statusMessage);
        }
    }

    public void Stop()
    {
        _running = false;
        try
        {
            if (_traceHandle != INVALID_PROCESSTRACE_HANDLE && _traceHandle != 0)
            {
                CloseTrace(_traceHandle);
                _traceHandle = INVALID_PROCESSTRACE_HANDLE;
            }
            StopExistingKernelSession();
            _sessionHandle = 0;

            if (_consumerThread != null && _consumerThread.IsAlive)
                _consumerThread.Join(600);
        }
        catch { }
        finally
        {
            _consumerThread = null;
            if (_loggerNamePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_loggerNamePtr);
                _loggerNamePtr = IntPtr.Zero;
            }
            _pinnedCallback = null;
            _pids.Clear();
            _statusMessage = "Built-In Native ETW (paused)";
        }
    }

    private void OnEventRecord(ref EVENT_RECORD rec)
    {
        if (!_running) return;
        long evCount = Interlocked.Increment(ref _eventsProcessed);
        if (evCount == 1)
            AppendLog($"Kernel ETW stream live — first event received (PID {rec.EventHeader.ProcessId}, ID {rec.EventHeader.EventDescriptor.Id})");

        uint pid = rec.EventHeader.ProcessId;
        if (pid <= 4) return;

        Guid prov = rec.EventHeader.ProviderId;
        ushort evId = rec.EventHeader.EventDescriptor.Id;
        long qpc = rec.EventHeader.TimeStamp;

        bool isDxgiStart = prov == ProviderDxgi && (evId == 42 || evId == 55);
        bool isDxgiMpo = prov == ProviderDxgi && evId == 55;
        bool isPresentStop = (prov == ProviderDxgi && (evId == 43 || evId == 56)) || (prov == ProviderD3D9 && evId == 2);
        bool isDxgKrnlPresent = prov == ProviderDxgKrnl && evId == 184;
        bool isDxgKrnlHwFlip = prov == ProviderDxgKrnl && (evId == 168 || evId == 252 || evId == 259);
        bool isD3D9Present = prov == ProviderD3D9 && evId == 1;

        if (!isDxgiStart && !isPresentStop && !isDxgKrnlPresent && !isDxgKrnlHwFlip && !isD3D9Present)
            return;

        if (!_pids.TryGetValue(pid, out var tracker))
        {
            string exe = ResolveProcessExeName(pid);
            bool isLsfg = IsLosslessScalingExe(exe);
            bool isBrowser = IsBrowserExe(exe);
            bool excluded = string.IsNullOrEmpty(exe) || IgnoredDesktopApps.Contains(exe);
            tracker = new PidTracker(exe, excluded, isLsfg, isBrowser);
            _pids[pid] = tracker;
        }
        Volatile.Write(ref tracker.LastSeenEventQpc, qpc);

        if (tracker.IsExcluded && !tracker.IsLsfgOverlay && !tracker.IsBrowser) return;

        if (isPresentStop)
        {
            if (tracker.ActivePresentStartQpc > 0 && qpc >= tracker.ActivePresentStartQpc)
            {
                double waitMs = (qpc - tracker.ActivePresentStartQpc) * _qpcToMs;
                if (waitMs >= 0 && waitMs < 250.0)
                    tracker.LastPresentWaitMs = waitMs;
                tracker.ActivePresentStartQpc = 0;
            }
            return;
        }

        // Track hardware scanout flips (HW Independent Flip / MPO Flip / DLSS-FSR Frame Gen!)
        if (isDxgKrnlHwFlip || isDxgiMpo)
        {
            tracker.LastHwFlipQpc = qpc;
            Volatile.Write(ref tracker.LastPublishedHwFlipQpc, qpc);

            if (isDxgKrnlHwFlip)
            {
                if (tracker.LastHwFlipFrameQpc > 0 && qpc > tracker.LastHwFlipFrameQpc)
                {
                    double fdt = (qpc - tracker.LastHwFlipFrameQpc) * _qpcToMs;
                    if (fdt >= 0.35)
                    {
                        tracker.LastHwFlipFrameQpc = qpc;
                        if (fdt <= 1000.0)
                        {
                            long fseq = tracker.FlipWriteSeq;
                            int fslot = (int)(fseq & PidTracker.RingMask);
                            tracker.FlipQpcs[fslot] = qpc;
                            tracker.FlipMs[fslot] = fdt;
                            Volatile.Write(ref tracker.FlipWriteSeq, fseq + 1);
                        }
                    }
                }
                else
                {
                    tracker.LastHwFlipFrameQpc = qpc;
                }
                return;
            }
        }

        if (isDxgiStart)
        {
            tracker.LastDxgiPresentQpc = qpc;
            tracker.ActivePresentStartQpc = qpc;
        }
        else if (isD3D9Present)
        {
            tracker.ActivePresentStartQpc = qpc;
        }
        else if (isDxgKrnlPresent)
        {
            // Deduplication: if this PID is already reporting DXGI presents (within 2s), skip DxgKrnl double-count
            if (tracker.LastDxgiPresentQpc > 0 && (qpc - tracker.LastDxgiPresentQpc) < _qpcFreq * 2)
                return;
        }

        // Lock-free SPSC ring-buffer publish!
        if (tracker.LastFrameQpc > 0 && qpc > tracker.LastFrameQpc)
        {
            double dtMs = (qpc - tracker.LastFrameQpc) * _qpcToMs;
            // Sub-0.35ms guard skips multi-swapchain duplicate presents; >1000ms resets cleanly after alt-tab/loading
            if (dtMs < 0.35) return;

            tracker.LastFrameQpc = qpc;
            if (dtMs > 1000.0) return;

            double waitMs = Math.Clamp(tracker.LastPresentWaitMs, 0.0, dtMs * 0.98);
            double cpuMs = Math.Max(0.2, dtMs - waitMs);

            long seq = tracker.WriteSeq;
            int slot = (int)(seq & PidTracker.RingMask);
            tracker.FrameQpcs[slot] = qpc;
            tracker.FrameMs[slot] = dtMs;
            tracker.CpuBusyMs[slot] = cpuMs;
            tracker.PresentWaitMs[slot] = waitMs;
            Volatile.Write(ref tracker.LastPublishedFrameQpc, qpc);
            Volatile.Write(ref tracker.WriteSeq, seq + 1);

            if (tracker.IsLsfgOverlay || tracker.IsBrowser)
                return;

            long totalFrames = Interlocked.Increment(ref _framesCaptured);
            if (totalFrames == 1)
                AppendLog($"First native ETW frame captured: {tracker.ExeName} (PID {pid}, {dtMs:F2} ms)");

            // Real-time Frametime Hitch / Stutter Classifier (lock-free atomics)
            if (dtMs >= 25.0 && tracker.RollingAvgMs > 2.0 && dtMs >= tracker.RollingAvgMs * 2.2)
            {
                long tenths = (long)Math.Round(dtMs * 10.0);
                long cur;
                while (tenths > (cur = Volatile.Read(ref _pendingWorstSpikeTenths)))
                {
                    if (Interlocked.CompareExchange(ref _pendingWorstSpikeTenths, tenths, cur) == cur)
                        break;
                }
                if (waitMs >= dtMs * 0.55)
                    Interlocked.Increment(ref _pendingGpuStutters);
                else
                    Interlocked.Increment(ref _pendingCpuStutters);
            }
            else if (dtMs < 80.0)
            {
                tracker.RollingAvgMs = (tracker.RollingAvgMs * 0.94) + (dtMs * 0.06);
            }
        }
        else
        {
            tracker.LastFrameQpc = qpc;
        }
    }

    private static bool IsProcessAlive(uint pid)
    {
        if (pid <= 4) return false;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero)
            return Marshal.GetLastWin32Error() == ERROR_ACCESS_DENIED;
        try
        {
            return GetExitCodeProcess(h, out uint code) && code == STILL_ACTIVE;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static string ResolveProcessExeName(uint pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(512);
            uint len = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(h, 0, sb, ref len) && len > 0)
                return Path.GetFileName(sb.ToString(0, (int)len));
            return "";
        }
        catch { return ""; }
        finally { CloseHandle(h); }
    }

    public (int CpuStutters, int GpuStutters, double WorstSpikeMs) DrainStutterDelta()
    {
        int cpu = Interlocked.Exchange(ref _pendingCpuStutters, 0);
        int gpu = Interlocked.Exchange(ref _pendingGpuStutters, 0);
        long tenths = Interlocked.Exchange(ref _pendingWorstSpikeTenths, 0);
        return (cpu, gpu, Math.Round(tenths / 10.0, 1));
    }

    public FpsSample GetLatest(string? preferredExe = null, int gpuLoadPercent = -1)
    {
        if (!_running) return default;

        QueryPerformanceCounter(out long nowQpc);
        long cutoff2s = nowQpc - (_qpcFreq * 2);   // 2-second responsive window for FPS / 1% Low
        long cutoff10s = nowQpc - (_qpcFreq * 10); // 10-second deep window for statistically solid 0.1% Low

        string? prefBare = null;
        if (!string.IsNullOrWhiteSpace(preferredExe))
            prefBare = preferredExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? preferredExe[..^4] : preferredExe;

        // Periodically prune dead/idle PIDs (every 15s regardless of count) to prevent Windows PID-reuse misattribution
        if ((nowQpc - _lastPruneQpc) > _qpcFreq * 15)
        {
            _lastPruneQpc = nowQpc;
            foreach (var kv in _pids)
            {
                long lastSeen = Volatile.Read(ref kv.Value.LastSeenEventQpc);
                if (lastSeen > 0 && (nowQpc - lastSeen) > _qpcFreq * 15 && !IsProcessAlive(kv.Key))
                    _pids.TryRemove(kv.Key, out _);
            }
        }

        PidTracker? chosen = null;
        int chosenRecentCount = 0;
        bool chosenIsPreferred = false;
        PidTracker? lsfgTracker = null;
        int lsfgRecentCount = 0;
        PidTracker? browserTracker = null;
        int browserRecentCount = 0;

        foreach (var kv in _pids)
        {
            uint pid = kv.Key;
            var tr = kv.Value;
            if (tr.IsExcluded && !tr.IsLsfgOverlay && !tr.IsBrowser) continue;

            if (tr.IsLsfgOverlay || tr.IsBrowser)
            {
                long lSeq = Volatile.Read(ref tr.WriteSeq);
                long lFlipSeq = Volatile.Read(ref tr.FlipWriteSeq);
                bool hasFreshFrame = lSeq >= 3 && Volatile.Read(ref tr.LastPublishedFrameQpc) >= cutoff2s;
                bool hasFreshFlip = lFlipSeq >= 3 && Volatile.Read(ref tr.LastPublishedHwFlipQpc) >= cutoff2s;
                if (!hasFreshFrame && !hasFreshFlip) continue;
                if (!IsProcessAlive(pid))
                {
                    _pids.TryRemove(pid, out _);
                    continue;
                }

                int lRecent = 0;
                if (hasFreshFrame)
                {
                    long lMin = Math.Max(0, lSeq - PidTracker.RingCapacity);
                    for (long i = lSeq - 1; i >= lMin; i--)
                    {
                        if (tr.FrameQpcs[i & PidTracker.RingMask] >= cutoff2s) lRecent++;
                        else break;
                    }
                }
                if (hasFreshFlip)
                {
                    int fRecent = 0;
                    long fMin = Math.Max(0, lFlipSeq - PidTracker.RingCapacity);
                    for (long i = lFlipSeq - 1; i >= fMin; i--)
                    {
                        if (tr.FlipQpcs[i & PidTracker.RingMask] >= cutoff2s) fRecent++;
                        else break;
                    }
                    if (fRecent > lRecent) lRecent = fRecent;
                }
                if (tr.IsLsfgOverlay && lRecent > lsfgRecentCount)
                {
                    lsfgTracker = tr;
                    lsfgRecentCount = lRecent;
                }
                else if (tr.IsBrowser && lRecent > browserRecentCount)
                {
                    browserTracker = tr;
                    browserRecentCount = lRecent;
                }
                continue;
            }

            long seq = Volatile.Read(ref tr.WriteSeq);
            if (seq < 3) continue;
            if (Volatile.Read(ref tr.LastPublishedFrameQpc) < cutoff2s) continue;

            // Drop exited processes immediately instead of lingering up to 2s after game quit
            if (!IsProcessAlive(pid))
            {
                _pids.TryRemove(pid, out _);
                continue;
            }

            int recentCount = 0;
            long minIdx = Math.Max(0, seq - PidTracker.RingCapacity);
            for (long i = seq - 1; i >= minIdx; i--)
            {
                if (tr.FrameQpcs[i & PidTracker.RingMask] >= cutoff2s) recentCount++;
                else break;
            }

            bool isPref = prefBare != null &&
                (tr.ExeName.Equals(preferredExe, StringComparison.OrdinalIgnoreCase) ||
                 tr.ExeName.Equals(prefBare + ".exe", StringComparison.OrdinalIgnoreCase));

            int minRequired = isPref ? 3 : 16;
            if (recentCount < minRequired) continue;

            if (isPref && !chosenIsPreferred)
            {
                chosen = tr;
                chosenRecentCount = recentCount;
                chosenIsPreferred = true;
            }
            else if (isPref == chosenIsPreferred && recentCount > chosenRecentCount)
            {
                chosen = tr;
                chosenRecentCount = recentCount;
            }
        }

        if (chosen != null)
        {
            _scratchFrames.Clear();
            _scratchLongWindow.Clear();
            double sumCpu = 0;
            double sumWait = 0;

            long chosenSeq = Volatile.Read(ref chosen.WriteSeq);
            long startIdx = Math.Max(0, chosenSeq - PidTracker.RingCapacity);
            for (long i = chosenSeq - 1; i >= startIdx; i--)
            {
                int slot = (int)(i & PidTracker.RingMask);
                long fQpc = chosen.FrameQpcs[slot];
                if (fQpc < cutoff10s) break;

                double fMs = chosen.FrameMs[slot];
                if (fMs <= 0.1 || fMs > 1000.0) continue;
                _scratchLongWindow.Add(fMs);

                if (fQpc >= cutoff2s)
                {
                    _scratchFrames.Add(fMs);
                    sumCpu += chosen.CpuBusyMs[slot];
                    sumWait += chosen.PresentWaitMs[slot];
                }
            }

            int n = _scratchFrames.Count;
            if (n >= 3)
            {
                // Check Hardware Scanout Flip ring (HW Flip mode + DLSS/FSR Frame Gen detection!)
                long lastHwFlip = Volatile.Read(ref chosen.LastPublishedHwFlipQpc);
                bool isHwFlip = lastHwFlip >= cutoff2s;
                string presentMode = isHwFlip ? "HW Flip" : "DWM Composed";

                _scratchFlips.Clear();
                if (isHwFlip)
                {
                    long fSeq = Volatile.Read(ref chosen.FlipWriteSeq);
                    long fStart = Math.Max(0, fSeq - PidTracker.RingCapacity);
                    for (long i = fSeq - 1; i >= fStart; i--)
                    {
                        int fslot = (int)(i & PidTracker.RingMask);
                        if (chosen.FlipQpcs[fslot] < cutoff2s) break;
                        double fm = chosen.FlipMs[fslot];
                        if (fm >= 0.35 && fm <= 1000.0) _scratchFlips.Add(fm);
                    }
                }

                // If hardware scanout flips are running >= 1.6x faster than app DXGI presents,
                // Frame Generation (DLSS 3/4 FG or FSR 3 FG) is actively inserting interpolated frames!
                bool frameGenActive = _scratchFlips.Count >= Math.Max(12, (int)(n * 1.6));
                List<double> activeFrames = frameGenActive ? _scratchFlips : _scratchFrames;
                if (frameGenActive)
                    presentMode = "HW Flip · FG";

                activeFrames.Sort();
                int m = activeFrames.Count;
                double sumFrame = 0;
                for (int i = 0; i < m; i++) sumFrame += activeFrames[i];
                double avgMs = sumFrame / m;
                double fps = Math.Round(1000.0 / Math.Max(0.1, avgMs), 0);

                if (ShouldAcceptProcessSample(chosenIsPreferred, m, fps))
                {
                    int idx99 = Math.Clamp((int)Math.Floor(m * 0.99), 0, m - 1);
                    double p99Ms = activeFrames[idx99];

                    // 0.1% Low computed across up to 10s / 1024 frames for smooth, statistically real micro-stutter reporting
                    double p999Ms = p99Ms;
                    if (!frameGenActive && _scratchLongWindow.Count >= 10)
                    {
                        _scratchLongWindow.Sort();
                        int idx999 = Math.Clamp((int)Math.Floor(_scratchLongWindow.Count * 0.999), 0, _scratchLongWindow.Count - 1);
                        p999Ms = _scratchLongWindow[idx999];
                    }
                    else if (m >= 10)
                    {
                        int idx999 = Math.Clamp((int)Math.Floor(m * 0.999), 0, m - 1);
                        p999Ms = activeFrames[idx999];
                    }

                    double avgCpuBusy = Math.Round(sumCpu / n, 2);
                    double avgWait = sumWait / n;
                    double avgGpuBusy = gpuLoadPercent >= 5
                        ? Math.Round(avgMs * (Math.Clamp(gpuLoadPercent, 5, 100) / 100.0), 2)
                        : (avgWait >= 0.35 ? Math.Round(avgMs, 2) : Math.Round(Math.Max(0.2, avgMs - avgCpuBusy * 0.15), 2));

                    double low1 = Math.Round(1000.0 / Math.Max(0.1, p99Ms), 0);
                    double low01 = Math.Round(1000.0 / Math.Max(0.1, p999Ms), 0);

                    // External Frame Generation detection: LosslessScaling.exe presents generated frames on its own
                    // fullscreen DXGI swapchain overlay while the game renders base frames underneath.
                    if (!frameGenActive && lsfgTracker != null && lsfgRecentCount >= 10 &&
                        TryBuildLsfgSample(lsfgTracker, cutoff2s, cutoff10s, fps, chosen.ExeName, avgGpuBusy, avgCpuBusy, gpuLoadPercent, allowStandalone: false, out var lsfgGameSample))
                    {
                        return lsfgGameSample;
                    }

                    return new FpsSample(fps, low1, low01, Math.Round(avgMs, 1), avgGpuBusy, avgCpuBusy, chosen.ExeName, presentMode);
                }
            }
        }

        // Browser / Cloud Gaming / Video LSFG detection (e.g., Amazon Luna, GeForce NOW, Xbox Cloud Gaming in Chrome):
        // When LosslessScaling.exe is actively scaling a browser stream we pair Chrome's base FPS with LSFG's output FPS
        // (or report standalone LSFG FPS).
        if (lsfgTracker != null && lsfgRecentCount >= 10)
        {
            double browserBaseFps = 0;
            string? browserExe = null;
            if (browserTracker != null && browserRecentCount >= 10)
            {
                browserBaseFps = ComputeTrackerRecentFps(browserTracker, cutoff2s, _scratchBrowserFrames, _scratchBrowserFlips);
                if (browserBaseFps >= 5.0)
                    browserExe = browserTracker.ExeName;
            }

            if (TryBuildLsfgSample(lsfgTracker, cutoff2s, cutoff10s, browserBaseFps, browserExe, avgGpuBusy: 0, avgCpuBusy: 0, gpuLoadPercent, allowStandalone: true, out var lsfgCloudSample))
            {
                return lsfgCloudSample;
            }
        }

        // Native Browser Cloud Gaming / Fullscreen Browser FPS (NO LSFG required!):
        // Stays hidden during normal web browsing, but automatically reports live FPS when Chrome/Edge/Brave/Firefox
        // is running a cloud-gaming platform (Amazon Luna, GeForce NOW, Xbox Cloud Gaming, etc.) or is fullscreen.
        if (browserTracker != null && browserRecentCount >= 16 &&
            IsBrowserWindowCloudOrFullscreen(browserTracker.ExeName) &&
            TryBuildBrowserSample(browserTracker, cutoff2s, cutoff10s, gpuLoadPercent, out var browserSample))
        {
            return browserSample;
        }

        return default;
    }

    private static bool IsWindowCloudOrFullscreen(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindowVisible(hWnd) || IsIconic(hWnd))
            return false;

        var titleSb = new StringBuilder(256);
        int titleLen = GetWindowTextW(hWnd, titleSb, titleSb.Capacity);
        if (titleLen > 0 && IsCloudGamingWindowTitle(titleSb.ToString(0, titleLen)))
            return true;

        if (GetWindowRect(hWnd, out var wr))
        {
            IntPtr hMon = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(hMon, ref mi) &&
                    IsWindowCoveringMonitor(wr.Left, wr.Top, wr.Right, wr.Bottom,
                        mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsBrowserWindowCloudOrFullscreen(string browserExe)
    {
        if (string.IsNullOrWhiteSpace(browserExe)) return false;
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                GetWindowThreadProcessId(fg, out uint fgPid);
                string fgExe = ResolveProcessExeName(fgPid);
                if (fgExe.Equals(browserExe, StringComparison.OrdinalIgnoreCase))
                    return IsWindowCloudOrFullscreen(fg);

                // If the user clicked Electron or Lossless Scaling on a 2nd monitor while Luna is playing,
                // still detect a visible cloud-gaming or fullscreen browser window!
                bool isUtilityFocused =
                    fgExe.Equals("Electron.exe", StringComparison.OrdinalIgnoreCase) ||
                    fgExe.Equals("LosslessScaling.exe", StringComparison.OrdinalIgnoreCase);
                if (!isUtilityFocused)
                    return false;
            }

            bool found = false;
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
                GetWindowThreadProcessId(hWnd, out uint pid);
                string exe = ResolveProcessExeName(pid);
                if (exe.Equals(browserExe, StringComparison.OrdinalIgnoreCase) && IsWindowCloudOrFullscreen(hWnd))
                {
                    found = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }
        catch
        {
            return false;
        }
    }

    private bool TryBuildBrowserSample(
        PidTracker tr,
        long cutoff2s,
        long cutoff10s,
        int gpuLoadPercent,
        out FpsSample sample)
    {
        sample = default;
        _scratchBrowserFrames.Clear();
        _scratchBrowserFlips.Clear();
        _scratchLongWindow.Clear();

        long seq = Volatile.Read(ref tr.WriteSeq);
        long start = Math.Max(0, seq - PidTracker.RingCapacity);
        for (long i = seq - 1; i >= start; i--)
        {
            int slot = (int)(i & PidTracker.RingMask);
            long fq = tr.FrameQpcs[slot];
            if (fq < cutoff10s) break;
            double fm = tr.FrameMs[slot];
            if (fm < 0.35 || fm > 1000.0) continue;
            _scratchLongWindow.Add(fm);
            if (fq >= cutoff2s) _scratchBrowserFrames.Add(fm);
        }

        bool isHwFlip = Volatile.Read(ref tr.LastPublishedHwFlipQpc) >= cutoff2s;
        if (isHwFlip)
        {
            long fSeq = Volatile.Read(ref tr.FlipWriteSeq);
            long fStart = Math.Max(0, fSeq - PidTracker.RingCapacity);
            for (long i = fSeq - 1; i >= fStart; i--)
            {
                int slot = (int)(i & PidTracker.RingMask);
                if (tr.FlipQpcs[slot] < cutoff2s) break;
                double fm = tr.FlipMs[slot];
                if (fm >= 0.35 && fm <= 1000.0) _scratchBrowserFlips.Add(fm);
            }
        }

        // Prefer whichever ring has more live frames (Chrome hardware video/WebRTC streams often flip via MPO or DXGI)
        bool useFlips = _scratchBrowserFlips.Count >= 16 && _scratchBrowserFlips.Count > _scratchBrowserFrames.Count;
        List<double> active = useFlips ? _scratchBrowserFlips : _scratchBrowserFrames;
        if (active.Count < 16) return false;

        active.Sort();
        int m = active.Count;
        double sum = 0;
        for (int i = 0; i < m; i++) sum += active[i];
        double avgMs = sum / m;
        double fps = Math.Round(1000.0 / Math.Max(0.1, avgMs), 0);
        if (fps < 12.0) return false;

        int idx99 = Math.Clamp((int)Math.Floor(m * 0.99), 0, m - 1);
        double p99Ms = active[idx99];
        double p999Ms = p99Ms;
        if (!useFlips && _scratchLongWindow.Count >= 10)
        {
            _scratchLongWindow.Sort();
            int idx999 = Math.Clamp((int)Math.Floor(_scratchLongWindow.Count * 0.999), 0, _scratchLongWindow.Count - 1);
            p999Ms = _scratchLongWindow[idx999];
        }
        else if (m >= 10)
        {
            int idx999 = Math.Clamp((int)Math.Floor(m * 0.999), 0, m - 1);
            p999Ms = active[idx999];
        }

        double low1 = Math.Round(1000.0 / Math.Max(0.1, p99Ms), 0);
        double low01 = Math.Round(1000.0 / Math.Max(0.1, p999Ms), 0);
        double gpuBusy = gpuLoadPercent >= 5
            ? Math.Round(avgMs * (Math.Clamp(gpuLoadPercent, 5, 100) / 100.0), 2)
            : 0;
        string mode = isHwFlip ? "HW Flip · Browser" : "Browser";
        sample = new FpsSample(fps, low1, low01, Math.Round(avgMs, 1), gpuBusy, 0, tr.ExeName, mode);
        return true;
    }

    private static double ComputeTrackerRecentFps(PidTracker tr, long cutoff2s, List<double> scratchFrames, List<double> scratchFlips)
    {
        scratchFrames.Clear();
        scratchFlips.Clear();

        long seq = Volatile.Read(ref tr.WriteSeq);
        long start = Math.Max(0, seq - PidTracker.RingCapacity);
        for (long i = seq - 1; i >= start; i--)
        {
            int slot = (int)(i & PidTracker.RingMask);
            if (tr.FrameQpcs[slot] < cutoff2s) break;
            double fm = tr.FrameMs[slot];
            if (fm >= 0.35 && fm <= 1000.0) scratchFrames.Add(fm);
        }

        if (Volatile.Read(ref tr.LastPublishedHwFlipQpc) >= cutoff2s)
        {
            long fSeq = Volatile.Read(ref tr.FlipWriteSeq);
            long fStart = Math.Max(0, fSeq - PidTracker.RingCapacity);
            for (long i = fSeq - 1; i >= fStart; i--)
            {
                int slot = (int)(i & PidTracker.RingMask);
                if (tr.FlipQpcs[slot] < cutoff2s) break;
                double fm = tr.FlipMs[slot];
                if (fm >= 0.35 && fm <= 1000.0) scratchFlips.Add(fm);
            }
        }

        // Prefer the ring with more live presents (Chrome WebRTC/video overlays often flip via MPO or DXGI)
        List<double> active = scratchFlips.Count >= 10 && scratchFlips.Count > scratchFrames.Count
            ? scratchFlips
            : scratchFrames;
        if (active.Count < 10) return 0;

        double sum = 0;
        for (int i = 0; i < active.Count; i++) sum += active[i];
        double avgMs = sum / active.Count;
        return Math.Round(1000.0 / Math.Max(0.1, avgMs), 0);
    }

    private bool TryBuildLsfgSample(
        PidTracker lsfgTracker,
        long cutoff2s,
        long cutoff10s,
        double baseFps,
        string? baseExe,
        double avgGpuBusy,
        double avgCpuBusy,
        int gpuLoadPercent,
        bool allowStandalone,
        out FpsSample sample)
    {
        sample = default;
        _scratchLsfgFrames.Clear();
        _scratchLsfgLongWindow.Clear();
        _scratchLsfgFlips.Clear();

        long lSeq = Volatile.Read(ref lsfgTracker.WriteSeq);
        long lStart = Math.Max(0, lSeq - PidTracker.RingCapacity);
        for (long i = lSeq - 1; i >= lStart; i--)
        {
            int lslot = (int)(i & PidTracker.RingMask);
            long fq = lsfgTracker.FrameQpcs[lslot];
            if (fq < cutoff10s) break;
            double fm = lsfgTracker.FrameMs[lslot];
            if (fm <= 0.1 || fm > 1000.0) continue;
            _scratchLsfgLongWindow.Add(fm);
            if (fq >= cutoff2s) _scratchLsfgFrames.Add(fm);
        }

        bool lsfgIsHwFlip = Volatile.Read(ref lsfgTracker.LastPublishedHwFlipQpc) >= cutoff2s;
        if (lsfgIsHwFlip)
        {
            long lfSeq = Volatile.Read(ref lsfgTracker.FlipWriteSeq);
            long lfStart = Math.Max(0, lfSeq - PidTracker.RingCapacity);
            for (long i = lfSeq - 1; i >= lfStart; i--)
            {
                int fslot = (int)(i & PidTracker.RingMask);
                if (lsfgTracker.FlipQpcs[fslot] < cutoff2s) break;
                double fm = lsfgTracker.FlipMs[fslot];
                if (fm >= 0.35 && fm <= 1000.0) _scratchLsfgFlips.Add(fm);
            }
        }

        bool useLsfgFlips = _scratchLsfgFlips.Count >= 10 &&
            (_scratchLsfgFrames.Count < 10 || _scratchLsfgFlips.Count >= (int)(_scratchLsfgFrames.Count * 1.6));
        List<double> activeLsfg = useLsfgFlips ? _scratchLsfgFlips : _scratchLsfgFrames;
        if (activeLsfg.Count < 10) return false;

        activeLsfg.Sort();
        int lm = activeLsfg.Count;
        double lSum = 0;
        for (int i = 0; i < lm; i++) lSum += activeLsfg[i];
        double lAvgMs = lSum / lm;
        double lFps = Math.Round(1000.0 / Math.Max(0.1, lAvgMs), 0);

        bool pairedValid = baseFps >= 5.0 && ShouldTreatAsActiveLsfgOutput(baseFps, lFps, lm);
        bool standaloneValid = !pairedValid && allowStandalone && ShouldTreatAsStandaloneLsfgOutput(lFps, lm, lsfgIsHwFlip);
        if (!pairedValid && !standaloneValid) return false;

        int lIdx99 = Math.Clamp((int)Math.Floor(lm * 0.99), 0, lm - 1);
        double lP99Ms = activeLsfg[lIdx99];
        double lP999Ms = lP99Ms;
        if (!useLsfgFlips && _scratchLsfgLongWindow.Count >= 10)
        {
            _scratchLsfgLongWindow.Sort();
            int lIdx999 = Math.Clamp((int)Math.Floor(_scratchLsfgLongWindow.Count * 0.999), 0, _scratchLsfgLongWindow.Count - 1);
            lP999Ms = _scratchLsfgLongWindow[lIdx999];
        }
        else if (lm >= 10)
        {
            int lIdx999 = Math.Clamp((int)Math.Floor(lm * 0.999), 0, lm - 1);
            lP999Ms = activeLsfg[lIdx999];
        }

        double lLow1 = Math.Round(1000.0 / Math.Max(0.1, lP99Ms), 0);
        double lLow01 = Math.Round(1000.0 / Math.Max(0.1, lP999Ms), 0);
        double outGpuBusy = avgGpuBusy > 0
            ? avgGpuBusy
            : (gpuLoadPercent >= 5 ? Math.Round(lAvgMs * (Math.Clamp(gpuLoadPercent, 5, 100) / 100.0), 2) : 0);
        string lsfgMode = lsfgIsHwFlip ? "HW Flip · LSFG" : "LSFG";
        string procName = !string.IsNullOrWhiteSpace(baseExe) ? baseExe : lsfgTracker.ExeName;
        sample = new FpsSample(
            lFps, lLow1, lLow01, Math.Round(lAvgMs, 1),
            outGpuBusy, avgCpuBusy, procName, lsfgMode,
            BaseFps: pairedValid ? baseFps : 0,
            IsLsfgActive: true);
        return true;
    }

    public (long Events, long Frames) GetDiagnostics() => (Volatile.Read(ref _eventsProcessed), Volatile.Read(ref _framesCaptured));

    /// <summary>
    /// Copies up to <paramref name="maxFrames"/> real per-frame frametimes (in ms, oldest -> newest)
    /// for the active game process (or active LSFG / cloud-gaming browser) directly from
    /// the lock-free SPSC ring buffer. Zero allocations!
    /// </summary>
    public void CopyRecentFrametimes(string? preferredExe, List<double> dest, int maxFrames = 120)
    {
        dest.Clear();
        if (!_running) return;

        QueryPerformanceCounter(out long nowQpc);
        long cutoff = nowQpc - (_qpcFreq * 3);

        string? prefBare = null;
        if (!string.IsNullOrWhiteSpace(preferredExe))
            prefBare = preferredExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? preferredExe[..^4] : preferredExe;

        PidTracker? chosen = null;
        long chosenLastQpc = 0;
        bool chosenIsPref = false;
        PidTracker? lsfgFallback = null;
        long lsfgLastQpc = 0;
        PidTracker? browserFallback = null;
        long browserLastQpc = 0;

        foreach (var kv in _pids)
        {
            var tr = kv.Value;
            if (tr.IsExcluded && !tr.IsLsfgOverlay && !tr.IsBrowser) continue;
            long last = Volatile.Read(ref tr.LastPublishedFrameQpc);
            if (last < cutoff) continue;
            if (!IsProcessAlive(kv.Key)) continue;

            if (tr.IsLsfgOverlay)
            {
                if (last > lsfgLastQpc)
                {
                    lsfgFallback = tr;
                    lsfgLastQpc = last;
                }
                continue;
            }
            if (tr.IsBrowser)
            {
                if (last > browserLastQpc)
                {
                    browserFallback = tr;
                    browserLastQpc = last;
                }
                continue;
            }

            bool isPref = prefBare != null &&
                (tr.ExeName.Equals(preferredExe, StringComparison.OrdinalIgnoreCase) ||
                 tr.ExeName.Equals(prefBare + ".exe", StringComparison.OrdinalIgnoreCase));

            if (isPref && !chosenIsPref)
            {
                chosen = tr;
                chosenLastQpc = last;
                chosenIsPref = true;
            }
            else if (isPref == chosenIsPref && last > chosenLastQpc)
            {
                chosen = tr;
                chosenLastQpc = last;
            }
        }

        if (chosen == null)
        {
            if (lsfgFallback != null)
                chosen = lsfgFallback;
            else if (browserFallback != null && IsBrowserWindowCloudOrFullscreen(browserFallback.ExeName))
                chosen = browserFallback;
        }
        if (chosen == null) return;
        long seq = Volatile.Read(ref chosen.WriteSeq);
        int take = (int)Math.Min(Math.Min(maxFrames, PidTracker.RingCapacity), seq);
        long start = seq - take;
        for (long i = start; i < seq; i++)
        {
            int slot = (int)(i & PidTracker.RingMask);
            if (chosen.FrameQpcs[slot] < cutoff) continue;
            double ms = chosen.FrameMs[slot];
            if (ms >= 0.2 && ms <= 250.0) dest.Add(ms);
        }
    }

    public void Dispose() => Stop();
}
