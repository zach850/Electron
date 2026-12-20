import { useEffect, useState, useCallback, useRef } from "react";
import { callable, definePlugin, toaster } from "@decky/api";
import {
  ButtonItem,
  DropdownItem,
  Focusable,
  PanelSection,
  PanelSectionRow,
  Router,
  SliderField,
  ToggleField,
  staticClasses,
} from "@decky/ui";
import { FaBolt } from "react-icons/fa";

interface PresetDef {
  id: string;
  name: string;
  splW: number;
  spptW: number;
  fpptW: number;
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
  cpuBoost: boolean;
  cpuEpp: string;
  fan1Rpm: number;
  fan2Rpm: number;
  supportsEcFans: boolean;
  ecFansEnabled: boolean;
  fanPreset: string;
  supportsChargeLimit: boolean;
  chargeLimitPct: number;
  supportsBootSound: boolean;
  bootSound: boolean;
  supportsMcuPowersave: boolean;
  mcuPowersave: boolean;
  acAutoSwitch: boolean;
  tdpGuard: boolean;
  activeGameId: string | null;
  activeGameName: string;
  perGameEnabled: boolean;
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

const getState = callable<[], HandheldState>("get_state");
const applyPreset = callable<[preset_id: string], ActionResult>("apply_preset");
const setTdp = callable<[spl: number, sppt?: number, fppt?: number], ActionResult>("set_tdp");
const setFanPreset = callable<[preset: string], ActionResult>("set_fan_preset");
const setCpuBoost = callable<[enabled: boolean], ActionResult>("set_cpu_boost");
const setCpuEpp = callable<[epp: string], ActionResult>("set_cpu_epp");
const setGpuClock = callable<[min_mhz: number, max_mhz: number], ActionResult>("set_gpu_clock");
const setChargeLimit = callable<[pct: number], ActionResult>("set_charge_limit");
const setAsusToggle = callable<[attr: string, enabled: boolean], ActionResult>("set_asus_toggle");
const setAcAutoSwitch = callable<[enabled: boolean], ActionResult>("set_ac_auto_switch");
const setActiveGame = callable<[app_id: string | null, name: string], ActionResult>("set_active_game");
const setPerGameEnabled = callable<[app_id: string, name: string, enabled: boolean], ActionResult>("set_per_game_enabled");
const startEffSlot = callable<[slot: string, label?: string], ActionResult>("start_efficiency_slot");
const stopEffSlot = callable<[], ActionResult>("stop_efficiency_slot");
const applyMangoHudPreset = callable<[preset: string], ActionResult>("apply_mangohud_preset");
const setAutoTdp = callable<[enabled: boolean, target_fps?: number, min_w?: number, max_w?: number], ActionResult>("set_auto_tdp");
const setTdpGuard = callable<[enabled: boolean], ActionResult>("set_tdp_guard");
const dismissTdpConflict = callable<[], ActionResult>("dismiss_tdp_conflict");

const TARGET_FPS_OPTIONS = [
  { data: 30, label: "30 FPS (Max Battery)" },
  { data: 40, label: "40 FPS (40Hz / 120Hz)" },
  { data: 45, label: "45 FPS (Smooth)" },
  { data: 60, label: "60 FPS (Standard)" },
  { data: 90, label: "90 FPS (High Refresh)" },
  { data: 120, label: "120 FPS (VRR Max)" },
];

const EPP_OPTIONS = [
  { data: "power", label: "Power (Max Battery)" },
  { data: "balance_power", label: "Balance Power" },
  { data: "balance_performance", label: "Balance Perf" },
  { data: "performance", label: "Performance" },
];

const FAN_OPTIONS = [
  { data: "auto", label: "Factory EC Auto" },
  { data: "whisper", label: "Whisper (8-pt EC)" },
  { data: "balanced", label: "Balanced (8-pt EC)" },
  { data: "cool", label: "Cool (8-pt EC)" },
  { data: "max", label: "Max Cooling (8-pt EC)" },
];

const MANGO_OPTIONS = [
  { data: "minimal", label: "Minimal Bar (FPS + Battery)" },
  { data: "compact", label: "Compact Handheld Card" },
  { data: "full", label: "Full Frametime Graph" },
];

function fmtRuntime(mins: number): string {
  if (!mins || mins <= 0) return "--";
  const h = Math.floor(mins / 60);
  const m = mins % 60;
  return `${h}h ${m < 10 ? "0" : ""}${m}m`;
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

function Content() {
  const [st, setSt] = useState<HandheldState | null>(null);
  const [showAdvancedTdp, setShowAdvancedTdp] = useState(false);
  const [splDraft, setSplDraft] = useState<number>(17);
  const [spptDraft, setSpptDraft] = useState<number>(22);
  const [fpptDraft, setFpptDraft] = useState<number>(25);
  const [autoMinDraft, setAutoMinDraft] = useState<number>(8);
  const [autoMaxDraft, setAutoMaxDraft] = useState<number>(25);
  const [gpuPinMhz, setGpuPinMhz] = useState(1600);
  const [mangoPreset, setMangoPreset] = useState("minimal");

  const slidingUntilRef = useRef<number>(0);
  const tdpTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const autoTdpTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const gpuTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  const refresh = useCallback(async (forceSyncSliders = false) => {
    try {
      const next = await getState();
      setSt(next);
      if (forceSyncSliders || Date.now() > slidingUntilRef.current) {
        setSplDraft(next.splW);
        setSpptDraft(next.spptW);
        setFpptDraft(next.fpptW);
        if (next.autoTdp) {
          setAutoMinDraft(next.autoTdp.minW);
          setAutoMaxDraft(next.autoTdp.maxW);
        }
        if (next.gpuLockedMaxMhz > 0) setGpuPinMhz(next.gpuLockedMaxMhz);
      }
    } catch {
      // Ignore transient bridge errors
    }
  }, []);

  useEffect(() => {
    const running = getRunningSteamApp();
    setActiveGame(running.appId, running.name).catch(() => {});
    refresh(true);
    const id = setInterval(() => refresh(false), 1500);
    return () => {
      clearInterval(id);
      if (tdpTimerRef.current) clearTimeout(tdpTimerRef.current);
      if (autoTdpTimerRef.current) clearTimeout(autoTdpTimerRef.current);
      if (gpuTimerRef.current) clearTimeout(gpuTimerRef.current);
    };
  }, [refresh]);

  const scheduleAutoTdpRange = (targetFps: number, minW: number, maxW: number) => {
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

  const scheduleGpuPinWrite = (mhz: number) => {
    slidingUntilRef.current = Date.now() + 900;
    setGpuPinMhz(mhz);
    if (gpuTimerRef.current) clearTimeout(gpuTimerRef.current);
    gpuTimerRef.current = setTimeout(async () => {
      await setGpuClock(mhz, mhz);
      refresh(true);
    }, 220);
  };

  const notify = (res: ActionResult) => {
    if (res?.message) {
      toaster.toast({
        title: res.ok ? "Electron" : "Electron Error",
        body: res.message,
      });
    }
    refresh(true);
  };

  if (!st) {
    return (
      <PanelSection title="Electron Handheld">
        <PanelSectionRow>
          <div style={{ fontSize: "12px", color: "#94A3B8" }}>Connecting to Ally X hardware sensors...</div>
        </PanelSectionRow>
      </PanelSection>
    );
  }

  const running = getRunningSteamApp();
  const totalW = !st.onAcPower && st.batteryDrawW > 0 ? st.batteryDrawW : st.apuPowerW;
  const gpuPinned = st.gpuClockMode === "manual" && st.gpuLockedMaxMhz > 0;

  return (
    <div>
      {/* Live Telemetry Header Card */}
      <PanelSection>
        <PanelSectionRow>
          <div
            style={{
              background: "#0B1322",
              border: "1px solid #1E3A5F",
              borderRadius: "10px",
              padding: "10px 12px",
              width: "100%",
              boxSizing: "border-box",
            }}
          >
            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", marginBottom: "6px" }}>
              <span style={{ fontSize: "12px", fontWeight: 700, color: "#22D3EE" }}>
                {st.backend} • {st.onAcPower ? "AC" : "BAT"}
              </span>
              <span style={{ fontSize: "11px", color: "#34D399", fontWeight: 600 }}>
                {st.batteryPct}% • {fmtRuntime(st.estimatedMinutes)}
              </span>
            </div>
            <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: "6px", fontSize: "11.5px", color: "#E2E8F0" }}>
              <div>APU: <strong style={{ color: "#22D3EE" }}>{st.apuPowerW.toFixed(1)}W</strong> ({st.splW}W cap)</div>
              <div>Total: <strong>{totalW.toFixed(1)}W</strong></div>
              <div>Temp: <strong style={{ color: Math.max(st.cpuTempC, st.gpuTempC) >= 82 ? "#FB7185" : "#34D399" }}>
                {st.cpuTempC}°C / {st.gpuTempC}°C
              </strong></div>
              <div>Fans: <strong style={{ color: "#C4B5FD" }}>{st.fan1Rpm} / {st.fan2Rpm}</strong></div>
            </div>
            {st.frametime?.available && (
              <div
                style={{
                  marginTop: "6px",
                  paddingTop: "6px",
                  borderTop: "1px solid #182740",
                  display: "flex",
                  justifyContent: "space-between",
                  fontSize: "11px",
                  color: "#CBD5E1",
                }}
              >
                <span>
                  <strong style={{ color: "#34D399" }}>{st.frametime.fps.toFixed(0)} FPS</strong> (1% {st.frametime.low1Fps.toFixed(0)})
                </span>
                <span>
                  <strong style={{ color: "#22D3EE" }}>{st.frametime.fpsPerWatt.toFixed(2)}</strong> FPS/W
                </span>
              </div>
            )}
          </div>
        </PanelSectionRow>

        {st.conflicts?.conflictDetected && (
          <PanelSectionRow>
            <div
              style={{
                background: "#261A09",
                border: "1px solid #F59E0B",
                borderRadius: "8px",
                padding: "8px 10px",
                width: "100%",
                boxSizing: "border-box",
                fontSize: "11px",
                color: "#FDE68A",
              }}
            >
              <div style={{ fontWeight: 700, marginBottom: "4px" }}>⚠ TDP Conflict Detected</div>
              <div style={{ marginBottom: "6px" }}>{st.conflicts.conflictDetail}</div>
              <Focusable style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: "6px" }} flow-children="horizontal">
                <ButtonItem layout="below" bottomSeparator="none" onClick={async () => notify(await setTdpGuard(true))}>
                  <span style={{ fontSize: "11px", color: "#34D399" }}>Enable Guard</span>
                </ButtonItem>
                <ButtonItem layout="below" bottomSeparator="none" onClick={async () => notify(await dismissTdpConflict())}>
                  <span style={{ fontSize: "11px", color: "#CBD5E1" }}>Dismiss</span>
                </ButtonItem>
              </Focusable>
            </div>
          </PanelSectionRow>
        )}

