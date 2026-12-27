import { useEffect, useState, useCallback, useRef, type CSSProperties, type ReactNode } from "react";
import { callable, definePlugin, toaster } from "@decky/api";
import {
  DialogButton,
  Focusable,
  PanelSection,
  PanelSectionRow,
  Router,
  SliderField,
  ToggleField,
  staticClasses,
} from "@decky/ui";
import { FaBolt, FaSlidersH, FaCog } from "react-icons/fa";
import {
  SHORTCUT_APP_TYPE,
  SHORTCUT_MIN_APPID,
  applySteamLaunchOptions,
  subscribeSteamLaunchOptions,
  type LaunchOptionsSnapshot,
} from "./lsfgLaunch";

interface PresetDef {
  id: string;
  name: string;
  splW: number;
  spptW: number;
  fpptW: number;
}

interface FanPoint {
  tempC: number;
  pct: number;
}

interface FrametimeState {
  available: boolean;
  source: string;
  fps: number;
  low1Fps: number;
  frametimeMs: number;
  fpsPerWatt: number;
}

interface AutoTdpState {
  enabled: boolean;
  targetFps: number;
  effectiveTargetFps?: number;
  lsfgAutoSync?: boolean;
  minW: number;
  maxW: number;
  perGame: boolean;
  mode: string;
  status: string;
  savedWatts: number;
}

interface ConflictState {
  detectedDaemons: string[];
  conflictDetected: boolean;
  conflictDetail: string;
  conflictCount: number;
  guardEnforcements: number;
}

interface RgbState {
  mode: string;
  colorHex: string;
  brightnessPct: number;
  sleepAnimation: boolean;
}

interface SavedGameSummary {
  appId: string;
  name: string;
  enabled: boolean;
  batSplW: number;
  acSplW: number;
}

interface LsfgState {
  installed: boolean;
  version: number;
  supportsLsfg4?: boolean;
  model?: string;
  libFound?: boolean;
  layerFound?: boolean;
  dllFound: boolean;
  wrapperReady?: boolean;
  wrapperManaged?: boolean;
  wrapperHasProfile?: boolean;
  confVersionMismatch?: boolean;
  wrapperToken?: string;
  profileName: string;
  multiplier: number;
  flowScalePct: number;
  performanceMode: boolean;
  allowFp16?: boolean;
  pacingMode?: string;
  hdrMode?: boolean;
  overridePresentMode?: boolean;
  preserveSwapchain?: boolean;
  presetId?: string;
  activeInGame?: boolean;
  issues?: string[];
}

interface FpsOverlayState {
  supported: boolean;
  level: string;
}

interface PrepareLsfgResult {
  ok: boolean;
  wrapperToken?: string;
  version?: number;
  profileName?: string;
  multiplier?: number;
  bumpedMultiplier?: boolean;
  message?: string;
}

interface StorageScanResult {
  ok: boolean;
  orphanCount: number;
  orphanShaderCount: number;
  orphanCompatCount: number;
  orphanBytes: number;
  orphanReadable: string;
  orphanShaderReadable: string;
  orphanCompatReadable: string;
  activeShaderBytes: number;
  activeShaderReadable: string;
}

interface FlatpakCheckResult {
  ok: boolean;
  supported: boolean;
  count: number;
  apps: string[];
  message?: string;
}

interface WifiPsState {
  supported: boolean;
  iface: string;
  enabled: boolean;
}

interface UpdateCheckResult {
  ok: boolean;
  currentVersion: string;
  latestVersion: string;
  hasUpdate: boolean;
  downloadUrl: string;
  message?: string;
}

interface HandheldState {
  isHandheld: boolean;
  deviceName: string;
  backend: string;
  daemonConnected: boolean;
  pluginVersion: string;
  updateAvailable: boolean;
  latestVersion: string;
  supportsScreenOff: boolean;
  screenOff: boolean;
  supportsTdp: boolean;
  splW: number;
  spptW: number;
  fpptW: number;
  splMinW: number;
  splMaxW: number;
  spptMinW: number;
  spptMaxW: number;
  fpptMinW: number;
  fpptMaxW: number;
  thermalProfile: string;
  onAcPower: boolean;
  isDocked?: boolean;
  batteryPct: number;
  batteryStatus: string;
  batteryDrawW: number;
  batteryHealthPct: number;
  batteryCycles: number;
  batteryBypass: boolean;
  energyNowWh: number;
  energyFullWh: number;
  estimatedMinutes: number;
  apuPowerW: number;
  cpuTempC: number;
  gpuTempC: number;
  gpuBusyPct: number;
  gpuClockMhz: number;
  gpuMinRangeMhz: number;
  gpuMaxRangeMhz: number;
  gpuClockMode: string;
  gpuLockedMaxMhz: number;
  vramUsedMb: number;
  vramTotalMb: number;
  cpuBoost: boolean;
  cpuEpp: string;
  smtSupported: boolean;
  smtEnabled: boolean;
  cpuThreadsTotal: number;
  cpuThreadsOnline: number;
  cpuMinRangeMhz: number;
  cpuMaxRangeMhz: number;
  cpuMaxClockMhz: number;
  fan1Rpm: number;
  fan2Rpm: number;
  supportsEcFans: boolean;
  ecFansEnabled: boolean;
  fanPreset: string;
  fanCurvePoints: FanPoint[];
  supportsChargeLimit: boolean;
  chargeLimitPct: number;
  supportsBootSound: boolean;
  bootSound: boolean;
  supportsMcuPowersave: boolean;
  mcuPowersave: boolean;
  supportsRgb: boolean;
  supportsRgbSleepAnim: boolean;
  rgb: RgbState;
  acAutoSwitch: boolean;
  dockedAutoSwitch?: boolean;
  tdpGuard: boolean;
  resumeReapply: boolean;
  resumeCount: number;
  activeGameId: string | null;
  activeGameName: string;
  gamePaused: boolean;
  lsfg: LsfgState;
  fpsOverlay?: FpsOverlayState;
  perGameEnabled: boolean;
  activeScopeLabel: string;
  activePresetId?: string;
  savedPerGameProfiles: SavedGameSummary[];
  presets: PresetDef[];
  frametime: FrametimeState;
  autoTdp: AutoTdpState;
  conflicts: ConflictState;
}

interface ActionResult {
  ok: boolean;
  message?: string;
  switched?: boolean;
}

type TabId = "power" | "tune" | "gear";

const getState = callable<[], HandheldState>("get_state");
const applyPreset = callable<[preset_id: string], ActionResult>("apply_preset");
const setTdp = callable<[spl: number, sppt?: number, fppt?: number], ActionResult>("set_tdp");
const setFanPreset = callable<[preset: string], ActionResult>("set_fan_preset");
const setCpuBoost = callable<[enabled: boolean], ActionResult>("set_cpu_boost");
const setSmt = callable<[enabled: boolean], ActionResult>("set_smt");
const setCpuMaxClock = callable<[max_mhz: number], ActionResult>("set_cpu_max_clock");
const setCpuEpp = callable<[epp: string], ActionResult>("set_cpu_epp");
const setGpuClock = callable<[min_mhz: number, max_mhz: number], ActionResult>("set_gpu_clock");
const setChargeLimit = callable<[pct: number], ActionResult>("set_charge_limit");
const setAsusToggle = callable<[attr: string, enabled: boolean], ActionResult>("set_asus_toggle");
const setAcAutoSwitch = callable<[enabled: boolean], ActionResult>("set_ac_auto_switch");
const setDockedAutoSwitch = callable<[enabled: boolean], ActionResult>("set_docked_auto_switch");
const setResumeReapply = callable<[enabled: boolean], ActionResult>("set_resume_reapply");
const onResume = callable<[], ActionResult>("on_resume");
const setRgb = callable<
  [mode?: string | null, color_hex?: string | null, brightness_pct?: number | null, sleep_animation?: boolean | null],
  ActionResult
>("set_rgb");
const setActiveGame = callable<[app_id: string | null, name: string], ActionResult>("set_active_game");
const setPerGameEnabled = callable<[app_id: string, name: string, enabled: boolean], ActionResult>("set_per_game_enabled");
const copySlotProfile = callable<[direction: string], ActionResult>("copy_slot_profile");
const deletePerGameProfile = callable<[app_id: string], ActionResult>("delete_per_game_profile");
const setAutoTdp = callable<
  [enabled: boolean, target_fps?: number, min_w?: number, max_w?: number, lsfg_auto_sync?: boolean],
  ActionResult
>("set_auto_tdp");
const setTdpGuard = callable<[enabled: boolean], ActionResult>("set_tdp_guard");
const dismissTdpConflict = callable<[], ActionResult>("dismiss_tdp_conflict");
const togglePauseGame = callable<[app_id: string, pause?: boolean | null], ActionResult>("toggle_pause_game");
const setLsfg = callable<
  [
    multiplier?: number | null,
    flow_scale_pct?: number | null,
    performance_mode?: boolean | null,
    allow_fp16?: boolean | null,
    pacing_mode?: string | null,
    hdr_mode?: boolean | null,
    override_present_mode?: boolean | null,
    preserve_swapchain?: boolean | null,
    model?: string | null
  ],
  ActionResult
>("set_lsfg");
const applyLsfgPreset = callable<[preset_id: string], ActionResult>("apply_lsfg_preset");
const repairLsfg = callable<[], ActionResult>("repair_lsfg");
const prepareLsfgGame = callable<[app_id: string, game_name?: string, enable?: boolean], PrepareLsfgResult>("prepare_lsfg_game");
const scanStorage = callable<[], StorageScanResult>("scan_storage");
const cleanStorage = callable<[mode: string], ActionResult>("clean_storage");
const checkFlatpakUpdates = callable<[], FlatpakCheckResult>("check_flatpak_updates");
const runFlatpakUpdates = callable<[], ActionResult>("run_flatpak_updates");
const setScreenOff = callable<[off: boolean], ActionResult>("set_screen_off");
const getWifiPowersave = callable<[], WifiPsState>("get_wifi_powersave");
const setWifiPowersave = callable<[enabled: boolean], ActionResult>("set_wifi_powersave");
const checkPluginUpdate = callable<[], UpdateCheckResult>("check_plugin_update");
const installPluginUpdate = callable<[], ActionResult>("install_plugin_update");
const setFpsOverlay = callable<[level: string], ActionResult>("set_fps_overlay");

const TARGET_FPS_PILLS = [30, 40, 45, 60, 90, 120];
const CHARGE_LIMIT_PILLS = [60, 80, 90, 100];
const FPS_OVERLAY_PILLS = [
  { id: "off", label: "Off" },
  { id: "fps", label: "FPS" },
  { id: "bar", label: "Bar" },
  { id: "full", label: "Full" },
];

const EPP_PILLS = [
  { id: "power", label: "Power" },
  { id: "balance_power", label: "Bal Pwr" },
  { id: "balance_performance", label: "Bal Perf" },
  { id: "performance", label: "Perf" },
];

const RGB_MODES = [
  { id: "system", label: "System" },
  { id: "off", label: "Off" },
  { id: "static", label: "Static" },
  { id: "thermal", label: "Thermal" },
  { id: "profile", label: "Profile" },
  { id: "battery", label: "Battery" },
];

const RGB_SWATCHES = [
  { hex: "#22D3EE", name: "Cyan" },
  { hex: "#A78BFA", name: "Violet" },
  { hex: "#34D399", name: "Emerald" },
  { hex: "#F59E0B", name: "Amber" },
  { hex: "#FB7185", name: "Rose" },
  { hex: "#F8FAFC", name: "White" },
];

const PRESET_ACCENTS: Record<string, { color: string; sub: string }> = {
  silent: { color: "#38BDF8", sub: "Whisper" },
  balanced: { color: "#34D399", sub: "Sweet Spot" },
  performance: { color: "#A78BFA", sub: "High FPS" },
  turbo: { color: "#F59E0B", sub: "Unchained" },
};

const QAM_STYLES = `
.el-root {
  width: 100%;
  max-width: 100%;
  box-sizing: border-box;
  overflow-x: hidden;
}
.el-root *, .el-root *::before, .el-root *::after {
  box-sizing: border-box;
}
.el-root button.el-btn:focus,
.el-root button.el-btn.gpfocus,
.el-root .el-btn:focus,
.el-root .el-btn.gpfocus {
  outline: 2px solid #38BDF8 !important;
  outline-offset: 0px !important;
  background: #162B45 !important;
  color: #F8FAFC !important;
}
`;

function clampVal(v: number, lo: number, hi: number): number {
  const safeHi = Math.max(lo, hi);
  return Math.max(lo, Math.min(safeHi, v));
}

