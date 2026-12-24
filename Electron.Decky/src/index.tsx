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
import { FaBolt, FaSlidersH, FaChartLine, FaCog } from "react-icons/fa";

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

interface EffSlot {
  label: string;
  avgApuW: number;
  avgSystemW: number;
  avgTempC: number;
  avgFps: number;
  low1Fps: number;
  fpsPerWatt: number;
  fpsSamples: number;
  estBatteryMinutes: number;
  samples: number;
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

interface HandheldState {
  isHandheld: boolean;
  deviceName: string;
  backend: string;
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
  gpuLockedMinMhz: number;
  gpuLockedMaxMhz: number;
  vramUsedMb: number;
  vramTotalMb: number;
  cpuBoost: boolean;
  cpuEpp: string;
  cpuGovernor: string;
  availableGovernors: string[];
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
  tdpGuard: boolean;
  resumeReapply: boolean;
  resumeCount: number;
  mangoPreset: string;
  activeGameId: string | null;
  activeGameName: string;
  perGameEnabled: boolean;
  activeScopeLabel: string;
  savedPerGameProfiles: SavedGameSummary[];
  presets: PresetDef[];
  frametime: FrametimeState;
  autoTdp: AutoTdpState;
  conflicts: ConflictState;
  efficiency: {
    recordingSlot: string | null;
    slotA: EffSlot | null;
    slotB: EffSlot | null;
    diffSummary: string;
  };
}

interface ActionResult {
  ok: boolean;
  message?: string;
  switched?: boolean;
}

type TabId = "power" | "tune" | "lab" | "gear";
type GpuMode = "auto" | "fixed" | "range";

const getState = callable<[], HandheldState>("get_state");
const applyPreset = callable<[preset_id: string], ActionResult>("apply_preset");
const setTdp = callable<[spl: number, sppt?: number, fppt?: number], ActionResult>("set_tdp");
const setFanPreset = callable<[preset: string], ActionResult>("set_fan_preset");
const setCpuBoost = callable<[enabled: boolean], ActionResult>("set_cpu_boost");
const setSmt = callable<[enabled: boolean], ActionResult>("set_smt");
const setCpuMaxClock = callable<[max_mhz: number], ActionResult>("set_cpu_max_clock");
const setCpuGovernor = callable<[governor: string], ActionResult>("set_cpu_governor");
const setCpuEpp = callable<[epp: string], ActionResult>("set_cpu_epp");
const setGpuClock = callable<[min_mhz: number, max_mhz: number], ActionResult>("set_gpu_clock");
const setChargeLimit = callable<[pct: number], ActionResult>("set_charge_limit");
const setAsusToggle = callable<[attr: string, enabled: boolean], ActionResult>("set_asus_toggle");
const setAcAutoSwitch = callable<[enabled: boolean], ActionResult>("set_ac_auto_switch");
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
const startEffSlot = callable<[slot: string, label?: string], ActionResult>("start_efficiency_slot");
const stopEffSlot = callable<[], ActionResult>("stop_efficiency_slot");
const clearEffSlots = callable<[], ActionResult>("clear_efficiency_slots");
const applyMangoHudPreset = callable<[preset: string], ActionResult>("apply_mangohud_preset");
const setAutoTdp = callable<[enabled: boolean, target_fps?: number, min_w?: number, max_w?: number], ActionResult>("set_auto_tdp");
const setTdpGuard = callable<[enabled: boolean], ActionResult>("set_tdp_guard");
const dismissTdpConflict = callable<[], ActionResult>("dismiss_tdp_conflict");

const TARGET_FPS_PILLS = [30, 40, 45, 60, 90, 120];
const CHARGE_LIMIT_PILLS = [60, 80, 90, 100];

const EPP_PILLS = [
  { id: "power", label: "Power" },
  { id: "balance_power", label: "Bal Pwr" },
  { id: "balance_performance", label: "Bal Perf" },
  { id: "performance", label: "Perf" },
];

const MANGO_PILLS = [
  { id: "off", label: "Off" },
  { id: "minimal", label: "Mini" },
  { id: "compact", label: "Card" },
  { id: "full", label: "Full" },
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

// High-specificity focus & layout guardrails paired with inline styles so Steam CSS modules can never cause tile bleed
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

function getRunningSteamApp(): { appId: string | null; name: string } {
  try {
    const app = Router.MainRunningApp;
    if (app && app.appid) {
      return { appId: String(app.appid), name: app.display_name || `App ${app.appid}` };
    }
  } catch {
    // Running outside SteamOS router context
  }
  return { appId: null, name: "" };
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
  variant = "default",
  accentColor,
  compact = false,
  tall = false,
  onClick,
  style,
  children,
}: {
  active?: boolean;
  variant?: "default" | "warn" | "danger";
  accentColor?: string;
  compact?: boolean;
  tall?: boolean;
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
      onClick={onClick}
      style={{
        minWidth: 0,
        width: "100%",
        maxWidth: "100%",
        margin: 0,
        padding: compact ? "4px 2px" : tall ? "5px 4px" : "6px 4px",
        minHeight: tall ? "40px" : compact ? "32px" : "28px",
        lineHeight: 1.18,
        fontSize: compact ? "10px" : "11px",
        fontWeight: active || variant === "warn" ? 700 : 500,
        overflow: "hidden",
        textOverflow: "ellipsis",
        whiteSpace: "nowrap",
        borderRadius: compact ? "6px" : "7px",
        border: `1px solid ${border}`,
        background: bg,
        color: fg,
        display: "flex",
        flexDirection: "column",
        alignItems: "center",
        justifyContent: "center",
        gap: "1px",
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

  const [splDraft, setSplDraft] = useState<number>(17);
  const [spptDraft, setSpptDraft] = useState<number>(22);
  const [fpptDraft, setFpptDraft] = useState<number>(25);
  const [autoMinDraft, setAutoMinDraft] = useState<number>(8);
  const [autoMaxDraft, setAutoMaxDraft] = useState<number>(25);
  const [cpuCapDraft, setCpuCapDraft] = useState<number>(3200);
  const [gpuMode, setGpuMode] = useState<GpuMode>("auto");
  const [gpuMinDraft, setGpuMinDraft] = useState<number>(1200);
  const [gpuMaxDraft, setGpuMaxDraft] = useState<number>(1800);
  const [rgbBrightDraft, setRgbBrightDraft] = useState<number>(50);
  const [statusFlash, setStatusFlash] = useState<string>("");

  const mountedRef = useRef<boolean>(true);
  const slidingUntilRef = useRef<number>(0);
  const gpuModeIntentRef = useRef<GpuMode | null>(null);
  const lastErrToastRef = useRef<{ msg: string; ts: number }>({ msg: "", ts: 0 });
  const statusTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const tdpTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const autoTdpTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const gpuTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const cpuCapTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const rgbTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  const refresh = useCallback(async (forceSyncSliders = false) => {
    try {
      const next = await getState();
      if (!mountedRef.current) return;
      setSt(next);
      if (forceSyncSliders || Date.now() > slidingUntilRef.current) {
        setSplDraft(next.splW);
        setSpptDraft(next.spptW);
        setFpptDraft(next.fpptW);
        if (next.autoTdp) {
          setAutoMinDraft(next.autoTdp.minW);
          setAutoMaxDraft(next.autoTdp.maxW);
        }
        if (next.cpuMaxClockMhz > 0) setCpuCapDraft(next.cpuMaxClockMhz);
        if (next.gpuClockMode === "manual" && next.gpuLockedMaxMhz > 0) {
          setGpuMinDraft(next.gpuLockedMinMhz || next.gpuLockedMaxMhz);
          setGpuMaxDraft(next.gpuLockedMaxMhz);
          if (gpuModeIntentRef.current === "range") {
            setGpuMode("range");
          } else {
            setGpuMode(next.gpuLockedMinMhz === next.gpuLockedMaxMhz ? "fixed" : "range");
          }
        } else {
          gpuModeIntentRef.current = null;
          setGpuMode("auto");
        }
        if (next.rgb) setRgbBrightDraft(next.rgb.brightnessPct);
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

  const scheduleGpuWrite = (lo: number, hi: number) => {
    if (lo === gpuMinDraft && hi === gpuMaxDraft) return;
    slidingUntilRef.current = Date.now() + 900;
    setGpuMinDraft(lo);
    setGpuMaxDraft(hi);
    if (gpuTimerRef.current) clearTimeout(gpuTimerRef.current);
    gpuTimerRef.current = setTimeout(async () => {
      await setGpuClock(lo, hi);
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

  const notify = (res: ActionResult) => {
    if (res?.message) {
      if (!res.ok) {
        // Only pop a Steam toast on real errors, rate-limited so it can never spam
        const now = Date.now();
        if (lastErrToastRef.current.msg !== res.message || now - lastErrToastRef.current.ts > 10000) {
          lastErrToastRef.current = { msg: res.message, ts: now };
          toaster.toast({
            title: "Electron Error",
            body: res.message,
          });
        }
      } else {
        // Silent inline confirmation in the HUD card — zero Steam popup/sound spam
        setStatusFlash(res.message);
        if (statusTimerRef.current) clearTimeout(statusTimerRef.current);
        statusTimerRef.current = setTimeout(() => {
          if (mountedRef.current) setStatusFlash("");
        }, 2200);
      }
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
  const totalW = !st.onAcPower && st.batteryDrawW > 0 ? st.batteryDrawW : Math.max(6, st.apuPowerW + 5.5);
  const peakTemp = Math.max(st.cpuTempC, st.gpuTempC);
  const estMinsAtDraft = st.energyNowWh > 0 ? Math.min(999, Math.round((st.energyNowWh / Math.max(6, splDraft + 5.5)) * 60)) : 0;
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

  return (
    <div className="el-root">
      <style>{QAM_STYLES}</style>

      {/* Pinned Compact Telemetry Header + 4-Tab Bar */}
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

            <div
              style={{
                display: "grid",
                gridTemplateColumns: "repeat(4, minmax(0, 1fr))",
                gap: "4px",
                width: "100%",
              }}
            >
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

            {statusFlash && (
              <div
                style={{
                  marginTop: "5px",
                  paddingTop: "4px",
                  borderTop: "1px solid #16243B",
                  fontSize: "10px",
                  fontWeight: 600,
                  color: "#34D399",
                  overflow: "hidden",
                  textOverflow: "ellipsis",
                  whiteSpace: "nowrap",
                }}
              >
                ✓ {statusFlash}
              </div>
            )}

            {!statusFlash && (st.frametime?.available || st.autoTdp?.enabled) && (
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
                {st.frametime?.available ? (
                  <span style={{ whiteSpace: "nowrap", overflow: "hidden", textOverflow: "ellipsis" }}>
                    <strong style={{ color: "#34D399" }}>{st.frametime.fps.toFixed(0)} FPS</strong>
                    {" "}({st.frametime.low1Fps.toFixed(0)} 1%)
                  </span>
                ) : (
                  <span style={{ color: "#94A3B8", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
                    {st.autoTdp.status}
                  </span>
                )}
                <span style={{ whiteSpace: "nowrap", fontWeight: 700, color: "#22D3EE", flexShrink: 0 }}>
                  {st.frametime?.available
                    ? `${st.frametime.fpsPerWatt.toFixed(2)} FPS/W`
                    : `${st.splW}W cap`}
                </span>
              </div>
            )}
          </div>
        </PanelSectionRow>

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

        {/* 4-Tab Segmented Navigation */}
        <PanelSectionRow>
          <TileGrid cols={4}>
            <TileBtn compact active={tab === "power"} onClick={() => setTab("power")}>
              <FaBolt size={10} />
              <span>Power</span>
            </TileBtn>
            <TileBtn compact active={tab === "tune"} onClick={() => setTab("tune")}>
              <FaSlidersH size={10} />
              <span>Tune</span>
            </TileBtn>
            <TileBtn compact active={tab === "lab"} onClick={() => setTab("lab")}>
              <FaChartLine size={10} />
              <span>Lab</span>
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
          {running.appId && (
            <PanelSection>
              <PanelSectionRow>
                <ToggleField
                  label={`Per-Game: ${running.name}`}
                  description="Saves separate Battery, AC & AutoTDP for this game"
                  checked={st.perGameEnabled}
                  onChange={async (v) => {
                    if (v === st.perGameEnabled) return;
                    notify(await setPerGameEnabled(running.appId!, running.name, v));
                  }}
                />
              </PanelSectionRow>
              {st.perGameEnabled && (
                <PanelSectionRow>
                  <TileGrid cols={2}>
                    <TileBtn onClick={async () => notify(await copySlotProfile("bat_to_ac"))}>
                      Copy BAT → AC
                    </TileBtn>
                    <TileBtn onClick={async () => notify(await copySlotProfile("ac_to_bat"))}>
                      Copy AC → BAT
                    </TileBtn>
                  </TileGrid>
                </PanelSectionRow>
              )}
            </PanelSection>
          )}

          <PanelSection title="Power Profiles">
            <PanelSectionRow>
              <TileGrid cols={2}>
                {st.presets.map((p) => {
                  const active = st.splW === p.splW && !st.autoTdp?.enabled;
                  const meta = PRESET_ACCENTS[p.id] || { color: "#22D3EE", sub: "" };
                  return (
                    <TileBtn
                      key={p.id}
                      tall
                      active={active}
                      accentColor={meta.color}
                      onClick={async () => notify(await applyPreset(p.id))}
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

          <PanelSection title={st.autoTdp?.perGame ? "AutoTDP (Per-Game)" : "AutoTDP (Target FPS)"}>
            <PanelSectionRow>
              <ToggleField
                label="Dynamic AutoTDP"
                description={
                  st.autoTdp?.enabled
                    ? `${st.autoTdp.status}${st.autoTdp.savedWatts > 0 ? ` • -${st.autoTdp.savedWatts}W` : ""}`
                    : "Auto-scales watts to hit target FPS with min battery drain"
                }
                checked={Boolean(st.autoTdp?.enabled)}
                onChange={async (v) => {
                  if (v === Boolean(st.autoTdp?.enabled)) return;
                  notify(await setAutoTdp(v, st.autoTdp?.targetFps ?? 60, autoMinDraft, autoMaxDraft));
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
                        onClick={async () => notify(await setAutoTdp(true, fps, autoMinDraft, autoMaxDraft))}
                      >
                        {fps} FPS
                      </TileBtn>
                    ))}
                  </TileGrid>
                </PanelSectionRow>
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
          </PanelSection>
        </>
      )}

      {/* ==================== TAB 2: TUNE (FANS, CPU, SMT, GPU) ==================== */}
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
                      onClick={async () => notify(await setFanPreset(f.id))}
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
                      onClick={async () => notify(await setFanPreset(f.id))}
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
                onChange={async (v) => {
                  if (v === st.cpuBoost) return;
                  notify(await setCpuBoost(v));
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
                  onChange={async (v) => {
                    if (v === st.smtEnabled) return;
                    notify(await setSmt(v));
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
                onChange={async (v) => {
                  if (v === (st.cpuMaxClockMhz > 0)) return;
                  notify(await setCpuMaxClock(v ? clampVal(cpuCapDraft, cpuSliderMin, cpuSliderMax) : 0));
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
                      onClick={async () => notify(await setCpuEpp(ep.id))}
                    >
                      {ep.label}
                    </TileBtn>
                  ))}
                </TileGrid>
              </div>
            </PanelSectionRow>

            {st.availableGovernors?.length > 1 && (
              <PanelSectionRow>
                <div style={{ width: "100%" }}>
                  <div style={{ fontSize: "10.5px", color: "#94A3B8", marginBottom: "4px" }}>CPU Governor</div>
                  <TileGrid cols={2}>
                    {st.availableGovernors.slice(0, 4).map((gov) => (
                      <TileBtn
                        key={gov}
                        active={st.cpuGovernor === gov}
                        accentColor="#34D399"
                        onClick={async () => notify(await setCpuGovernor(gov))}
                      >
                        {gov}
                      </TileBtn>
                    ))}
                  </TileGrid>
                </div>
              </PanelSectionRow>
            )}
          </PanelSection>

          <PanelSection title="GPU Clock Control">
            <PanelSectionRow>
              <div style={{ width: "100%" }}>
                <div style={{ display: "flex", justifyContent: "space-between", fontSize: "10px", color: "#94A3B8", marginBottom: "4px" }}>
                  <span>Live: <strong style={{ color: "#22D3EE" }}>{st.gpuClockMhz} MHz</strong> ({st.gpuBusyPct}%)</span>
                  {st.vramTotalMb > 0 && (
                    <span>VRAM {(st.vramUsedMb / 1024).toFixed(1)}/{(st.vramTotalMb / 1024).toFixed(0)}G</span>
                  )}
                </div>
                <TileGrid cols={3}>
                  {(["auto", "fixed", "range"] as GpuMode[]).map((m) => (
                    <TileBtn
                      key={m}
                      active={gpuMode === m}
                      onClick={async () => {
                        setGpuMode(m);
                        if (m === "auto") {
                          gpuModeIntentRef.current = null;
                          notify(await setGpuClock(0, 0));
                        } else if (m === "fixed") {
                          gpuModeIntentRef.current = "fixed";
                          const clk = clampVal(gpuMaxDraft, gpuSliderMin, gpuSliderMax);
                          notify(await setGpuClock(clk, clk));
                        } else {
                          gpuModeIntentRef.current = "range";
                          const hi = clampVal(Math.max(gpuMaxDraft, gpuSliderMin + 200), gpuSliderMin + 100, gpuSliderMax);
                          const lo = clampVal(Math.min(gpuMinDraft, hi - 200), gpuSliderMin, hi - 100);
                          setGpuMinDraft(lo);
                          setGpuMaxDraft(hi);
                          notify(await setGpuClock(lo, hi));
                        }
                      }}
                    >
                      {m === "auto" ? "Auto" : m === "fixed" ? "Fixed" : "Range"}
                    </TileBtn>
                  ))}
                </TileGrid>
              </div>
            </PanelSectionRow>

            {gpuMode === "fixed" && (
              <PanelSectionRow>
                <SliderField
                  label={`Fixed GPU Clock: ${gpuMaxDraft} MHz`}
                  value={clampVal(gpuMaxDraft, gpuSliderMin, gpuSliderMax)}
                  min={gpuSliderMin}
                  max={gpuSliderMax}
                  step={100}
                  showValue={false}
                  onChange={(v) => scheduleGpuWrite(v, v)}
                />
              </PanelSectionRow>
            )}

            {gpuMode === "range" && (
              <>
                <PanelSectionRow>
                  <SliderField
                    label={`GPU Min: ${gpuMinDraft} MHz`}
                    value={clampVal(gpuMinDraft, gpuSliderMin, Math.max(gpuSliderMin + 100, gpuMaxDraft))}
                    min={gpuSliderMin}
                    max={Math.max(gpuSliderMin + 100, Math.min(gpuSliderMax, gpuMaxDraft))}
                    step={100}
                    showValue={false}
                    onChange={(v) => scheduleGpuWrite(v, Math.max(v, gpuMaxDraft))}
                  />
                </PanelSectionRow>
                <PanelSectionRow>
                  <SliderField
                    label={`GPU Max: ${gpuMaxDraft} MHz`}
                    value={clampVal(gpuMaxDraft, Math.min(gpuSliderMax - 100, Math.max(gpuSliderMin, gpuMinDraft)), gpuSliderMax)}
                    min={Math.min(gpuSliderMax - 100, Math.max(gpuSliderMin, gpuMinDraft))}
                    max={gpuSliderMax}
                    step={100}
                    showValue={false}
                    onChange={(v) => scheduleGpuWrite(Math.min(v, gpuMinDraft), v)}
                  />
                </PanelSectionRow>
              </>
            )}
          </PanelSection>
        </>
      )}

      {/* ==================== TAB 3: LAB (FPS/W A/B DIFF & OVERLAY) ==================== */}
      {tab === "lab" && (
        <>
          <PanelSection title="Live Efficiency Telemetry">
            <PanelSectionRow>
              <div style={{ ...CARD_STYLE, fontSize: "10.5px", color: "#CBD5E1", lineHeight: 1.55 }}>
                <div style={{ display: "flex", justifyContent: "space-between", gap: "6px" }}>
                  <span>Frametime / FPS</span>
                  <strong style={{ color: st.frametime?.available ? "#34D399" : "#64748B", whiteSpace: "nowrap" }}>
                    {st.frametime?.available
                      ? `${st.frametime.fps.toFixed(0)} FPS • ${st.frametime.frametimeMs.toFixed(1)}ms`
                      : "Waiting for game"}
                  </strong>
                </div>
                <div style={{ display: "flex", justifyContent: "space-between", gap: "6px" }}>
                  <span>1% Low / Efficiency</span>
                  <strong style={{ color: "#22D3EE", whiteSpace: "nowrap" }}>
                    {st.frametime?.available
                      ? `${st.frametime.low1Fps.toFixed(0)} FPS • ${st.frametime.fpsPerWatt.toFixed(2)} FPS/W`
                      : "--"}
                  </strong>
                </div>
                <div style={{ display: "flex", justifyContent: "space-between", gap: "6px" }}>
                  <span>Battery Health</span>
                  <strong style={{ whiteSpace: "nowrap" }}>
                    {st.batteryHealthPct.toFixed(1)}% ({st.energyFullWh.toFixed(1)}Wh{st.batteryCycles > 0 ? ` · ${st.batteryCycles}c` : ""})
                  </strong>
                </div>
                {st.vramTotalMb > 0 && (
                  <div style={{ display: "flex", justifyContent: "space-between", gap: "6px" }}>
                    <span>VRAM Used</span>
                    <strong style={{ color: "#A78BFA", whiteSpace: "nowrap" }}>
                      {(st.vramUsedMb / 1024).toFixed(2)} / {(st.vramTotalMb / 1024).toFixed(1)} GB
                    </strong>
                  </div>
                )}
              </div>
            </PanelSectionRow>
          </PanelSection>

          <PanelSection title="A/B FPS/Watt Diff">
            <PanelSectionRow>
              <div style={{ ...CARD_STYLE, fontSize: "10.5px", color: "#E2E8F0", lineHeight: 1.4 }}>
                {st.efficiency.diffSummary}
              </div>
            </PanelSectionRow>

            {(st.efficiency.slotA || st.efficiency.slotB) && (
              <PanelSectionRow>
                <div style={{ display: "grid", gridTemplateColumns: "repeat(2, minmax(0, 1fr))", gap: "5px", width: "100%" }}>
                  <div style={{ ...KPI_STYLE, textAlign: "left", padding: "6px 7px" }}>
                    <div style={{ fontSize: "8.5px", fontWeight: 700, color: "#34D399", textTransform: "uppercase" }}>
                      Slot A {st.efficiency.slotA ? `(${st.efficiency.slotA.label})` : ""}
                    </div>
                    {st.efficiency.slotA ? (
                      <div style={{ fontSize: "10px", color: "#E2E8F0", lineHeight: 1.4, marginTop: "2px" }}>
                        {st.efficiency.slotA.fpsSamples > 0 && (
                          <div><strong>{st.efficiency.slotA.avgFps.toFixed(0)} FPS</strong> · {st.efficiency.slotA.fpsPerWatt.toFixed(2)}/W</div>
                        )}
                        <div>{st.efficiency.slotA.avgSystemW.toFixed(1)}W · {fmtRuntime(st.efficiency.slotA.estBatteryMinutes)}</div>
                      </div>
                    ) : (
                      <div style={{ fontSize: "10px", color: "#64748B", marginTop: "2px" }}>Empty</div>
                    )}
                  </div>

                  <div style={{ ...KPI_STYLE, textAlign: "left", padding: "6px 7px" }}>
                    <div style={{ fontSize: "8.5px", fontWeight: 700, color: "#22D3EE", textTransform: "uppercase" }}>
                      Slot B {st.efficiency.slotB ? `(${st.efficiency.slotB.label})` : ""}
                    </div>
                    {st.efficiency.slotB ? (
                      <div style={{ fontSize: "10px", color: "#E2E8F0", lineHeight: 1.4, marginTop: "2px" }}>
                        {st.efficiency.slotB.fpsSamples > 0 && (
                          <div><strong>{st.efficiency.slotB.avgFps.toFixed(0)} FPS</strong> · {st.efficiency.slotB.fpsPerWatt.toFixed(2)}/W</div>
                        )}
                        <div>{st.efficiency.slotB.avgSystemW.toFixed(1)}W · {fmtRuntime(st.efficiency.slotB.estBatteryMinutes)}</div>
                      </div>
                    ) : (
                      <div style={{ fontSize: "10px", color: "#64748B", marginTop: "2px" }}>Empty</div>
                    )}
                  </div>
                </div>
              </PanelSectionRow>
            )}

            <PanelSectionRow>
              <TileGrid cols={3}>
                <TileBtn
                  active={st.efficiency.recordingSlot === "A"}
                  accentColor="#34D399"
                  onClick={async () => notify(await startEffSlot("A", `${st.splW}W`))}
                >
                  {st.efficiency.recordingSlot === "A" ? "● Rec A" : "Rec A"}
                </TileBtn>
                <TileBtn
                  active={st.efficiency.recordingSlot === "B"}
                  onClick={async () => notify(await startEffSlot("B", `${st.splW}W`))}
                >
                  {st.efficiency.recordingSlot === "B" ? "● Rec B" : "Rec B"}
                </TileBtn>
                {st.efficiency.recordingSlot ? (
                  <TileBtn variant="warn" onClick={async () => notify(await stopEffSlot())}>
                    Stop
                  </TileBtn>
                ) : (
                  <TileBtn onClick={async () => notify(await clearEffSlots())}>
                    Clear
                  </TileBtn>
                )}
              </TileGrid>
            </PanelSectionRow>
          </PanelSection>

          <PanelSection title="MangoHud Overlay Preset">
            <PanelSectionRow>
              <TileGrid cols={4}>
                {MANGO_PILLS.map((m) => (
                  <TileBtn
                    key={m.id}
                    active={st.mangoPreset === m.id}
                    onClick={async () => notify(await applyMangoHudPreset(m.id))}
                  >
                    {m.label}
                  </TileBtn>
                ))}
              </TileGrid>
            </PanelSectionRow>
          </PanelSection>
        </>
      )}

      {/* ==================== TAB 4: GEAR (CARE, RGB, GUARDS, PROFILES) ==================== */}
      {tab === "gear" && (
        <>
          {st.supportsChargeLimit && (
            <PanelSection title="Battery Care Limit">
              <PanelSectionRow>
                <div style={{ width: "100%" }}>
                  <div style={{ display: "flex", justifyContent: "space-between", fontSize: "10px", color: "#94A3B8", marginBottom: "5px" }}>
                    <span>Max Charge: <strong style={{ color: "#34D399" }}>{st.chargeLimitPct}%</strong></span>
                    <span>{st.batteryBypass ? "⚡ Bypass Active" : st.batteryStatus}</span>
                  </div>
                  <TileGrid cols={4}>
                    {CHARGE_LIMIT_PILLS.map((pct) => (
                      <TileBtn
                        key={pct}
                        active={Math.abs(st.chargeLimitPct - pct) <= 2}
                        accentColor="#34D399"
                        onClick={async () => notify(await setChargeLimit(pct))}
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
                      onClick={async () => notify(await setRgb(m.id, null, null, null))}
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
                      onClick={async () => notify(await setRgb(m.id, null, null, null))}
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
                          onClick={async () => notify(await setRgb("static", sw.hex, null, null))}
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
                    onChange={async (v) => {
                      if (v === Boolean(st.rgb?.sleepAnimation)) return;
                      notify(await setRgb(null, null, null, v));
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
                onChange={async (v) => {
                  if (v === st.resumeReapply) return;
                  notify(await setResumeReapply(v));
                }}
              />
            </PanelSectionRow>

            <PanelSectionRow>
              <ToggleField
                label="TDP Guard (Block Overwrites)"
                description={
                  st.tdpGuard && st.conflicts?.guardEnforcements > 0
                    ? `Active • Blocked ${st.conflicts.guardEnforcements} overwrites`
                    : st.conflicts?.detectedDaemons?.length
                    ? `Detected: ${st.conflicts.detectedDaemons.join(", ")}`
                    : "Re-applies TDP if Steam/PowerStation changes it"
                }
                checked={Boolean(st.tdpGuard)}
                onChange={async (v) => {
                  if (v === Boolean(st.tdpGuard)) return;
                  notify(await setTdpGuard(v));
                }}
              />
            </PanelSectionRow>

            <PanelSectionRow>
              <ToggleField
                label="AC / Battery Auto-Switch"
                description="Auto-boost plugged in, save battery unplugged"
                checked={st.acAutoSwitch}
                onChange={async (v) => {
                  if (v === st.acAutoSwitch) return;
                  notify(await setAcAutoSwitch(v));
                }}
              />
            </PanelSectionRow>

            {st.supportsMcuPowersave && (
              <PanelSectionRow>
                <ToggleField
                  label="ASUS MCU Power Save"
                  checked={st.mcuPowersave}
                  onChange={async (v) => {
                    if (v === st.mcuPowersave) return;
                    notify(await setAsusToggle("mcu_powersave", v));
                  }}
                />
              </PanelSectionRow>
            )}

            {st.supportsBootSound && (
              <PanelSectionRow>
                <ToggleField
                  label="Boot POST Sound"
                  checked={st.bootSound}
                  onChange={async (v) => {
                    if (v === st.bootSound) return;
                    notify(await setAsusToggle("boot_sound", v));
                  }}
                />
              </PanelSectionRow>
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
        </>
      )}
    </div>
  );
}

export default definePlugin(() => {
  // Background Steam app change watcher while Gaming Mode is open
  let lastAppId: string | null = null;
  const appTimer = setInterval(() => {
    const cur = getRunningSteamApp();
    if (cur.appId !== lastAppId) {
      lastAppId = cur.appId;
      setActiveGame(cur.appId, cur.name).catch(() => {});
    }
  }, 2500);

  // Hook SteamOS / Bazzite wake-from-suspend so EC fan curves & TDP never reset after sleep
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