        {running.appId && (
          <PanelSectionRow>
            <ToggleField
              label={`Per-Game: ${running.name}`}
              description="Separate Battery & AC profile for this game"
              checked={st.perGameEnabled}
              onChange={async (v) => notify(await setPerGameEnabled(running.appId!, running.name, v))}
            />
          </PanelSectionRow>
        )}
      </PanelSection>

      {/* AutoTDP (Target-FPS Dynamic Power Governor) */}
      <PanelSection title="AutoTDP (Target FPS)">
        <PanelSectionRow>
          <ToggleField
            label="AutoTDP Power Governor"
            description={
              st.autoTdp?.enabled
                ? `${st.autoTdp.status}${st.autoTdp.savedWatts > 0 ? ` • Saving ${st.autoTdp.savedWatts}W` : ""}`
                : "Auto-lowers watts to the minimum needed for target FPS"
            }
            checked={Boolean(st.autoTdp?.enabled)}
            onChange={async (v) =>
              notify(await setAutoTdp(v, st.autoTdp?.targetFps ?? 60, autoMinDraft, autoMaxDraft))
            }
          />
        </PanelSectionRow>

        {st.autoTdp?.enabled && (
          <>
            <PanelSectionRow>
              <DropdownItem
                label="Target FPS"
                rgOptions={TARGET_FPS_OPTIONS}
                selectedOption={st.autoTdp.targetFps}
                onChange={async (opt) =>
                  notify(await setAutoTdp(true, Number(opt.data), autoMinDraft, autoMaxDraft))
                }
              />
            </PanelSectionRow>
            <PanelSectionRow>
              <SliderField
                label={`Min TDP Floor: ${autoMinDraft}W`}
                value={autoMinDraft}
                min={st.splMinW}
                max={Math.min(st.splMaxW, autoMaxDraft)}
                step={1}
                showValue={false}
                onChange={(v) => scheduleAutoTdpRange(st.autoTdp.targetFps, v, Math.max(v, autoMaxDraft))}
              />
            </PanelSectionRow>
            <PanelSectionRow>
              <SliderField
                label={`Max TDP Ceiling: ${autoMaxDraft}W`}
                value={autoMaxDraft}
                min={Math.max(st.splMinW, autoMinDraft)}
                max={st.splMaxW}
                step={1}
                showValue={false}
                onChange={(v) => scheduleAutoTdpRange(st.autoTdp.targetFps, Math.min(v, autoMinDraft), v)}
              />
            </PanelSectionRow>
          </>
        )}
      </PanelSection>