function fmtRuntime(mins: number): string {
  if (!mins || mins <= 0) return "--";
  const h = Math.floor(mins / 60);
  const m = mins % 60;
  return `${h}h ${m < 10 ? "0" : ""}${m}m`;
}

function fmtFanShort(rpm1: number, rpm2: number): string {
  const avg = rpm1 > 0 && rpm2 > 0 ? Math.round((rpm1 + rpm2) / 2) : Math.max(rpm1, rpm2);
  if (avg <= 0) return "0";
  return avg >= 1000 ? `${(avg / 1000).toFixed(1)}k` : `${avg}`;
}

interface LsfgTargetApp {
  appId: string;
  numId: number;
  name: string;
  isShortcut: boolean;
  isRunning: boolean;
}

function getRunningSteamApp(): { appId: string | null; name: string } {
  try {
    const app = Router.MainRunningApp;
    const rawId = app && app.appid ? String(app.appid).trim() : "";
    if (rawId && rawId !== "0") {
      return { appId: rawId, name: app.display_name || `App ${rawId}` };
    }
  } catch {
    // Running outside SteamOS router context
  }
  return { appId: null, name: "" };
}

function getLsfgTargetApp(): LsfgTargetApp | null {
  try {
    const running = Router.MainRunningApp;
    if (running && running.appid) {
      const numId = Number(running.appid);
      if (Number.isSafeInteger(numId) && numId > 0) {
        return {
          appId: String(numId),
          numId,
          name: running.display_name || `App ${numId}`,
          isShortcut: running.app_type === SHORTCUT_APP_TYPE || numId >= SHORTCUT_MIN_APPID,
          isRunning: true,
        };
      }
    }
    const pathname = Router.WindowStore?.GamepadUIMainWindowInstance?.m_locationPathname || "";
    const match = /\/library\/app\/(\d+)/.exec(pathname);
    if (match) {
      const numId = Number(match[1]);
      if (Number.isSafeInteger(numId) && numId > 0) {
        const overview = (
          globalThis as unknown as {
            appStore?: { GetAppOverviewByAppID?: (id: number) => { display_name?: string; app_type?: number } | null };
          }
        ).appStore?.GetAppOverviewByAppID?.(numId);
        return {
          appId: String(numId),
          numId,
          name: overview?.display_name || `App ${numId}`,
          isShortcut: overview?.app_type === SHORTCUT_APP_TYPE || numId >= SHORTCUT_MIN_APPID,
          isRunning: false,
        };
      }
    }
  } catch {
    // Running outside SteamOS router context
  }
  return null;
}

function TileGrid({ cols, gap = 5, children }: { cols: number; gap?: number; children: ReactNode }) {
  return (
    <Focusable
      style={{
        display: "grid",
        gridTemplateColumns: `repeat(${cols}, minmax(0, 1fr))`,
        gap: `${gap}px`,
        width: "100%",
        maxWidth: "100%",
        boxSizing: "border-box",
        margin: 0,
        padding: "2px 1px",
      }}
      flow-children="horizontal"
    >
      {children}
    </Focusable>
  );
}

function TileBtn({
  active = false,
  disabled = false,
  variant = "default",
  accentColor,
  compact = false,
  tall = false,
  row = false,
  onClick,
  style,
  children,
}: {
  active?: boolean;
  disabled?: boolean;
  variant?: "default" | "warn" | "danger";
  accentColor?: string;
  compact?: boolean;
  tall?: boolean;
  row?: boolean;
  onClick: () => void;
  style?: CSSProperties;
  children: ReactNode;
}) {
  let bg = "#0F172A";
  let border = "#1E2D44";
  let fg = "#CBD5E1";

  if (variant === "warn") {
    bg = "#2B1D0A";
    border = "#F59E0B";
    fg = "#FDE68A";
  } else if (variant === "danger") {
    bg = "#2C1018";
    border = "#FB7185";
    fg = "#FDA4AF";
  } else if (active) {
    bg = "#0C2538";
    border = accentColor || "#22D3EE";
    fg = accentColor || "#22D3EE";
  }

  return (
    <DialogButton
      className="el-btn"
      disabled={disabled}
      onClick={() => {
        if (!disabled) onClick();
      }}
      style={{
        minWidth: 0,
        width: "100%",
        maxWidth: "100%",
        margin: 0,
        padding: row ? "6px 8px" : compact ? "5px 4px" : tall ? "5px 4px" : "6px 4px",
        minHeight: tall ? "40px" : compact ? "32px" : "28px",
        lineHeight: 1.18,
        fontSize: compact ? "10.5px" : "11px",
        fontWeight: active || variant === "warn" ? 700 : 500,
        overflow: "hidden",
        textOverflow: "ellipsis",
        whiteSpace: "nowrap",
        borderRadius: compact ? "6px" : "7px",
        border: `1px solid ${border}`,
        background: bg,
        color: fg,
        opacity: disabled ? 0.5 : 1,
        display: "flex",
        flexDirection: row || compact ? "row" : "column",
        alignItems: "center",
        justifyContent: row ? "space-between" : "center",
        gap: row ? "6px" : compact ? "4px" : "1px",
        boxSizing: "border-box",
        ...style,
      }}
    >
      {children}
    </DialogButton>
  );
}

const CARD_STYLE: CSSProperties = {
  width: "100%",
  maxWidth: "100%",
  background: "#0B1322",
  border: "1px solid #1C2E4A",
  borderRadius: "9px",
  padding: "8px 9px",
  overflow: "hidden",
  boxSizing: "border-box",
};

const KPI_STYLE: CSSProperties = {
  background: "#070E1A",
  border: "1px solid #16243B",
  borderRadius: "6px",
  padding: "4px 3px",
  textAlign: "center",
  minWidth: 0,
  overflow: "hidden",
};

function FanCurveSvg({ points, currentTempC, enabled }: { points: FanPoint[]; currentTempC: number; enabled: boolean }) {
  const w = 236;
  const h = 68;
  const padL = 22;
  const padR = 6;
  const padT = 6;
  const padB = 14;
  const plotW = w - padL - padR;
  const plotH = h - padT - padB;

  const toX = (t: number) => padL + ((Math.max(30, Math.min(95, t)) - 30) / 65) * plotW;
  const toY = (p: number) => padT + (1 - Math.max(0, Math.min(100, p)) / 100) * plotH;

  const safePts = points && points.length >= 2 ? points : [
    { tempC: 35, pct: 10 },
    { tempC: 65, pct: 45 },
    { tempC: 90, pct: 100 },
  ];
  const poly = safePts.map((pt) => `${toX(pt.tempC).toFixed(1)},${toY(pt.pct).toFixed(1)}`).join(" ");
  const area = `${toX(safePts[0].tempC).toFixed(1)},${(padT + plotH).toFixed(1)} ${poly} ${toX(safePts[safePts.length - 1].tempC).toFixed(1)},${(padT + plotH).toFixed(1)}`;

  let dotPct = safePts[0].pct;
  const clampedT = Math.max(30, Math.min(95, currentTempC || 50));
  for (let i = 0; i < safePts.length - 1; i++) {
    const a = safePts[i];
    const b = safePts[i + 1];
    if (clampedT >= a.tempC && clampedT <= b.tempC) {
      const span = Math.max(1, b.tempC - a.tempC);
      dotPct = a.pct + ((clampedT - a.tempC) / span) * (b.pct - a.pct);
      break;
    } else if (clampedT > b.tempC) {
      dotPct = b.pct;
    }
  }

  const strokeColor = enabled ? "#C4B5FD" : "#64748B";

  return (
    <svg
      viewBox={`0 0 ${w} ${h}`}
      style={{
        width: "100%",
        height: "68px",
        display: "block",
        background: "#070E1A",
        borderRadius: "7px",
        border: "1px solid #16243B",
      }}
    >
      {[0, 50, 100].map((pct) => (
        <g key={pct}>
          <line x1={padL} y1={toY(pct)} x2={w - padR} y2={toY(pct)} stroke="#16243B" strokeWidth="1" />
          <text x={padL - 3} y={toY(pct) + 3} fontSize="7.5" fill="#64748B" textAnchor="end">
            {pct}
          </text>
        </g>
      ))}
      {[30, 60, 90].map((t) => (
        <text key={t} x={toX(t)} y={h - 3} fontSize="7.5" fill="#64748B" textAnchor="middle">
          {t}°
        </text>
      ))}
      <polygon points={area} fill={enabled ? "rgba(196,181,253,0.14)" : "rgba(100,116,139,0.10)"} />
      <polyline points={poly} fill="none" stroke={strokeColor} strokeWidth="2" strokeLinejoin="round" />
      {safePts.map((pt, i) => (
        <circle key={i} cx={toX(pt.tempC)} cy={toY(pt.pct)} r="2" fill={strokeColor} />
      ))}
      {currentTempC > 0 && (
        <circle cx={toX(clampedT)} cy={toY(dotPct)} r="4.2" fill="#34D399" stroke="#FFFFFF" strokeWidth="1.2" />
      )}
    </svg>
  );
}