      {/* 1-Click Power Presets & TDP */}
      <PanelSection title="Power & TDP">
        <PanelSectionRow>
          <Focusable
            style={{
              display: "grid",
              gridTemplateColumns: "1fr 1fr",
              gap: "6px",
              width: "100%",
            }}
            flow-children="horizontal"
          >
            {st.presets.map((p) => {
              const active = st.splW === p.splW;
              return (
                <ButtonItem
                  key={p.id}
                  layout="below"
                  bottomSeparator="none"
                  onClick={async () => notify(await applyPreset(p.id))}
                >
                  <span style={{ fontSize: "12px", fontWeight: active ? 700 : 500, color: active ? "#22D3EE" : "#F8FAFC" }}>
                    {p.name} ({p.splW}W)
                  </span>
                </ButtonItem>
              );
            })}
          </Focusable>
        </PanelSectionRow>

        <PanelSectionRow>
          <SliderField
            label={`Sustained TDP (SPL): ${splDraft}W`}
            value={splDraft}
            min={st.splMinW}
            max={st.splMaxW}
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
            label="Advanced SPPT / FPPT Boost"
            checked={showAdvancedTdp}
            onChange={setShowAdvancedTdp}
          />
        </PanelSectionRow>

        {showAdvancedTdp && (
          <>
            <PanelSectionRow>
              <SliderField
                label={`2-Min Boost (SPPT): ${spptDraft}W`}
                value={spptDraft}
                min={Math.min(st.spptMaxW, Math.max(st.spptMinW, splDraft))}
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
                value={fpptDraft}
                min={Math.min(st.fpptMaxW, Math.max(st.fpptMinW, spptDraft))}
                max={st.fpptMaxW}
                step={1}
                showValue={false}
                onChange={(v) => scheduleTdpWrite(splDraft, spptDraft, v)}
              />
            </PanelSectionRow>
          </>
        )}
      </PanelSection>

      {/* 8-Point EC Fan Curves */}
      {st.supportsEcFans && (
        <PanelSection title="8-Point EC Fans (0% CPU)">
          <PanelSectionRow>
            <DropdownItem
              label="Hardware Fan Curve"
              rgOptions={FAN_OPTIONS}
              selectedOption={st.ecFansEnabled ? st.fanPreset : "auto"}
              onChange={async (opt) => notify(await setFanPreset(String(opt.data)))}
            />
          </PanelSectionRow>
        </PanelSection>
      )}

      {/* CPU & GPU Tuning */}
      <PanelSection title="CPU & GPU Efficiency">
        <PanelSectionRow>
          <ToggleField
            label="CPU Turbo Boost"
            description="Turn OFF for cooler temps & more GPU headroom"
            checked={st.cpuBoost}
            onChange={async (v) => notify(await setCpuBoost(v))}
          />
        </PanelSectionRow>

        <PanelSectionRow>
          <DropdownItem
            label="AMD P-State EPP"
            rgOptions={EPP_OPTIONS}
            selectedOption={st.cpuEpp}
            onChange={async (opt) => notify(await setCpuEpp(String(opt.data)))}
          />
        </PanelSectionRow>

        <PanelSectionRow>
          <ToggleField
            label="Manual GPU Clock Pin"
            description={gpuPinned ? `Pinned at ${st.gpuLockedMaxMhz} MHz` : "Dynamic Auto"}
            checked={gpuPinned}
            onChange={async (v) => notify(await setGpuClock(v ? gpuPinMhz : 0, v ? gpuPinMhz : 0))}
          />
        </PanelSectionRow>

        {gpuPinned && (
          <PanelSectionRow>
            <SliderField
              label={`GPU Clock: ${gpuPinMhz} MHz`}
              value={gpuPinMhz}
              min={st.gpuMinRangeMhz}
              max={st.gpuMaxRangeMhz}
              step={100}
              showValue={false}
              onChange={(v) => scheduleGpuPinWrite(v)}
            />
          </PanelSectionRow>
        )}
      </PanelSection>