function Content() {
  const [st, setSt] = useState<HandheldState | null>(null);
  const [tab, setTab] = useState<TabId>("power");
  const [showAdvancedTdp, setShowAdvancedTdp] = useState(false);
  const [showLsfgAdvanced, setShowLsfgAdvanced] = useState(false);
  const [showStorage, setShowStorage] = useState(false);
  const [showFlatpak, setShowFlatpak] = useState(false);

  const [splDraft, setSplDraft] = useState<number>(17);
  const [spptDraft, setSpptDraft] = useState<number>(22);
  const [fpptDraft, setFpptDraft] = useState<number>(25);
  const [autoMinDraft, setAutoMinDraft] = useState<number>(8);
  const [autoMaxDraft, setAutoMaxDraft] = useState<number>(25);
  const [cpuCapDraft, setCpuCapDraft] = useState<number>(3200);
  const [gpuPinDraft, setGpuPinDraft] = useState<number>(1600);
  const [lsfgFlowDraft, setLsfgFlowDraft] = useState<number>(80);
  const [rgbBrightDraft, setRgbBrightDraft] = useState<number>(50);
  const [storageScan, setStorageScan] = useState<StorageScanResult | null>(null);
  const [storageBusy, setStorageBusy] = useState<boolean>(false);
  const [flatpakState, setFlatpakState] = useState<FlatpakCheckResult | null>(null);
  const [flatpakBusy, setFlatpakBusy] = useState<boolean>(false);
  const [wifiPs, setWifiPs] = useState<WifiPsState | null>(null);
  const [updateBusy, setUpdateBusy] = useState<boolean>(false);
  const [lsfgSnap, setLsfgSnap] = useState<LaunchOptionsSnapshot | null>(null);
  const [lsfgBusy, setLsfgBusy] = useState<boolean>(false);
  const [statusFlash, setStatusFlash] = useState<string>("");

  const mountedRef = useRef<boolean>(true);
  const slidingUntilRef = useRef<number>(0);
  const lastErrToastRef = useRef<{ msg: string; ts: number }>({ msg: "", ts: 0 });
  const statusTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const tdpTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const autoTdpTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const gpuTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const cpuCapTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const lsfgTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const rgbTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const stateEpochRef = useRef<number>(0);
  const actionSeqByKeyRef = useRef<Map<string, number>>(new Map());
  const activePatchesRef = useRef<Map<string, { patch: (s: HandheldState) => HandheldState; until: number }>>(new Map());

  const flashStatus = useCallback((msg: string) => {
    setStatusFlash(msg);
    if (statusTimerRef.current) clearTimeout(statusTimerRef.current);
    statusTimerRef.current = setTimeout(() => {
      if (mountedRef.current) setStatusFlash("");
    }, 2200);
  }, []);

  const showError = useCallback((msg: string) => {
    const now = Date.now();
    if (lastErrToastRef.current.msg !== msg || now - lastErrToastRef.current.ts > 10000) {
      lastErrToastRef.current = { msg, ts: now };
      toaster.toast({ title: "Electron Error", body: msg });
    }
  }, []);

  const refresh = useCallback(async (forceSyncSliders = false) => {
    const startEpoch = stateEpochRef.current;
    try {
      const next = await getState();
      if (!mountedRef.current) return;
      if (!forceSyncSliders && startEpoch !== stateEpochRef.current) return;
      const now = Date.now();
      let merged = next;
      for (const [k, entry] of activePatchesRef.current.entries()) {
        if (now >= entry.until) {
          activePatchesRef.current.delete(k);
        } else {
          merged = entry.patch(merged);
        }
      }
      setSt(merged);
      if (forceSyncSliders || Date.now() > slidingUntilRef.current) {
        setSplDraft(merged.splW);
        setSpptDraft(merged.spptW);
        setFpptDraft(merged.fpptW);
        if (merged.autoTdp) {
          setAutoMinDraft(merged.autoTdp.minW);
          setAutoMaxDraft(merged.autoTdp.maxW);
        }
        if (merged.cpuMaxClockMhz > 0) setCpuCapDraft(merged.cpuMaxClockMhz);
        if (merged.gpuClockMode === "manual" && merged.gpuLockedMaxMhz > 0) {
          setGpuPinDraft(merged.gpuLockedMaxMhz);
        }
        if (merged.lsfg?.installed) setLsfgFlowDraft(merged.lsfg.flowScalePct);
        if (merged.rgb) setRgbBrightDraft(merged.rgb.brightnessPct);
      }
    } catch {
      // Ignore transient bridge errors
    }
  }, []);

  useEffect(() => {
    mountedRef.current = true;
    const running = getRunningSteamApp();
    setActiveGame(running.appId, running.name).catch(() => {});
    refresh(true);
    const id = setInterval(() => refresh(false), 1500);
    return () => {
      mountedRef.current = false;
      clearInterval(id);
      if (tdpTimerRef.current) clearTimeout(tdpTimerRef.current);
      if (autoTdpTimerRef.current) clearTimeout(autoTdpTimerRef.current);
      if (gpuTimerRef.current) clearTimeout(gpuTimerRef.current);
      if (cpuCapTimerRef.current) clearTimeout(cpuCapTimerRef.current);
      if (lsfgTimerRef.current) clearTimeout(lsfgTimerRef.current);
      if (rgbTimerRef.current) clearTimeout(rgbTimerRef.current);
      if (statusTimerRef.current) clearTimeout(statusTimerRef.current);
    };
  }, [refresh]);

  const scheduleAutoTdpRange = (targetFps: number, minW: number, maxW: number) => {
    if (minW === autoMinDraft && maxW === autoMaxDraft) return;
    slidingUntilRef.current = Date.now() + 900;
    setAutoMinDraft(minW);
    setAutoMaxDraft(maxW);
    if (autoTdpTimerRef.current) clearTimeout(autoTdpTimerRef.current);
    autoTdpTimerRef.current = setTimeout(async () => {
      await setAutoTdp(true, targetFps, minW, maxW);
      refresh(true);
    }, 220);
  };

  const scheduleTdpWrite = (spl: number, sppt: number, fppt: number) => {
    if (spl === splDraft && sppt === spptDraft && fppt === fpptDraft) return;
    slidingUntilRef.current = Date.now() + 900;
    setSplDraft(spl);
    setSpptDraft(sppt);
    setFpptDraft(fppt);
    if (tdpTimerRef.current) clearTimeout(tdpTimerRef.current);
    tdpTimerRef.current = setTimeout(async () => {
      await setTdp(spl, sppt, fppt);
      refresh(true);
    }, 220);
  };

  const scheduleGpuPin = (mhz: number) => {
    if (mhz === gpuPinDraft) return;
    slidingUntilRef.current = Date.now() + 900;
    setGpuPinDraft(mhz);
    if (gpuTimerRef.current) clearTimeout(gpuTimerRef.current);
    gpuTimerRef.current = setTimeout(async () => {
      await setGpuClock(mhz, mhz);
      refresh(true);
    }, 220);
  };

  const scheduleCpuCapWrite = (mhz: number) => {
    if (mhz === cpuCapDraft) return;
    slidingUntilRef.current = Date.now() + 900;
    setCpuCapDraft(mhz);
    if (cpuCapTimerRef.current) clearTimeout(cpuCapTimerRef.current);
    cpuCapTimerRef.current = setTimeout(async () => {
      await setCpuMaxClock(mhz);
      refresh(true);
    }, 220);
  };

  const scheduleRgbBright = (pct: number) => {
    if (pct === rgbBrightDraft) return;
    slidingUntilRef.current = Date.now() + 900;
    setRgbBrightDraft(pct);
    if (rgbTimerRef.current) clearTimeout(rgbTimerRef.current);
    rgbTimerRef.current = setTimeout(async () => {
      await setRgb(null, null, pct, null);
      refresh(true);
    }, 180);
  };

  const scheduleLsfgFlow = (pct: number) => {
    if (pct === lsfgFlowDraft) return;
    slidingUntilRef.current = Date.now() + 900;
    setLsfgFlowDraft(pct);
    if (lsfgTimerRef.current) clearTimeout(lsfgTimerRef.current);
    lsfgTimerRef.current = setTimeout(async () => {
      await setLsfg(null, pct, null);
      refresh(true);
    }, 220);
  };

  useEffect(() => {
    if (tab === "gear" && wifiPs === null) {
      getWifiPowersave()
        .then((w) => {
          if (mountedRef.current) setWifiPs(w);
        })
        .catch(() => {});
    }
  }, [tab, wifiPs]);

  const lsfgTarget = getLsfgTargetApp();
  const lsfgTargetId = lsfgTarget?.numId ?? 0;
  const lsfgTargetShortcut = lsfgTarget?.isShortcut ?? false;
  const lsfgInstalled = Boolean(st?.lsfg?.installed);

  useEffect(() => {
    if (!lsfgInstalled || lsfgTargetId <= 0) {
      setLsfgSnap(null);
      return undefined;
    }
    setLsfgSnap(null);
    return subscribeSteamLaunchOptions(lsfgTargetId, lsfgTargetShortcut, (snap) => {
      if (mountedRef.current) setLsfgSnap(snap);
    });
  }, [lsfgInstalled, lsfgTargetId, lsfgTargetShortcut]);

  const handleOneTapLsfg = async (target: LsfgTargetApp, wantEnable: boolean) => {
    if (lsfgBusy) return;
    setLsfgBusy(true);
    try {
      const displayName = lsfgSnap?.displayName || target.name;
      const prep = await prepareLsfgGame(target.appId, displayName, wantEnable);
      if (!prep.ok) {
        notify({ ok: false, message: prep.message || "LSFG preflight check failed" });
        return;
      }
      const wrapperToken = prep.wrapperToken || st?.lsfg?.wrapperToken || "~/lsfg";
      const applied = await applySteamLaunchOptions(
        target.numId,
        lsfgSnap?.isShortcut ?? target.isShortcut,
        wrapperToken,
        wantEnable
      );
      if (!applied.ok) {
        if (wantEnable && (prep.version || 0) === 2) {
          await prepareLsfgGame(target.appId, displayName, false).catch(() => {});
        }
        notify({ ok: false, message: applied.message || "Failed to update Steam launch options" });
        return;
      }
      if (mountedRef.current) {
        setLsfgSnap({
          appId: target.numId,
          isShortcut: applied.isShortcut,
          displayName,
          options: applied.options,
          enabled: wantEnable,
        });
      }
      if (wantEnable) {
        const mult = prep.multiplier || st?.lsfg?.multiplier || 2;
        notify({
          ok: true,
          message: target.isRunning
            ? `LSFG ${mult}× ON (${displayName}) · relaunch game`
            : `LSFG ${mult}× ready (${displayName}) · press Play`,
        });
      } else {
        notify({
          ok: true,
          message: target.isRunning
            ? `LSFG OFF (${displayName}) · relaunch game`
            : `LSFG removed from ${displayName}`,
        });
      }
    } catch (e) {
      notify({ ok: false, message: String(e) });
    } finally {
      if (mountedRef.current) setLsfgBusy(false);
    }
  };

  const runOptimistic = async (
    key: string,
    patch: (s: HandheldState) => HandheldState,
    action: () => Promise<ActionResult>,
    opts?: { refreshAfter?: boolean; holdMs?: number }
  ) => {
    const seq = (actionSeqByKeyRef.current.get(key) || 0) + 1;
    actionSeqByKeyRef.current.set(key, seq);
    stateEpochRef.current += 1;
    activePatchesRef.current.set(key, { patch, until: Date.now() + (opts?.holdMs ?? 3000) });
    setSt((prev) => (prev ? patch(prev) : prev));
    try {
      const res = await action();
      if (!mountedRef.current || actionSeqByKeyRef.current.get(key) !== seq) return;
      if (!res?.ok) {
        activePatchesRef.current.delete(key);
        stateEpochRef.current += 1;
        if (res?.message) showError(res.message);
        refresh(true);
        return;
      }
      // Do NOT hijack/flash the Global card on instant button/toggle clicks — the control itself
      // already provides immediate visual feedback. Only refresh secondary telemetry when needed.
      if (opts?.refreshAfter) {
        stateEpochRef.current += 1;
        const fresh = await getState().catch(() => null);
        if (!mountedRef.current || actionSeqByKeyRef.current.get(key) !== seq) return;
        activePatchesRef.current.delete(key);
        if (fresh) {
          const now = Date.now();
          let merged = fresh;
          for (const [k, entry] of activePatchesRef.current.entries()) {
            if (now >= entry.until) activePatchesRef.current.delete(k);
            else merged = entry.patch(merged);
          }
          setSt(merged);
        }
      } else {
        activePatchesRef.current.set(key, { patch, until: Date.now() + 900 });
        stateEpochRef.current += 1;
      }
    } catch (e) {
      if (!mountedRef.current || actionSeqByKeyRef.current.get(key) !== seq) return;
      activePatchesRef.current.delete(key);
      stateEpochRef.current += 1;
      showError(String(e));
      refresh(true);
    }
  };

  const notify = (res: ActionResult) => {
    if (res?.message) {
      if (!res.ok) showError(res.message);
      else flashStatus(res.message);
    }
    refresh(true);
  };

  if (!st) {
    return (
      <div className="el-root">
        <style>{QAM_STYLES}</style>
        <PanelSection title="Electron Handheld">
          <PanelSectionRow>
            <div style={{ fontSize: "11.5px", color: "#94A3B8" }}>Connecting to handheld hardware sensors...</div>
          </PanelSectionRow>
        </PanelSection>
      </div>
    );
  }

  const running = getRunningSteamApp();
  const activeGameId = running.appId || st.activeGameId;
  const activeGameName = running.name || st.activeGameName || (activeGameId ? `App ${activeGameId}` : "");
  const totalW = !st.onAcPower && st.batteryDrawW > 0 ? st.batteryDrawW : Math.max(6, st.apuPowerW + 8.5);
  const peakTemp = Math.max(st.cpuTempC, st.gpuTempC);
  // Anchor slider runtime estimate to the handheld's real measured non-APU system overhead
  // (screen, RAM, Wi-Fi, fans, VRM) so it stays consistent with the Global battery card!
  const measuredOverheadW =
    !st.onAcPower && st.batteryDrawW >= 1.5
      ? Math.max(4.5, Math.min(22, st.batteryDrawW - st.apuPowerW))
      : 8.5;
  const estMinsAtDraft =
    st.energyNowWh > 0
      ? !st.onAcPower && st.estimatedMinutes > 0 && splDraft === st.splW
        ? st.estimatedMinutes
        : Math.min(999, Math.round((st.energyNowWh / Math.max(6, splDraft + measuredOverheadW)) * 60))
      : 0;
  const isCharging = st.onAcPower && st.batteryStatus.toLowerCase() === "charging";
  const batBadgeText = st.batteryBypass
    ? `${st.batteryPct}% • Bypass`
    : isCharging
    ? `${st.batteryPct}% • ⚡${st.batteryDrawW > 0 ? `+${st.batteryDrawW.toFixed(0)}W` : "Chg"}`
    : `${st.batteryPct}% • ${fmtRuntime(st.estimatedMinutes)}`;

  const cpuSliderMin = Math.max(1200, st.cpuMinRangeMhz);
  const cpuSliderMax = Math.max(cpuSliderMin + 100, st.cpuMaxRangeMhz);
  const gpuSliderMin = st.gpuMinRangeMhz;
  const gpuSliderMax = Math.max(gpuSliderMin + 100, st.gpuMaxRangeMhz);
  const gpuPinned = st.gpuClockMode === "manual" && st.gpuLockedMaxMhz > 0;

  return (
    <div className="el-root">
      <style>{QAM_STYLES}</style>

      {/* Pinned Compact Telemetry Header + 3-Tab Bar */}
      <PanelSection>
        <PanelSectionRow>
          <div style={CARD_STYLE}>
            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: "4px", marginBottom: "6px" }}>
              <span
                style={{
                  display: "inline-block",
                  fontSize: "9.5px",
                  fontWeight: 600,
                  padding: "2px 6px",
                  borderRadius: "999px",
                  maxWidth: "58%",
                  overflow: "hidden",
                  textOverflow: "ellipsis",
                  whiteSpace: "nowrap",
                  background: st.perGameEnabled ? "#1D1538" : "#0D2436",
                  color: st.perGameEnabled ? "#C4B5FD" : "#22D3EE",
                  border: `1px solid ${st.perGameEnabled ? "#6D28D9" : "#164E63"}`,
                }}
              >
                {st.activeScopeLabel}
              </span>
              <span
                style={{
                  fontSize: "10px",
                  fontWeight: 700,
                  color: st.batteryPct <= 20 && !st.onAcPower ? "#FB7185" : isCharging ? "#38BDF8" : "#34D399",
                  whiteSpace: "nowrap",
                  flexShrink: 0,
                }}
              >
                {batBadgeText}
              </span>
            </div>

            <div style={{ display: "grid", gridTemplateColumns: "repeat(4, minmax(0, 1fr))", gap: "4px", width: "100%" }}>
              <div style={KPI_STYLE}>
                <div style={{ fontSize: "8.5px", color: "#64748B", textTransform: "uppercase" }}>APU</div>
                <div style={{ fontSize: "11px", fontWeight: 700, color: "#22D3EE", whiteSpace: "nowrap" }}>{st.apuPowerW.toFixed(1)}W</div>
              </div>
              <div style={KPI_STYLE}>
                <div style={{ fontSize: "8.5px", color: "#64748B", textTransform: "uppercase" }}>SYS</div>
                <div style={{ fontSize: "11px", fontWeight: 700, color: "#F8FAFC", whiteSpace: "nowrap" }}>{totalW.toFixed(0)}W</div>
              </div>
              <div style={KPI_STYLE}>
                <div style={{ fontSize: "8.5px", color: "#64748B", textTransform: "uppercase" }}>TEMP</div>
                <div
                  style={{
                    fontSize: "11px",
                    fontWeight: 700,
                    color: peakTemp >= 82 ? "#FB7185" : peakTemp >= 72 ? "#F59E0B" : "#34D399",
                    whiteSpace: "nowrap",
                  }}
                >
                  {peakTemp > 0 ? `${peakTemp}°C` : "--"}
                </div>
              </div>
              <div style={KPI_STYLE}>
                <div style={{ fontSize: "8.5px", color: "#64748B", textTransform: "uppercase" }}>FAN</div>
                <div style={{ fontSize: "11px", fontWeight: 700, color: "#C4B5FD", whiteSpace: "nowrap" }}>
                  {fmtFanShort(st.fan1Rpm, st.fan2Rpm)}
                </div>
              </div>
            </div>

            {(st.frametime?.available || st.autoTdp?.enabled || statusFlash) && (
              <div
                style={{
                  marginTop: "5px",
                  paddingTop: "5px",
                  borderTop: "1px solid #16243B",
                  display: "flex",
                  justifyContent: "space-between",
                  alignItems: "center",
                  gap: "4px",
                  fontSize: "10px",
                  color: "#CBD5E1",
                }}
              >
                {statusFlash ? (
                  <span style={{ fontWeight: 600, color: "#34D399", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
                    ✓ {statusFlash}
                  </span>
                ) : st.frametime?.available ? (
                  <>
                    <span style={{ whiteSpace: "nowrap", overflow: "hidden", textOverflow: "ellipsis" }}>
                      <strong style={{ color: "#34D399" }}>{st.frametime.fps.toFixed(0)} FPS</strong>
                      {st.frametime.low1Fps > 0 ? ` (${st.frametime.low1Fps.toFixed(0)} 1%)` : ""}
                    </span>
                    <span style={{ whiteSpace: "nowrap", fontWeight: 700, color: "#22D3EE", flexShrink: 0 }}>
                      {`${st.frametime.fpsPerWatt.toFixed(2)} FPS/W`}
                    </span>
                  </>
                ) : (
                  <>
                    <span style={{ color: "#94A3B8", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
                      {st.autoTdp.status}
                    </span>
                    <span style={{ whiteSpace: "nowrap", fontWeight: 700, color: "#22D3EE", flexShrink: 0 }}>
                      {`${st.splW}W cap`}
                    </span>
                  </>
                )}
              </div>
            )}
          </div>
        </PanelSectionRow>

        {st.updateAvailable && (
          <PanelSectionRow>
            <TileGrid cols={1}>
              <TileBtn
                active
                disabled={updateBusy}
                accentColor="#34D399"
                onClick={async () => {
                  setUpdateBusy(true);
                  try {
                    notify(await installPluginUpdate());
                  } finally {
                    if (mountedRef.current) setUpdateBusy(false);
                  }
                }}
              >
                {updateBusy ? `Updating to v${st.latestVersion}...` : `⬆ Update Electron → v${st.latestVersion}`}
              </TileBtn>
            </TileGrid>
          </PanelSectionRow>
        )}

        {st.conflicts?.conflictDetected && !st.tdpGuard && (
          <PanelSectionRow>
            <div style={{ ...CARD_STYLE, background: "#261908", borderColor: "#F59E0B", color: "#FDE68A", fontSize: "10.5px" }}>
              <div style={{ fontWeight: 700, marginBottom: "3px" }}>⚠ External TDP Overwrite</div>
              <div style={{ marginBottom: "6px", lineHeight: 1.3 }}>{st.conflicts.conflictDetail}</div>
              <TileGrid cols={2}>
                <TileBtn active onClick={async () => notify(await setTdpGuard(true))}>
                  Enable Guard
                </TileBtn>
                <TileBtn onClick={async () => notify(await dismissTdpConflict())}>
                  Dismiss
                </TileBtn>
              </TileGrid>
            </div>
          </PanelSectionRow>
        )}

        {/* 3-Tab Segmented Navigation */}
        <PanelSectionRow>
          <TileGrid cols={3}>
            <TileBtn compact active={tab === "power"} onClick={() => setTab("power")}>
              <FaBolt size={10} />
              <span>Power</span>
            </TileBtn>
            <TileBtn compact active={tab === "tune"} onClick={() => setTab("tune")}>
              <FaSlidersH size={10} />
              <span>Tune</span>
            </TileBtn>
            <TileBtn compact active={tab === "gear"} onClick={() => setTab("gear")}>
              <FaCog size={10} />
              <span>Gear</span>
            </TileBtn>
          </TileGrid>
        </PanelSectionRow>
      </PanelSection>

      {/* ==================== TAB 1: POWER & AUTOTDP ==================== */}
      {tab === "power" && (
        <>
          {st.fpsOverlay?.supported && (
            <PanelSection>
              <PanelSectionRow>
                <div style={{ width: "100%" }}>
                  <div style={{ fontSize: "10px", fontWeight: 600, color: "#94A3B8", marginBottom: "4px", textTransform: "uppercase", letterSpacing: "0.04em" }}>
                    FPS Overlay
                  </div>
                  <TileGrid cols={4}>
                    {FPS_OVERLAY_PILLS.map((ov) => (
                      <TileBtn
                        key={ov.id}
                        compact
                        active={(st.fpsOverlay?.level || "off") === ov.id}
                        accentColor={ov.id === "off" ? "#64748B" : "#34D399"}
                        onClick={() =>
                          runOptimistic(
                            "fpsOverlay",
                            (s) => ({ ...s, fpsOverlay: { supported: s.fpsOverlay?.supported ?? true, level: ov.id } }),
                            () => setFpsOverlay(ov.id)
                          )
                        }
                      >
                        {ov.label}
                      </TileBtn>
                    ))}
                  </TileGrid>
                </div>
              </PanelSectionRow>
            </PanelSection>
          )}

          <PanelSection title="Power Profiles">
            <PanelSectionRow>
              <TileGrid cols={2}>
                {st.presets.map((p) => {
                  const active =
                    !st.autoTdp?.enabled &&
                    (st.activePresetId === p.id
                      ? Math.abs(st.splW - p.splW) <= 1
                      : st.splW === p.splW);
                  const meta = PRESET_ACCENTS[p.id] || { color: "#22D3EE", sub: "" };
                  return (
                    <TileBtn
                      key={p.id}
                      tall
                      active={active}
                      accentColor={meta.color}
                      onClick={() => {
                        slidingUntilRef.current = Date.now() + 900;
                        setSplDraft(p.splW);
                        setSpptDraft(p.spptW);
                        setFpptDraft(p.fpptW);
                        runOptimistic(
                          "preset",
                          (s) => ({
                            ...s,
                            activePresetId: p.id,
                            splW: p.splW,
                            spptW: p.spptW,
                            fpptW: p.fpptW,
                            autoTdp: s.autoTdp ? { ...s.autoTdp, enabled: false } : s.autoTdp,
                          }),
                          () => applyPreset(p.id),
                          { refreshAfter: true }
                        );
                      }}
                    >
                      <span style={{ fontSize: "11px", fontWeight: 700, color: active ? meta.color : "#F8FAFC" }}>
                        {p.name} • {p.splW}W
                      </span>
                      <span style={{ fontSize: "9.5px", color: "#94A3B8" }}>{meta.sub}</span>
                    </TileBtn>
                  );
                })}
              </TileGrid>
            </PanelSectionRow>

            <PanelSectionRow>
              <SliderField
                label={`Sustained TDP (SPL): ${splDraft}W`}
                description={estMinsAtDraft > 0 ? `Est. ~${fmtRuntime(estMinsAtDraft)} on battery at ${splDraft}W` : undefined}
                value={clampVal(splDraft, st.splMinW, st.splMaxW)}
                min={st.splMinW}
                max={Math.max(st.splMinW + 1, st.splMaxW)}
                step={1}
                showValue={false}
                onChange={(v) => {
                  const nextSppt = Math.max(st.spptMinW, v, spptDraft);
                  const nextFppt = Math.max(st.fpptMinW, nextSppt, fpptDraft);
                  scheduleTdpWrite(v, Math.min(st.spptMaxW, nextSppt), Math.min(st.fpptMaxW, nextFppt));
                }}
              />
            </PanelSectionRow>
          </PanelSection>

          {activeGameId && (
            <PanelSection title={activeGameName}>
              <PanelSectionRow>
                <TileGrid cols={st.lsfg?.installed && lsfgTarget ? 2 : 1}>
                  <TileBtn
                    variant={st.gamePaused ? "warn" : "default"}
                    onClick={() => {
                      const nextPaused = !st.gamePaused;
                      runOptimistic(
                        "pause",
                        (s) => ({ ...s, gamePaused: nextPaused }),
                        () => togglePauseGame(activeGameId, nextPaused)
                      );
                    }}
                  >
                    {st.gamePaused ? "▶ Resume" : "⏸ Freeze"}
                  </TileBtn>
                  {st.lsfg?.installed && lsfgTarget && (
                    <TileBtn
                      active={Boolean(lsfgSnap?.enabled)}
                      disabled={lsfgBusy}
                      accentColor="#34D399"
                      onClick={() => handleOneTapLsfg(lsfgTarget, !lsfgSnap?.enabled)}
                    >
                      {lsfgBusy
                        ? "LSFG..."
                        : st.lsfg.activeInGame && st.lsfg.multiplier >= 2
                        ? `● LIVE ${st.lsfg.multiplier}×`
                        : lsfgSnap?.enabled
                        ? `✓ LSFG ${Math.max(2, st.lsfg.multiplier)}×`
                        : "⚡ 1-Tap LSFG"}
                    </TileBtn>
                  )}
                </TileGrid>
              </PanelSectionRow>
              <PanelSectionRow>
                <ToggleField
                  label="Per-Game Profile"
                  description="Saves separate Battery, AC & AutoTDP for this game"
                  checked={Boolean(st.perGameEnabled)}
                  onChange={(v) => {
                    const nextVal = typeof v === "boolean" ? v : !st.perGameEnabled;
                    if (nextVal === Boolean(st.perGameEnabled)) return;
                    const pwrTag = st.isDocked && st.dockedAutoSwitch !== false ? "DOCK" : st.onAcPower ? "AC" : "BAT";
                    runOptimistic(
                      "perGame",
                      (s) => ({
                        ...s,
                        perGameEnabled: nextVal,
                        activeScopeLabel: nextVal ? `${activeGameName} • ${pwrTag}` : `Global • ${pwrTag}`,
                      }),
                      () => setPerGameEnabled(activeGameId, activeGameName, nextVal),
                      { refreshAfter: true }
                    );
                  }}
                />
              </PanelSectionRow>
              {st.perGameEnabled && (
                <PanelSectionRow>
                  <TileGrid cols={2}>
                    <TileBtn onClick={async () => notify(await copySlotProfile("bat_to_ac"))}>
                      BAT → AC
                    </TileBtn>
                    <TileBtn onClick={async () => notify(await copySlotProfile("ac_to_bat"))}>
                      AC → BAT
                    </TileBtn>
                  </TileGrid>
                </PanelSectionRow>
              )}
            </PanelSection>
          )}

          {!activeGameId && lsfgTarget && st.lsfg?.installed && (
            <PanelSection>
              <PanelSectionRow>
                <TileGrid cols={1}>
                  <TileBtn
                    row
                    active={Boolean(lsfgSnap?.enabled)}
                    disabled={lsfgBusy}
                    accentColor="#34D399"
                    onClick={() => handleOneTapLsfg(lsfgTarget, !lsfgSnap?.enabled)}
                  >
                    <span
                      style={{
                        flex: 1,
                        minWidth: 0,
                        overflow: "hidden",
                        textOverflow: "ellipsis",
                        whiteSpace: "nowrap",
                        textAlign: "left",
                      }}
                    >
                      {lsfgBusy
                        ? "Updating LSFG..."
                        : lsfgSnap?.enabled
                        ? `✓ LSFG ${Math.max(2, st.lsfg.multiplier)}× · ${lsfgSnap.displayName || lsfgTarget.name}`
                        : `⚡ 1-Tap LSFG · ${lsfgSnap?.displayName || lsfgTarget.name}`}
                    </span>
                    <span style={{ flexShrink: 0, fontSize: "9.5px", color: lsfgSnap?.enabled ? "#34D399" : "#94A3B8" }}>
                      {lsfgSnap?.enabled ? "ON" : "Enable"}
                    </span>
                  </TileBtn>
                </TileGrid>
              </PanelSectionRow>
            </PanelSection>
          )}

          <PanelSection title={st.autoTdp?.perGame ? "AutoTDP (Per-Game)" : "AutoTDP (Target FPS)"}>
            <PanelSectionRow>
              <ToggleField
                label="Dynamic AutoTDP"
                description={
                  st.autoTdp?.enabled
                    ? `${st.autoTdp.status}${
                        st.lsfg?.installed && st.lsfg.multiplier >= 2
                          ? st.autoTdp.lsfgAutoSync !== false && (st.autoTdp.effectiveTargetFps || 0) < st.autoTdp.targetFps
                            ? ` • Base ${st.autoTdp.effectiveTargetFps}×${st.lsfg.multiplier}=${st.autoTdp.targetFps} FPS`
                            : ` • ${st.autoTdp.targetFps}×${st.lsfg.multiplier}=${st.autoTdp.targetFps * st.lsfg.multiplier} FPS`
                          : st.autoTdp.savedWatts > 0
                          ? ` • -${st.autoTdp.savedWatts}W`
                          : ""
                      }`
                    : "Auto-scales watts to hit target FPS with min battery drain"
                }
                checked={Boolean(st.autoTdp?.enabled)}
                onChange={(v) => {
                  if (v === Boolean(st.autoTdp?.enabled)) return;
                  const targetFps = st.autoTdp?.targetFps ?? 60;
                  runOptimistic(
                    "autoTdp",
                    (s) => ({ ...s, autoTdp: { ...s.autoTdp, enabled: v, targetFps } }),
                    () => setAutoTdp(v, targetFps, autoMinDraft, autoMaxDraft)
                  );
                }}
              />
            </PanelSectionRow>

            {st.autoTdp?.enabled && (
              <>
                <PanelSectionRow>
                  <TileGrid cols={3}>
                    {TARGET_FPS_PILLS.map((fps) => (
                      <TileBtn
                        key={fps}
                        active={st.autoTdp.targetFps === fps}
                        onClick={() =>
                          runOptimistic(
                            "autoTdp",
                            (s) => ({ ...s, autoTdp: { ...s.autoTdp, enabled: true, targetFps: fps } }),
                            () => setAutoTdp(true, fps, autoMinDraft, autoMaxDraft)
                          )
                        }
                      >
                        {fps} FPS
                      </TileBtn>
                    ))}
                  </TileGrid>
                </PanelSectionRow>
                {st.lsfg?.installed && st.lsfg.multiplier >= 2 && (
                  <PanelSectionRow>
                    <ToggleField
                      label="LSFG Base-FPS Sync"
                      description={
                        st.autoTdp.lsfgAutoSync !== false
                          ? `Targets ${st.autoTdp.effectiveTargetFps || Math.round(st.autoTdp.targetFps / st.lsfg.multiplier)} base FPS → ${st.autoTdp.targetFps} FPS (${st.lsfg.multiplier}×)`
                          : `Targets full ${st.autoTdp.targetFps} base FPS`
                      }
                      checked={st.autoTdp.lsfgAutoSync !== false}
                      onChange={(v) => {
                        const nextVal = typeof v === "boolean" ? v : !(st.autoTdp.lsfgAutoSync !== false);
                        runOptimistic(
                          "autoTdpLsfg",
                          (s) => ({ ...s, autoTdp: { ...s.autoTdp, lsfgAutoSync: nextVal } }),
                          () => setAutoTdp(true, st.autoTdp.targetFps, autoMinDraft, autoMaxDraft, nextVal),
                          { refreshAfter: true }
                        );
                      }}
                    />
                  </PanelSectionRow>
                )}
                <PanelSectionRow>
                  <SliderField
                    label={`Floor: ${autoMinDraft}W`}
                    value={clampVal(autoMinDraft, st.splMinW, Math.max(st.splMinW + 1, autoMaxDraft))}
                    min={st.splMinW}
                    max={Math.max(st.splMinW + 1, Math.min(st.splMaxW, autoMaxDraft))}
                    step={1}
                    showValue={false}
                    onChange={(v) => scheduleAutoTdpRange(st.autoTdp.targetFps, v, Math.max(v, autoMaxDraft))}
                  />
                </PanelSectionRow>
                <PanelSectionRow>
                  <SliderField
                    label={`Ceiling: ${autoMaxDraft}W`}
                    value={clampVal(autoMaxDraft, Math.min(st.splMaxW - 1, Math.max(st.splMinW, autoMinDraft)), st.splMaxW)}
                    min={Math.min(st.splMaxW - 1, Math.max(st.splMinW, autoMinDraft))}
                    max={st.splMaxW}
                    step={1}
                    showValue={false}
                    onChange={(v) => scheduleAutoTdpRange(st.autoTdp.targetFps, Math.min(v, autoMinDraft), v)}
                  />
                </PanelSectionRow>
              </>
            )}

            <PanelSectionRow>
              <ToggleField
                label="Advanced Boost (SPPT / FPPT)"
                description={`${spptDraft}W 2-min · ${fpptDraft}W 10-sec peak`}
                checked={showAdvancedTdp}
                onChange={setShowAdvancedTdp}
              />
            </PanelSectionRow>

            {showAdvancedTdp && (
              <>
                <PanelSectionRow>
                  <SliderField
                    label={`2-Min Boost (SPPT): ${spptDraft}W`}
                    value={clampVal(spptDraft, Math.min(st.spptMaxW, Math.max(st.spptMinW, splDraft)), st.spptMaxW)}
                    min={Math.min(st.spptMaxW - 1, Math.max(st.spptMinW, splDraft))}
                    max={st.spptMaxW}
                    step={1}
                    showValue={false}
                    onChange={(v) => {
                      const nextFppt = Math.max(st.fpptMinW, v, fpptDraft);
                      scheduleTdpWrite(splDraft, v, Math.min(st.fpptMaxW, nextFppt));
                    }}
                  />
                </PanelSectionRow>
                <PanelSectionRow>
                  <SliderField
                    label={`10-Sec Peak (FPPT): ${fpptDraft}W`}
                    value={clampVal(fpptDraft, Math.min(st.fpptMaxW, Math.max(st.fpptMinW, spptDraft)), st.fpptMaxW)}
                    min={Math.min(st.fpptMaxW - 1, Math.max(st.fpptMinW, spptDraft))}
                    max={st.fpptMaxW}
                    step={1}
                    showValue={false}
                    onChange={(v) => scheduleTdpWrite(splDraft, spptDraft, v)}
                  />
                </PanelSectionRow>
              </>
            )}
          </PanelSection>
        </>
      )}

      {/* ==================== TAB 2: TUNE (EC FANS, CPU, SMT, GPU) ==================== */}
      {tab === "tune" && (
        <>
          {st.supportsEcFans && (
            <PanelSection title="8-Point EC Fans (0% CPU)">
              <PanelSectionRow>
                <div style={{ width: "100%" }}>
                  <div style={{ display: "flex", justifyContent: "space-between", fontSize: "10px", color: "#94A3B8", marginBottom: "4px" }}>
                    <span>Curve: <strong style={{ color: "#C4B5FD" }}>{st.ecFansEnabled ? st.fanPreset.toUpperCase() : "EC AUTO"}</strong></span>
                    <span>{st.fan1Rpm} / {st.fan2Rpm} RPM</span>
                  </div>
                  <FanCurveSvg points={st.fanCurvePoints} currentTempC={peakTemp} enabled={st.ecFansEnabled} />
                </div>
              </PanelSectionRow>
              <PanelSectionRow>
                <TileGrid cols={3}>
                  {[
                    { id: "auto", label: "EC Auto" },
                    { id: "whisper", label: "Whisper" },
                    { id: "balanced", label: "Balanced" },
                  ].map((f) => (
                    <TileBtn
                      key={f.id}
                      active={(st.ecFansEnabled ? st.fanPreset : "auto") === f.id}
                      accentColor="#C4B5FD"
                      onClick={() =>
                        runOptimistic(
                          "fan",
                          (s) => ({ ...s, ecFansEnabled: f.id !== "auto", fanPreset: f.id }),
                          () => setFanPreset(f.id),
                          { refreshAfter: true }
                        )
                      }
                    >
                      {f.label}
                    </TileBtn>
                  ))}
                </TileGrid>
              </PanelSectionRow>
              <PanelSectionRow>
                <TileGrid cols={2}>
                  {[
                    { id: "cool", label: "Cool (8-pt)" },
                    { id: "max", label: "Max (8-pt)" },
                  ].map((f) => (
                    <TileBtn
                      key={f.id}
                      active={st.ecFansEnabled && st.fanPreset === f.id}
                      accentColor="#C4B5FD"
                      onClick={() =>
                        runOptimistic(
                          "fan",
                          (s) => ({ ...s, ecFansEnabled: true, fanPreset: f.id }),
                          () => setFanPreset(f.id),
                          { refreshAfter: true }
                        )
                      }
                    >
                      {f.label}
                    </TileBtn>
                  ))}
                </TileGrid>
              </PanelSectionRow>
            </PanelSection>
          )}

          <PanelSection title="CPU Efficiency & Threads">
            <PanelSectionRow>
              <ToggleField
                label="CPU Turbo Boost"
                description="OFF = lower temps & more TDP watts for GPU"
                checked={st.cpuBoost}
                onChange={(v) => {
                  if (v === st.cpuBoost) return;
                  runOptimistic(
                    "cpuBoost",
                    (s) => ({ ...s, cpuBoost: v }),
                    () => setCpuBoost(v)
                  );
                }}
              />
            </PanelSectionRow>

            {st.smtSupported && (
              <PanelSectionRow>
                <ToggleField
                  label="SMT (Hyperthreading)"
                  description={
                    st.smtEnabled
                      ? `${st.cpuThreadsOnline} logical threads active`
                      : `${st.cpuThreadsOnline} physical cores (great for emulators)`
                  }
                  checked={st.smtEnabled}
                  onChange={(v) => {
                    if (v === st.smtEnabled) return;
                    runOptimistic(
                      "smt",
                      (s) => ({ ...s, smtEnabled: v }),
                      () => setSmt(v),
                      { refreshAfter: true }
                    );
                  }}
                />
              </PanelSectionRow>
            )}

            <PanelSectionRow>
              <ToggleField
                label="CPU Max Clock Cap"
                description={
                  st.cpuMaxClockMhz > 0
                    ? `Capped at ${st.cpuMaxClockMhz} MHz (saves GPU watts)`
                    : `Uncapped (${cpuSliderMax} MHz cap max)`
                }
                checked={st.cpuMaxClockMhz > 0}
                onChange={(v) => {
                  if (v === (st.cpuMaxClockMhz > 0)) return;
                  const target = v ? clampVal(cpuCapDraft, cpuSliderMin, cpuSliderMax) : 0;
                  runOptimistic(
                    "cpuCap",
                    (s) => ({ ...s, cpuMaxClockMhz: target }),
                    () => setCpuMaxClock(target)
                  );
                }}
              />
            </PanelSectionRow>

            {st.cpuMaxClockMhz > 0 && (
              <PanelSectionRow>
                <SliderField
                  label={`CPU Cap: ${cpuCapDraft} MHz`}
                  value={clampVal(cpuCapDraft, cpuSliderMin, cpuSliderMax)}
                  min={cpuSliderMin}
                  max={cpuSliderMax}
                  step={100}
                  showValue={false}
                  onChange={(v) => scheduleCpuCapWrite(v)}
                />
              </PanelSectionRow>
            )}

            <PanelSectionRow>
              <div style={{ width: "100%" }}>
                <div style={{ fontSize: "10.5px", color: "#94A3B8", marginBottom: "4px" }}>AMD P-State EPP</div>
                <TileGrid cols={2}>
                  {EPP_PILLS.map((ep) => (
                    <TileBtn
                      key={ep.id}
                      active={st.cpuEpp === ep.id}
                      accentColor="#34D399"
                      onClick={() =>
                        runOptimistic(
                          "epp",
                          (s) => ({ ...s, cpuEpp: ep.id }),
                          () => setCpuEpp(ep.id)
                        )
                      }
                    >
                      {ep.label}
                    </TileBtn>
                  ))}
                </TileGrid>
              </div>
            </PanelSectionRow>
          </PanelSection>

          <PanelSection title="GPU Clock">
            <PanelSectionRow>
              <div style={{ width: "100%" }}>
                <div style={{ display: "flex", justifyContent: "space-between", fontSize: "10px", color: "#94A3B8", marginBottom: "4px" }}>
                  <span>Live: <strong style={{ color: "#22D3EE" }}>{st.gpuClockMhz} MHz</strong> ({st.gpuBusyPct}%)</span>
                  {st.vramTotalMb > 0 && (
                    <span>VRAM {(st.vramUsedMb / 1024).toFixed(1)}/{(st.vramTotalMb / 1024).toFixed(0)}G</span>
                  )}
                </div>
                <TileGrid cols={2}>
                  <TileBtn
                    active={!gpuPinned}
                    onClick={() =>
                      runOptimistic(
                        "gpuClock",
                        (s) => ({ ...s, gpuClockMode: "auto", gpuLockedMaxMhz: 0 }),
                        () => setGpuClock(0, 0)
                      )
                    }
                  >
                    Dynamic Auto
                  </TileBtn>
                  <TileBtn
                    active={gpuPinned}
                    onClick={() => {
                      const clk = clampVal(gpuPinDraft, gpuSliderMin, gpuSliderMax);
                      runOptimistic(
                        "gpuClock",
                        (s) => ({ ...s, gpuClockMode: "manual", gpuLockedMaxMhz: clk }),
                        () => setGpuClock(clk, clk)
                      );
                    }}
                  >
                    Fixed ({gpuPinDraft} MHz)
                  </TileBtn>
                </TileGrid>
              </div>
            </PanelSectionRow>

            {gpuPinned && (
              <PanelSectionRow>
                <SliderField
                  label={`GPU Clock Pin: ${gpuPinDraft} MHz`}
                  value={clampVal(gpuPinDraft, gpuSliderMin, gpuSliderMax)}
                  min={gpuSliderMin}
                  max={gpuSliderMax}
                  step={100}
                  showValue={false}
                  onChange={(v) => scheduleGpuPin(v)}
                />
              </PanelSectionRow>
            )}
          </PanelSection>

          {st.lsfg?.installed && (
            <PanelSection
              title={`Lossless Scaling (${
                st.lsfg.model === "lsfg-4.0"
                  ? "LSFG 4.0"
                  : st.lsfg.model === "lsfg-3.1"
                  ? "LSFG 3.1"
                  : st.lsfg.supportsLsfg4
                  ? "LSFG 4.0"
                  : `lsfg-vk v${st.lsfg.version || 1}`
              })`}
            >
              {st.lsfg.issues && st.lsfg.issues.length > 0 && (
                <PanelSectionRow>
                  <div
                    style={{
                      width: "100%",
                      padding: "6px 8px",
                      borderRadius: "6px",
                      background: "rgba(245, 158, 11, 0.12)",
                      border: "1px solid rgba(245, 158, 11, 0.35)",
                      display: "flex",
                      alignItems: "center",
                      justifyContent: "space-between",
                      gap: "6px",
                    }}
                  >
                    <span
                      style={{
                        fontSize: "9.5px",
                        color: "#FBBF24",
                        minWidth: 0,
                        overflow: "hidden",
                        textOverflow: "ellipsis",
                        whiteSpace: "nowrap",
                      }}
                    >
                      ⚠ {st.lsfg.issues[0]}
                    </span>
                    <button
                      type="button"
                      disabled={lsfgBusy}
                      onClick={async () => {
                        setLsfgBusy(true);
                        try {
                          notify(await repairLsfg());
                          refresh(true);
                        } finally {
                          if (mountedRef.current) setLsfgBusy(false);
                        }
                      }}
                      style={{
                        flexShrink: 0,
                        padding: "3px 7px",
                        borderRadius: "4px",
                        border: "1px solid #F59E0B",
                        background: "rgba(245, 158, 11, 0.2)",
                        color: "#FEF3C7",
                        fontSize: "9.5px",
                        fontWeight: 700,
                        cursor: "pointer",
                      }}
                    >
                      Fix
                    </button>
                  </div>
                </PanelSectionRow>
              )}

              <PanelSectionRow>
                <div style={{ width: "100%" }}>
                  <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: "6px", fontSize: "10px", color: "#94A3B8", marginBottom: "4px" }}>
                    <span style={{ minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", color: st.lsfg.activeInGame ? "#34D399" : "#94A3B8", fontWeight: st.lsfg.activeInGame ? 700 : 400 }}>
                      {st.lsfg.activeInGame
                        ? `● LIVE · ${st.lsfg.profileName || "Active"}`
                        : `${st.lsfg.profileName || "Frame Gen"}${st.lsfg.dllFound ? "" : " (DLL missing)"}`}
                    </span>
                    <strong style={{ color: st.lsfg.multiplier >= 2 ? "#34D399" : "#64748B", flexShrink: 0, whiteSpace: "nowrap" }}>
                      {st.lsfg.multiplier <= 1
                        ? "OFF (1×)"
                        : (() => {
                            if (!st.autoTdp?.enabled) return `${st.lsfg.multiplier}×`;
                            const base = st.autoTdp.effectiveTargetFps || st.autoTdp.targetFps;
                            return `${st.lsfg.multiplier}× (${base}→${base * st.lsfg.multiplier} FPS)`;
                          })()}
                    </strong>
                  </div>
                  <TileGrid cols={4}>
                    {[1, 2, 3, 4].map((m) => (
                      <TileBtn
                        key={m}
                        active={st.lsfg.multiplier === m}
                        accentColor="#34D399"
                        onClick={() =>
                          runOptimistic(
                            "lsfg",
                            (s) => ({ ...s, lsfg: { ...s.lsfg, multiplier: m, presetId: m === 1 ? "off" : "custom" } }),
                            () => setLsfg(m, null, null)
                          )
                        }
                      >
                        {m === 1 ? "Off" : `${m}×`}
                      </TileBtn>
                    ))}
                  </TileGrid>
                </div>
              </PanelSectionRow>

              <PanelSectionRow>
                <TileGrid cols={3}>
                  {[
                    { id: "smooth", label: "Smooth 2×", mult: 2, flow: 75, perf: true, pacing: "vsync" },
                    { id: "crisp", label: "Crisp 2×", mult: 2, flow: 90, perf: false, pacing: "vsync" },
                    { id: "vrr", label: "VRR 3×", mult: 3, flow: 65, perf: true, pacing: "none" },
                  ].map((pr) => (
                    <TileBtn
                      key={pr.id}
                      compact
                      active={st.lsfg.presetId === pr.id}
                      accentColor="#22D3EE"
                      onClick={() => {
                        setLsfgFlowDraft(pr.flow);
                        runOptimistic(
                          "lsfgPreset",
                          (s) => ({
                            ...s,
                            lsfg: {
                              ...s.lsfg,
                              multiplier: pr.mult,
                              flowScalePct: pr.flow,
                              performanceMode: pr.perf,
                              pacingMode: pr.pacing,
                              allowFp16: true,
                              presetId: pr.id,
                            },
                          }),
                          () => applyLsfgPreset(pr.id),
                          { refreshAfter: true }
                        );
                      }}
                    >
                      {pr.label}
                    </TileBtn>
                  ))}
                </TileGrid>
              </PanelSectionRow>

              {st.lsfg.multiplier >= 2 && (
                <>
                  {(st.lsfg.version || 2) >= 2 && (
                    <PanelSectionRow>
                      <div style={{ width: "100%" }}>
                        <div style={{ fontSize: "10px", color: "#94A3B8", marginBottom: "4px" }}>
                          LSFG Model
                        </div>
                        <TileGrid cols={3}>
                          {[
                            { id: "auto", label: "Auto (4.0)" },
                            { id: "lsfg-4.0", label: "4.0" },
                            { id: "lsfg-3.1", label: "3.1" },
                          ].map((md) => (
                            <TileBtn
                              key={md.id}
                              compact
                              active={(st.lsfg.model || "auto") === md.id}
                              accentColor="#A78BFA"
                              onClick={() =>
                                runOptimistic(
                                  "lsfgModel",
                                  (s) => ({ ...s, lsfg: { ...s.lsfg, model: md.id } }),
                                  () => setLsfg(null, null, null, null, null, null, null, null, md.id)
                                )
                              }
                            >
                              {md.label}
                            </TileBtn>
                          ))}
                        </TileGrid>
                      </div>
                    </PanelSectionRow>
                  )}
                  <PanelSectionRow>
                    <SliderField
                      label={`Flow Scale: ${lsfgFlowDraft}%`}
                      value={clampVal(lsfgFlowDraft, 25, 100)}
                      min={25}
                      max={100}
                      step={5}
                      showValue={false}
                      onChange={(v) => scheduleLsfgFlow(v)}
                    />
                  </PanelSectionRow>
                  {st.lsfg.model !== "lsfg-4.0" && (
                    <PanelSectionRow>
                      <ToggleField
                        label="LSFG Performance Mode"
                        description="Lighter 3.1 optical-flow model for handheld APUs"
                        checked={st.lsfg.performanceMode}
                        onChange={(v) => {
                          if (v === st.lsfg.performanceMode) return;
                          runOptimistic(
                            "lsfgPerf",
                            (s) => ({ ...s, lsfg: { ...s.lsfg, performanceMode: v, presetId: "custom" } }),
                            () => setLsfg(null, null, v)
                          );
                        }}
                      />
                    </PanelSectionRow>
                  )}
                </>
              )}

              {lsfgTarget ? (
                <PanelSectionRow>
                  <div style={{ width: "100%" }}>
                    <TileGrid cols={1}>
                      <TileBtn
                        row
                        active={Boolean(lsfgSnap?.enabled)}
                        disabled={lsfgBusy}
                        accentColor="#34D399"
                        onClick={() => handleOneTapLsfg(lsfgTarget, !lsfgSnap?.enabled)}
                      >
                        <span
                          style={{
                            flex: 1,
                            minWidth: 0,
                            overflow: "hidden",
                            textOverflow: "ellipsis",
                            whiteSpace: "nowrap",
                            textAlign: "left",
                          }}
                        >
                          {lsfgBusy
                            ? "Updating launch opts..."
                            : lsfgSnap?.enabled
                            ? `${st.lsfg.activeInGame ? "● LIVE" : "✓ LSFG ON"} · ${lsfgSnap.displayName || lsfgTarget.name}`
                            : `⚡ 1-Tap LSFG · ${lsfgSnap?.displayName || lsfgTarget.name}`}
                        </span>
                        <span
                          style={{
                            flexShrink: 0,
                            fontSize: "9.5px",
                            color: lsfgSnap?.enabled ? "#34D399" : "#94A3B8",
                          }}
                        >
                          {lsfgSnap?.enabled ? "Disable" : "Enable"}
                        </span>
                      </TileBtn>
                    </TileGrid>
                    <div
                      style={{
                        marginTop: "3px",
                        fontSize: "9.5px",
                        color: !st.lsfg.dllFound || st.lsfg.libFound === false ? "#F59E0B" : st.lsfg.activeInGame ? "#34D399" : "#94A3B8",
                        overflow: "hidden",
                        textOverflow: "ellipsis",
                        whiteSpace: "nowrap",
                      }}
                    >
                      {!st.lsfg.dllFound
                        ? (st.lsfg.version === 2
                            ? "⚠ lsfg-vk.dll missing — select 'lsfg-vk' branch in Steam"
                            : "⚠ Lossless.dll missing — install Lossless Scaling on Steam")
                        : st.lsfg.libFound === false
                        ? "⚠ lsfg-vk layer library missing — install lsfg-vk runtime"
                        : st.lsfg.activeInGame
                        ? "Hooked in running game · sliders hot-reload live"
                        : lsfgSnap?.enabled
                        ? lsfgTarget.isRunning
                          ? "Active in launch opts · relaunch game to hook"
                          : "Ready in launch opts · press Play for Frame Gen"
                        : lsfgTarget.isRunning
                        ? "Adds ~/lsfg %command% (preserves existing opts)"
                        : "Adds ~/lsfg %command% before launch (keeps opts)"}
                    </div>
                  </div>
                </PanelSectionRow>
              ) : (
                <PanelSectionRow>
                  <div style={{ fontSize: "9.5px", color: "#64748B", lineHeight: 1.35 }}>
                    Open any game page or launch a game to enable 1-Tap LSFG.
                  </div>
                </PanelSectionRow>
              )}

              <PanelSectionRow>
                <ToggleField
                  label="LSFG Advanced & Health"
                  description={`Pacing ${(st.lsfg.pacingMode || "vsync").toUpperCase()} · FP16 ${st.lsfg.allowFp16 !== false ? "ON" : "OFF"}${st.lsfg.hdrMode ? " · HDR" : ""}`}
                  checked={showLsfgAdvanced}
                  onChange={setShowLsfgAdvanced}
                />
              </PanelSectionRow>

              {showLsfgAdvanced && (
                <>
                  <PanelSectionRow>
                    <div style={{ width: "100%" }}>
                      <div style={{ fontSize: "10px", color: "#94A3B8", marginBottom: "4px" }}>Frame Pacing</div>
                      <TileGrid cols={2}>
                        {[
                          { id: "vsync", label: "VSync (Smooth)" },
                          { id: "none", label: "None (VRR Low-Lat)" },
                        ].map((pm) => (
                          <TileBtn
                            key={pm.id}
                            compact
                            active={(st.lsfg.pacingMode || "vsync") === pm.id}
                            accentColor="#22D3EE"
                            onClick={() =>
                              runOptimistic(
                                "lsfgPacing",
                                (s) => ({ ...s, lsfg: { ...s.lsfg, pacingMode: pm.id, presetId: "custom" } }),
                                () => setLsfg(null, null, null, null, pm.id)
                              )
                            }
                          >
                            {pm.label}
                          </TileBtn>
                        ))}
                      </TileGrid>
                    </div>
                  </PanelSectionRow>
                  <PanelSectionRow>
                    <ToggleField
                      label="FP16 Acceleration"
                      description="Fast half-precision math for AMD RDNA2/RDNA3"
                      checked={st.lsfg.allowFp16 !== false}
                      onChange={(v) => {
                        const nv = typeof v === "boolean" ? v : !(st.lsfg.allowFp16 !== false);
                        runOptimistic(
                          "lsfgFp16",
                          (s) => ({ ...s, lsfg: { ...s.lsfg, allowFp16: nv } }),
                          () => setLsfg(null, null, null, nv)
                        );
                      }}
                    />
                  </PanelSectionRow>
                  <PanelSectionRow>
                    <ToggleField
                      label="HDR Mode"
                      description="Preserves HDR output & syncs DXVK_HDR in ~/lsfg"
                      checked={Boolean(st.lsfg.hdrMode)}
                      onChange={(v) => {
                        const nv = typeof v === "boolean" ? v : !st.lsfg.hdrMode;
                        runOptimistic(
                          "lsfgHdr",
                          (s) => ({ ...s, lsfg: { ...s.lsfg, hdrMode: nv } }),
                          () => setLsfg(null, null, null, null, null, nv)
                        );
                      }}
                    />
                  </PanelSectionRow>
                  {(st.lsfg.version || 2) >= 2 && (
                    <>
                      <PanelSectionRow>
                        <ToggleField
                          label="Override Present Mode"
                          description="Force FIFO pacing (disable only if game black-screens)"
                          checked={st.lsfg.overridePresentMode !== false}
                          onChange={(v) => {
                            const nv = typeof v === "boolean" ? v : !(st.lsfg.overridePresentMode !== false);
                            runOptimistic(
                              "lsfgOpm",
                              (s) => ({ ...s, lsfg: { ...s.lsfg, overridePresentMode: nv } }),
                              () => setLsfg(null, null, null, null, null, null, nv)
                            );
                          }}
                        />
                      </PanelSectionRow>
                      <PanelSectionRow>
                        <ToggleField
                          label="Preserve Swapchain Count"
                          description="Compatibility fix for strict Vulkan swapchain games"
                          checked={Boolean(st.lsfg.preserveSwapchain)}
                          onChange={(v) => {
                            const nv = typeof v === "boolean" ? v : !st.lsfg.preserveSwapchain;
                            runOptimistic(
                              "lsfgSwp",
                              (s) => ({ ...s, lsfg: { ...s.lsfg, preserveSwapchain: nv } }),
                              () => setLsfg(null, null, null, null, null, null, null, nv)
                            );
                          }}
                        />
                      </PanelSectionRow>
                    </>
                  )}
                  <PanelSectionRow>
                    <div style={{ width: "100%" }}>
                      <div style={{ fontSize: "9.5px", color: "#94A3B8", marginBottom: "5px", display: "flex", flexWrap: "wrap", gap: "6px" }}>
                        <span style={{ color: st.lsfg.libFound ? "#34D399" : "#F59E0B" }}>Lib {st.lsfg.libFound ? "✓" : "✗"}</span>
                        <span style={{ color: st.lsfg.layerFound ? "#34D399" : "#F59E0B" }}>Layer {st.lsfg.layerFound ? "✓" : "✗"}</span>
                        <span style={{ color: st.lsfg.dllFound ? "#34D399" : "#F59E0B" }}>DLL {st.lsfg.dllFound ? "✓" : "✗"}</span>
                        <span style={{ color: st.lsfg.wrapperReady ? "#34D399" : "#F59E0B" }}>~/lsfg {st.lsfg.wrapperReady ? "✓" : "✗"}</span>
                        <span style={{ color: st.lsfg.activeInGame ? "#34D399" : "#64748B" }}>Hook {st.lsfg.activeInGame ? "●" : "○"}</span>
                      </div>
                      <TileGrid cols={1}>
                        <TileBtn
                          compact
                          disabled={lsfgBusy}
                          onClick={async () => {
                            setLsfgBusy(true);
                            try {
                              notify(await repairLsfg());
                              refresh(true);
                            } finally {
                              if (mountedRef.current) setLsfgBusy(false);
                            }
                          }}
                        >
                          Verify &amp; Auto-Repair LSFG Config
                        </TileBtn>
                      </TileGrid>
                    </div>
                  </PanelSectionRow>
                </>
              )}
            </PanelSection>
          )}
        </>
      )}

      {/* ==================== TAB 3: GEAR (CARE, RGB, GUARDS, A/B, PROFILES) ==================== */}
      {tab === "gear" && (
        <>
          {st.supportsChargeLimit && (
            <PanelSection title="Battery Care">
              <PanelSectionRow>
                <div style={{ width: "100%" }}>
                  <div style={{ display: "flex", justifyContent: "space-between", fontSize: "10px", color: "#94A3B8", marginBottom: "5px" }}>
                    <span>
                      Max: <strong style={{ color: "#34D399" }}>{st.chargeLimitPct}%</strong> · Health {st.batteryHealthPct.toFixed(0)}%
                    </span>
                    <span>{st.batteryBypass ? "⚡ Bypass" : st.batteryStatus}</span>
                  </div>
                  <TileGrid cols={4}>
                    {CHARGE_LIMIT_PILLS.map((pct) => (
                      <TileBtn
                        key={pct}
                        active={Math.abs(st.chargeLimitPct - pct) <= 2}
                        accentColor="#34D399"
                        onClick={() =>
                          runOptimistic(
                            "chargeLimit",
                            (s) => ({ ...s, chargeLimitPct: pct }),
                            () => setChargeLimit(pct)
                          )
                        }
                      >
                        {pct}%
                      </TileBtn>
                    ))}
                  </TileGrid>
                </div>
              </PanelSectionRow>
            </PanelSection>
          )}

          {st.supportsRgb && (
            <PanelSection title="Joystick Ring RGB">
              <PanelSectionRow>
                <TileGrid cols={3}>
                  {RGB_MODES.slice(0, 3).map((m) => (
                    <TileBtn
                      key={m.id}
                      active={st.rgb?.mode === m.id}
                      onClick={() =>
                        runOptimistic(
                          "rgb",
                          (s) => ({ ...s, rgb: { ...s.rgb, mode: m.id } }),
                          () => setRgb(m.id, null, null, null)
                        )
                      }
                    >
                      {m.label}
                    </TileBtn>
                  ))}
                </TileGrid>
              </PanelSectionRow>
              <PanelSectionRow>
                <TileGrid cols={3}>
                  {RGB_MODES.slice(3).map((m) => (
                    <TileBtn
                      key={m.id}
                      active={st.rgb?.mode === m.id}
                      onClick={() =>
                        runOptimistic(
                          "rgb",
                          (s) => ({ ...s, rgb: { ...s.rgb, mode: m.id } }),
                          () => setRgb(m.id, null, null, null)
                        )
                      }
                    >
                      {m.label}
                    </TileBtn>
                  ))}
                </TileGrid>
              </PanelSectionRow>

              {st.rgb?.mode === "static" && (
                <PanelSectionRow>
                  <TileGrid cols={6} gap={4}>
                    {RGB_SWATCHES.map((sw) => {
                      const active = st.rgb.colorHex.toUpperCase() === sw.hex;
                      return (
                        <TileBtn
                          key={sw.hex}
                          active={active}
                          accentColor={sw.hex}
                          style={{ padding: "5px 2px" }}
                          onClick={() =>
                            runOptimistic(
                              "rgb",
                              (s) => ({ ...s, rgb: { ...s.rgb, mode: "static", colorHex: sw.hex } }),
                              () => setRgb("static", sw.hex, null, null)
                            )
                          }
                        >
                          <span
                            style={{
                              width: "14px",
                              height: "14px",
                              borderRadius: "999px",
                              background: sw.hex,
                              border: active ? "2px solid #FFFFFF" : "1px solid #1E293B",
                              display: "block",
                            }}
                          />
                        </TileBtn>
                      );
                    })}
                  </TileGrid>
                </PanelSectionRow>
              )}

              {st.rgb?.mode !== "off" && st.rgb?.mode !== "system" && (
                <PanelSectionRow>
                  <SliderField
                    label={`RGB Brightness: ${rgbBrightDraft}%`}
                    value={clampVal(rgbBrightDraft, 0, 100)}
                    min={0}
                    max={100}
                    step={5}
                    showValue={false}
                    onChange={(v) => scheduleRgbBright(v)}
                  />
                </PanelSectionRow>
              )}

              {st.supportsRgbSleepAnim && (
                <PanelSectionRow>
                  <ToggleField
                    label="Sleep Ring Animation"
                    checked={Boolean(st.rgb?.sleepAnimation)}
                    onChange={(v) => {
                      if (v === Boolean(st.rgb?.sleepAnimation)) return;
                      runOptimistic(
                        "rgbSleep",
                        (s) => ({ ...s, rgb: { ...s.rgb, sleepAnimation: v } }),
                        () => setRgb(null, null, null, v)
                      );
                    }}
                  />
                </PanelSectionRow>
              )}
            </PanelSection>
          )}

          <PanelSection title="Protection & Hardware">
            <PanelSectionRow>
              <ToggleField
                label="Resume-from-Sleep Re-Apply"
                description={
                  st.resumeCount > 0
                    ? `Active • Restored ${st.resumeCount}× after wake`
                    : "Auto-restores TDP, EC fans & clocks on wake"
                }
                checked={st.resumeReapply}
                onChange={(v) => {
                  if (v === st.resumeReapply) return;
                  runOptimistic(
                    "resumeReapply",
                    (s) => ({ ...s, resumeReapply: v }),
                    () => setResumeReapply(v)
                  );
                }}
              />
            </PanelSectionRow>

            <PanelSectionRow>
              <ToggleField
                label="TDP Guard (Block Overwrites)"
                description={
                  st.tdpGuard && st.conflicts?.guardEnforcements > 0
                    ? `Active • Blocked ${st.conflicts.guardEnforcements} overwrites`
                    : st.daemonConnected
                    ? "Synced via electron-daemon (single writer)"
                    : st.conflicts?.detectedDaemons?.length
                    ? `Detected: ${st.conflicts.detectedDaemons.join(", ")}`
                    : "Re-applies TDP if Steam/PowerStation changes it"
                }
                checked={Boolean(st.tdpGuard)}
                onChange={(v) => {
                  if (v === Boolean(st.tdpGuard)) return;
                  runOptimistic(
                    "tdpGuard",
                    (s) => ({ ...s, tdpGuard: v }),
                    () => setTdpGuard(v)
                  );
                }}
              />
            </PanelSectionRow>

            <PanelSectionRow>
              <ToggleField
                label="AC / Battery Auto-Switch"
                description="Auto-boost plugged in, save battery unplugged"
                checked={st.acAutoSwitch}
                onChange={(v) => {
                  if (v === st.acAutoSwitch) return;
                  runOptimistic(
                    "acAutoSwitch",
                    (s) => ({ ...s, acAutoSwitch: v }),
                    () => setAcAutoSwitch(v)
                  );
                }}
              />
            </PanelSectionRow>

            <PanelSectionRow>
              <ToggleField
                label="Docked Auto-Switch"
                description={
                  st.isDocked
                    ? "External display detected • Docked profile active"
                    : "Auto-switches to Docked TDP & fan curve on HDMI/DP + AC"
                }
                checked={st.dockedAutoSwitch !== false}
                onChange={(v) => {
                  const nextVal = typeof v === "boolean" ? v : !(st.dockedAutoSwitch !== false);
                  runOptimistic(
                    "dockedAutoSwitch",
                    (s) => ({ ...s, dockedAutoSwitch: nextVal }),
                    () => setDockedAutoSwitch(nextVal),
                    { refreshAfter: true }
                  );
                }}
              />
            </PanelSectionRow>

            {wifiPs?.supported && (
              <PanelSectionRow>
                <ToggleField
                  label="Wi-Fi Power Save"
                  description={wifiPs.enabled ? `ON (${wifiPs.iface} · battery)` : `OFF (${wifiPs.iface} · low ping)`}
                  checked={wifiPs.enabled}
                  onChange={async (v) => {
                    if (v === wifiPs.enabled) return;
                    const prev = wifiPs;
                    setWifiPs({ ...wifiPs, enabled: v });
                    const res = await setWifiPowersave(v);
                    if (!mountedRef.current) return;
                    if (!res?.ok) {
                      setWifiPs(prev);
                      if (res?.message) showError(res.message);
                    } else if (res.message) {
                      flashStatus(res.message);
                    }
                  }}
                />
              </PanelSectionRow>
            )}

            {st.supportsMcuPowersave && (
              <PanelSectionRow>
                <ToggleField
                  label="ASUS MCU Power Save"
                  checked={st.mcuPowersave}
                  onChange={(v) => {
                    if (v === st.mcuPowersave) return;
                    runOptimistic(
                      "mcuPowersave",
                      (s) => ({ ...s, mcuPowersave: v }),
                      () => setAsusToggle("mcu_powersave", v)
                    );
                  }}
                />
              </PanelSectionRow>
            )}

            {st.supportsBootSound && (
              <PanelSectionRow>
                <ToggleField
                  label="Boot POST Sound"
                  checked={st.bootSound}
                  onChange={(v) => {
                    if (v === st.bootSound) return;
                    runOptimistic(
                      "bootSound",
                      (s) => ({ ...s, bootSound: v }),
                      () => setAsusToggle("boot_sound", v)
                    );
                  }}
                />
              </PanelSectionRow>
            )}
          </PanelSection>

          <PanelSection title="System Tools">
            {st.supportsScreenOff && (
              <PanelSectionRow>
                <ToggleField
                  label="Screen-Off Download Mode"
                  description="Turns backlight off while downloads stay awake"
                  checked={st.screenOff}
                  onChange={(v) => {
                    if (v === st.screenOff) return;
                    runOptimistic(
                      "screenOff",
                      (s) => ({ ...s, screenOff: v }),
                      () => setScreenOff(v)
                    );
                  }}
                />
              </PanelSectionRow>
            )}

            <PanelSectionRow>
              <ToggleField
                label="Storage Cleaner"
                description="Clean orphaned shader & compatdata caches"
                checked={showStorage}
                onChange={async (v) => {
                  setShowStorage(v);
                  if (v && !storageScan) {
                    setStorageBusy(true);
                    try {
                      const res = await scanStorage();
                      if (mountedRef.current) setStorageScan(res);
                    } finally {
                      if (mountedRef.current) setStorageBusy(false);
                    }
                  }
                }}
              />
            </PanelSectionRow>

            {showStorage && (
              <>
                <PanelSectionRow>
                  <div style={{ ...CARD_STYLE, fontSize: "10.5px", color: "#CBD5E1", lineHeight: 1.5 }}>
                    {storageBusy ? (
                      <span>Scanning Steam libraries...</span>
                    ) : storageScan ? (
                      <>
                        <div style={{ display: "flex", justifyContent: "space-between" }}>
                          <span>Orphaned Data ({storageScan.orphanCount})</span>
                          <strong style={{ color: storageScan.orphanBytes > 0 ? "#F59E0B" : "#34D399" }}>
                            {storageScan.orphanReadable}
                          </strong>
                        </div>
                        <div style={{ display: "flex", justifyContent: "space-between" }}>
                          <span>Installed Shaders</span>
                          <strong>{storageScan.activeShaderReadable}</strong>
                        </div>
                      </>
                    ) : (
                      <span>Tap Scan to check shader & compatdata caches.</span>
                    )}
                  </div>
                </PanelSectionRow>
                <PanelSectionRow>
                  <TileGrid cols={3}>
                    <TileBtn
                      disabled={storageBusy}
                      onClick={async () => {
                        setStorageBusy(true);
                        try {
                          const res = await scanStorage();
                          if (mountedRef.current) setStorageScan(res);
                        } finally {
                          if (mountedRef.current) setStorageBusy(false);
                        }
                      }}
                    >
                      {storageBusy ? "..." : "Rescan"}
                    </TileBtn>
                    <TileBtn
                      disabled={storageBusy}
                      variant={storageScan && storageScan.orphanBytes > 0 ? "warn" : "default"}
                      onClick={async () => {
                        setStorageBusy(true);
                        try {
                          notify(await cleanStorage("orphans"));
                          const res = await scanStorage();
                          if (mountedRef.current) setStorageScan(res);
                        } finally {
                          if (mountedRef.current) setStorageBusy(false);
                        }
                      }}
                    >
                      Orphans
                    </TileBtn>
                    <TileBtn
                      disabled={storageBusy}
                      onClick={async () => {
                        setStorageBusy(true);
                        try {
                          notify(await cleanStorage("shaders"));
                          const res = await scanStorage();
                          if (mountedRef.current) setStorageScan(res);
                        } finally {
                          if (mountedRef.current) setStorageBusy(false);
                        }
                      }}
                    >
                      Shaders
                    </TileBtn>
                  </TileGrid>
                </PanelSectionRow>
              </>
            )}

            <PanelSectionRow>
              <ToggleField
                label="Flatpak App Updates"
                description={flatpakState ? flatpakState.message : "On-demand app updates (0% idle CPU)"}
                checked={showFlatpak}
                onChange={async (v) => {
                  setShowFlatpak(v);
                  if (v && !flatpakState) {
                    setFlatpakBusy(true);
                    try {
                      const res = await checkFlatpakUpdates();
                      if (mountedRef.current) setFlatpakState(res);
                    } finally {
                      if (mountedRef.current) setFlatpakBusy(false);
                    }
                  }
                }}
              />
            </PanelSectionRow>

            {showFlatpak && (
              <>
                <PanelSectionRow>
                  <div style={{ ...CARD_STYLE, fontSize: "10.5px", color: "#CBD5E1", lineHeight: 1.45, wordBreak: "break-word" }}>
                    {flatpakBusy
                      ? "Working with Flatpak..."
                      : flatpakState
                      ? flatpakState.count > 0
                        ? `${flatpakState.count} updates: ${flatpakState.apps.join(", ")}`
                        : flatpakState.message || "All Flatpaks up to date"
                      : "Tap Check to query pending Flatpak updates."}
                  </div>
                </PanelSectionRow>
                <PanelSectionRow>
                  <TileGrid cols={2}>
                    <TileBtn
                      disabled={flatpakBusy}
                      onClick={async () => {
                        setFlatpakBusy(true);
                        try {
                          const res = await checkFlatpakUpdates();
                          if (mountedRef.current) setFlatpakState(res);
                        } finally {
                          if (mountedRef.current) setFlatpakBusy(false);
                        }
                      }}
                    >
                      {flatpakBusy ? "Busy..." : "Check"}
                    </TileBtn>
                    <TileBtn
                      disabled={flatpakBusy}
                      active={Boolean(flatpakState && flatpakState.count > 0)}
                      onClick={async () => {
                        setFlatpakBusy(true);
                        try {
                          notify(await runFlatpakUpdates());
                          const res = await checkFlatpakUpdates();
                          if (mountedRef.current) setFlatpakState(res);
                        } finally {
                          if (mountedRef.current) setFlatpakBusy(false);
                        }
                      }}
                    >
                      {flatpakBusy ? "Updating..." : "Update All"}
                    </TileBtn>
                  </TileGrid>
                </PanelSectionRow>
              </>
            )}
          </PanelSection>

          {st.savedPerGameProfiles?.length > 0 && (
            <PanelSection title={`Saved Game Profiles (${st.savedPerGameProfiles.length})`}>
              {st.savedPerGameProfiles.map((g) => (
                <PanelSectionRow key={g.appId}>
                  <div style={{ ...CARD_STYLE, display: "flex", justifyContent: "space-between", alignItems: "center", gap: "6px" }}>
                    <div style={{ minWidth: 0, flex: 1 }}>
                      <div style={{ fontSize: "11px", fontWeight: 600, color: "#F8FAFC", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
                        {g.name}
                      </div>
                      <div style={{ fontSize: "9.5px", color: "#94A3B8" }}>
                        BAT {g.batSplW}W · AC {g.acSplW}W {g.enabled ? "• Active" : "• Off"}
                      </div>
                    </div>
                    <Focusable style={{ width: "48px", flexShrink: 0 }}>
                      <TileBtn variant="danger" onClick={async () => notify(await deletePerGameProfile(g.appId))}>
                        Del
                      </TileBtn>
                    </Focusable>
                  </div>
                </PanelSectionRow>
              ))}
            </PanelSection>
          )}
          <PanelSection title={`Electron v${st.pluginVersion || "1.9"}`}>
            <PanelSectionRow>
              <TileGrid cols={st.updateAvailable ? 2 : 1}>
                <TileBtn
                  disabled={updateBusy}
                  onClick={async () => {
                    setUpdateBusy(true);
                    try {
                      notify(await checkPluginUpdate());
                    } finally {
                      if (mountedRef.current) setUpdateBusy(false);
                    }
                  }}
                >
                  {updateBusy ? "Checking..." : "Check Update"}
                </TileBtn>
                {st.updateAvailable && (
                  <TileBtn
                    active
                    disabled={updateBusy}
                    accentColor="#34D399"
                    onClick={async () => {
                      setUpdateBusy(true);
                      try {
                        notify(await installPluginUpdate());
                      } finally {
                        if (mountedRef.current) setUpdateBusy(false);
                      }
                    }}
                  >
                    {updateBusy ? "Updating..." : `Install v${st.latestVersion}`}
                  </TileBtn>
                )}
              </TileGrid>
            </PanelSectionRow>
          </PanelSection>
        </>
      )}
    </div>
  );
}

export default definePlugin(() => {
  let lastAppId: string | null = null;
  const appTimer = setInterval(() => {
    const cur = getRunningSteamApp();
    if (cur.appId !== lastAppId) {
      lastAppId = cur.appId;
      setActiveGame(cur.appId, cur.name).catch(() => {});
    }
  }, 2500);

  let resumeSub: { unregister?: () => void } | null = null;
  try {
    const sc = (window as unknown as { SteamClient?: { System?: { RegisterForOnResumeFromSuspend?: (cb: () => void) => { unregister?: () => void } } } }).SteamClient;
    if (sc?.System?.RegisterForOnResumeFromSuspend) {
      resumeSub = sc.System.RegisterForOnResumeFromSuspend(() => {
        onResume().catch(() => {});
      });
    }
  } catch {
    // Running outside SteamClient context
  }

  return {
    name: "Electron",
    titleView: (
      <div className={staticClasses.Title} style={{ display: "flex", alignItems: "center", gap: "8px" }}>
        <FaBolt style={{ color: "#22D3EE" }} />
        <span>Electron</span>
      </div>
    ),
    content: <Content />,
    icon: <FaBolt />,
    onDismount() {
      clearInterval(appTimer);
      try {
        resumeSub?.unregister?.();
      } catch {
        // Ignore cleanup errors
      }
    },
  };
});