      {/* A/B Battery-Life & FPS/Watt Efficiency Diff */}
      <PanelSection title="A/B FPS/Watt Diff">
        <PanelSectionRow>
          <div style={{ fontSize: "11.5px", color: "#CBD5E1", lineHeight: "1.4" }}>
            {st.efficiency.diffSummary}
          </div>
        </PanelSectionRow>
        {(st.efficiency.slotA || st.efficiency.slotB) && (
          <PanelSectionRow>
            <div style={{ fontSize: "10.5px", color: "#94A3B8", width: "100%", lineHeight: "1.45" }}>
              {st.efficiency.slotA && (
                <div>
                  <strong style={{ color: "#34D399" }}>A ({st.efficiency.slotA.label}):</strong>{" "}
                  {st.efficiency.slotA.fpsSamples > 0
                    ? `${st.efficiency.slotA.avgFps.toFixed(0)} FPS (${st.efficiency.slotA.fpsPerWatt.toFixed(2)} FPS/W) • `
                    : ""}
                  {st.efficiency.slotA.avgSystemW.toFixed(1)}W • {fmtRuntime(st.efficiency.slotA.estBatteryMinutes)}
                </div>
              )}
              {st.efficiency.slotB && (
                <div>
                  <strong style={{ color: "#22D3EE" }}>B ({st.efficiency.slotB.label}):</strong>{" "}
                  {st.efficiency.slotB.fpsSamples > 0
                    ? `${st.efficiency.slotB.avgFps.toFixed(0)} FPS (${st.efficiency.slotB.fpsPerWatt.toFixed(2)} FPS/W) • `
                    : ""}
                  {st.efficiency.slotB.avgSystemW.toFixed(1)}W • {fmtRuntime(st.efficiency.slotB.estBatteryMinutes)}
                </div>
              )}
            </div>
          </PanelSectionRow>
        )}
        <PanelSectionRow>
          <Focusable style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: "6px", width: "100%" }} flow-children="horizontal">
            <ButtonItem layout="below" bottomSeparator="none" onClick={async () => notify(await startEffSlot("A", `${st.splW}W`))}>
              <span style={{ fontSize: "11.5px", color: st.efficiency.recordingSlot === "A" ? "#34D399" : "#F8FAFC" }}>
                {st.efficiency.recordingSlot === "A" ? "● Rec A" : "Record A"}
              </span>
            </ButtonItem>
            <ButtonItem layout="below" bottomSeparator="none" onClick={async () => notify(await startEffSlot("B", `${st.splW}W`))}>
              <span style={{ fontSize: "11.5px", color: st.efficiency.recordingSlot === "B" ? "#22D3EE" : "#F8FAFC" }}>
                {st.efficiency.recordingSlot === "B" ? "● Rec B" : "Record B"}
              </span>
            </ButtonItem>
          </Focusable>
        </PanelSectionRow>
        {st.efficiency.recordingSlot && (
          <PanelSectionRow>
            <ButtonItem layout="below" onClick={async () => notify(await stopEffSlot())}>
              Stop Capture
            </ButtonItem>
          </PanelSectionRow>
        )}
      </PanelSection>

      {/* Battery Care, Guard & Overlay */}
      <PanelSection title="Battery Care, Guard & Overlay">
        <PanelSectionRow>
          <ToggleField
            label="TDP Guard (Block Daemon Overwrites)"
            description={
              st.conflicts?.detectedDaemons?.length
                ? `Detected: ${st.conflicts.detectedDaemons.join(", ")}`
                : "Re-applies Electron TDP if Steam/PowerStation overwrites it"
            }
            checked={Boolean(st.tdpGuard)}
            onChange={async (v) => notify(await setTdpGuard(v))}
          />
        </PanelSectionRow>

        <PanelSectionRow>
          <ToggleField
            label="AC / Battery Auto-Switch"
            description="Auto-boost on USB-C, save battery unplugged"
            checked={st.acAutoSwitch}
            onChange={async (v) => notify(await setAcAutoSwitch(v))}
          />
        </PanelSectionRow>

        {st.supportsChargeLimit && (
          <PanelSectionRow>
            <ToggleField
              label="80% Battery Care Limit"
              description={`Health: ${st.batteryHealthPct.toFixed(1)}% • Current max: ${st.chargeLimitPct}%`}
              checked={st.chargeLimitPct <= 85}
              onChange={async (v) => notify(await setChargeLimit(v ? 80 : 100))}
            />
          </PanelSectionRow>
        )}

        {st.supportsMcuPowersave && (
          <PanelSectionRow>
            <ToggleField
              label="ASUS MCU Power Save"
              checked={st.mcuPowersave}
              onChange={async (v) => notify(await setAsusToggle("mcu_powersave", v))}
            />
          </PanelSectionRow>
        )}

        {st.supportsBootSound && (
          <PanelSectionRow>
            <ToggleField
              label="Boot POST Sound"
              checked={st.bootSound}
              onChange={async (v) => notify(await setAsusToggle("boot_sound", v))}
            />
          </PanelSectionRow>
        )}

        <PanelSectionRow>
          <DropdownItem
            label="MangoHud Handheld Preset"
            rgOptions={MANGO_OPTIONS}
            selectedOption={mangoPreset}
            onChange={async (opt) => {
              const v = String(opt.data);
              setMangoPreset(v);
              notify(await applyMangoHudPreset(v));
            }}
          />
        </PanelSectionRow>
      </PanelSection>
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
    },
  };
});
