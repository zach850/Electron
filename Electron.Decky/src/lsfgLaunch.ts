/**
 * Non-destructive Steam launch-option helpers for 1-Tap Lossless Scaling (lsfg-vk).
 * Supports both regular Steam apps and Non-Steam shortcuts, preserving all existing
 * environment variables, outer wrappers (gamemoderun, mangohud), and game arguments.
 */

export interface LaunchToken {
  raw: string;
  value: string;
}

export interface SteamAppDetailsLike {
  strDisplayName?: string;
  strLaunchOptions?: string;
  strShortcutLaunchOptions?: string;
  strShortcutExe?: string;
}

export interface LaunchOptionsSnapshot {
  appId: number;
  isShortcut: boolean;
  displayName?: string;
  options: string;
  enabled: boolean;
}

export const COMMAND_TOKEN = "%command%";
export const SHORTCUT_APP_TYPE = 1073741824; // EAppType.Shortcut (0x40000000)
export const SHORTCUT_MIN_APPID = 2147483648; // 0x80000000

const KNOWN_WRAPPER_TOKENS = new Set([
  "~/lsfg",
  "~/.lsfg",
  "~/.local/bin/lsfg",
  "~/.local/bin/lsfg-vk-experimental",
]);

const ABSOLUTE_WRAPPER_RE =
  /^\/(?:var\/)?(?:home|Users)\/[^/]+\/(?:\.?lsfg|\.local\/bin\/(?:lsfg|lsfg-vk-experimental))$/;

const ENV_ASSIGNMENT_RE = /^[A-Za-z_][A-Za-z0-9_]*=/;

function decodeToken(raw: string): string {
  let out = "";
  let quote: "'" | '"' | null = null;
  for (let i = 0; i < raw.length; i++) {
    const ch = raw[i];
    if (ch === "\\" && quote !== "'" && i + 1 < raw.length) {
      out += raw[++i];
    } else if (quote) {
      if (ch === quote) quote = null;
      else out += ch;
    } else if (ch === "'" || ch === '"') {
      quote = ch;
    } else {
      out += ch;
    }
  }
  return out;
}

export function tokenizeLaunchOptions(options: string): LaunchToken[] {
  const tokens: LaunchToken[] = [];
  let start = -1;
  let quote: "'" | '"' | null = null;
  let escaped = false;

  const push = (end: number) => {
    if (start < 0) return;
    const raw = options.slice(start, end);
    tokens.push({ raw, value: decodeToken(raw) });
    start = -1;
  };

  for (let i = 0; i < options.length; i++) {
    const ch = options[i];
    if (start < 0) {
      if (/\s/.test(ch)) continue;
      start = i;
    }
    if (escaped) {
      escaped = false;
    } else if (ch === "\\" && quote !== "'") {
      escaped = true;
    } else if (quote) {
      if (ch === quote) quote = null;
    } else if (ch === "'" || ch === '"') {
      quote = ch;
    } else if (/\s/.test(ch)) {
      push(i);
    }
  }
  push(options.length);
  return tokens;
}

function serializeTokens(tokens: LaunchToken[]): string {
  return tokens.map((t) => t.raw).join(" ");
}

function isCommandToken(token: LaunchToken): boolean {
  return token.value.toLowerCase() === COMMAND_TOKEN;
}

function isMalformedCommandToken(token: LaunchToken): boolean {
  const lower = token.value.toLowerCase();
  return lower === "%command" || lower === "command%";
}

function normalizeCommandTokens(tokens: LaunchToken[]): void {
  for (const t of tokens) {
    if (isCommandToken(t) || isMalformedCommandToken(t)) {
      t.raw = COMMAND_TOKEN;
      t.value = COMMAND_TOKEN;
    }
  }
}

export function isLsfgWrapperToken(value: string, wrapperToken = "~/lsfg"): boolean {
  const decoded = decodeToken(value).trim();
  return (
    decoded === wrapperToken ||
    KNOWN_WRAPPER_TOKENS.has(decoded) ||
    ABSOLUTE_WRAPPER_RE.test(decoded)
  );
}

export function normalizeLaunchOptions(options: string): string {
  return serializeTokens(tokenizeLaunchOptions(options || ""));
}

export function hasLsfgLaunchOption(options: string, wrapperToken = "~/lsfg"): boolean {
  const tokens = tokenizeLaunchOptions(options || "");
  const cmdIdx = tokens.findIndex(isCommandToken);
  if (cmdIdx <= 0) return false;
  for (let i = 0; i < cmdIdx; i++) {
    if (isLsfgWrapperToken(tokens[i].value, wrapperToken)) return true;
  }
  return false;
}

export function mergeLsfgLaunchOptions(
  existing: string,
  wrapperToken: string,
  enable: boolean
): string {
  const wrap = (wrapperToken || "~/lsfg").trim();
  const tokens = tokenizeLaunchOptions(existing || "");
  normalizeCommandTokens(tokens);

  if (enable) {
    let cmdIdx = tokens.findIndex(isCommandToken);
    if (cmdIdx >= 0) {
      // Remove any old/duplicate wrapper tokens before %command%
      const cleaned = tokens.filter((t, idx) => idx >= cmdIdx || !isLsfgWrapperToken(t.value, wrap));
      cmdIdx = cleaned.findIndex(isCommandToken);
      cleaned.splice(cmdIdx, 0, { raw: wrap, value: wrap });
      return serializeTokens(cleaned);
    }

    // No %command% present: strip any stray wrapper tokens first
    const cleaned = tokens.filter((t) => !isLsfgWrapperToken(t.value, wrap));
    // Insert after leading KEY=VAL env assignments so exec "$@" never tries to exec an assignment
    let insertAt = 0;
    while (insertAt < cleaned.length && ENV_ASSIGNMENT_RE.test(cleaned[insertAt].value)) {
      insertAt++;
    }
    cleaned.splice(
      insertAt,
      0,
      { raw: wrap, value: wrap },
      { raw: COMMAND_TOKEN, value: COMMAND_TOKEN }
    );
    return serializeTokens(cleaned);
  }

  // Disable: strip recognized wrapper tokens before %command% (or anywhere if no %command%)
  const cmdIdx = tokens.findIndex(isCommandToken);
  const prefixLimit = cmdIdx >= 0 ? cmdIdx : tokens.length;
  const cleaned = tokens.filter((t, idx) => idx >= prefixLimit || !isLsfgWrapperToken(t.value, wrap));
  // If %command% is now at index 0 (nothing precedes it), drop the redundant %command% token
  if (cleaned.length > 0 && isCommandToken(cleaned[0])) {
    cleaned.shift();
  }
  return serializeTokens(cleaned);
}

export function detectShortcutApp(
  appId: number,
  appType?: number,
  details?: SteamAppDetailsLike
): boolean {
  return (
    appType === SHORTCUT_APP_TYPE ||
    Boolean(details?.strShortcutExe) ||
    appId >= SHORTCUT_MIN_APPID
  );
}

export function extractLaunchOptions(details: SteamAppDetailsLike | undefined, isShortcut: boolean): string {
  if (!details) return "";
  return isShortcut ? details.strShortcutLaunchOptions || "" : details.strLaunchOptions || "";
}

interface SteamAppsBridge {
  RegisterForAppDetails?: (appId: number, cb: (details: SteamAppDetailsLike) => void) => { unregister?: () => void };
  SetAppLaunchOptions?: (appId: number, opts: string) => void;
  SetShortcutLaunchOptions?: (appId: number, opts: string) => void;
}

function getSteamApps(): SteamAppsBridge | undefined {
  return (globalThis as unknown as { SteamClient?: { Apps?: SteamAppsBridge } }).SteamClient?.Apps;
}

export function subscribeSteamLaunchOptions(
  appId: number,
  initialIsShortcut: boolean,
  onUpdate: (snap: LaunchOptionsSnapshot) => void
): () => void {
  const apps = getSteamApps();
  if (!Number.isSafeInteger(appId) || appId <= 0 || !apps?.RegisterForAppDetails) {
    return () => {};
  }
  let active = true;
  let reg: { unregister?: () => void } | undefined;
  const unsub = () => {
    active = false;
    try {
      reg?.unregister?.();
    } catch {
      // ignore unregister errors
    }
  };
  try {
    reg = apps.RegisterForAppDetails(appId, (details) => {
      if (!active) return;
      const isShortcut = detectShortcutApp(appId, initialIsShortcut ? SHORTCUT_APP_TYPE : undefined, details);
      const options = extractLaunchOptions(details, isShortcut);
      onUpdate({
        appId,
        isShortcut,
        displayName: details?.strDisplayName || undefined,
        options,
        enabled: hasLsfgLaunchOption(options),
      });
    });
    if (!active) unsub();
  } catch {
    return () => {};
  }
  return unsub;
}

export function readSteamLaunchOptions(
  appId: number,
  initialIsShortcut: boolean,
  timeoutMs = 2500
): Promise<LaunchOptionsSnapshot> {
  return new Promise((resolve, reject) => {
    const apps = getSteamApps();
    if (!Number.isSafeInteger(appId) || appId <= 0) {
      reject(new Error("Invalid Steam App ID"));
      return;
    }
    if (!apps?.RegisterForAppDetails) {
      reject(new Error("Steam app-details API unavailable"));
      return;
    }
    let settled = false;
    let unsub = () => {};
    const timer = setTimeout(() => {
      if (settled) return;
      settled = true;
      unsub();
      reject(new Error("Timed out reading Steam launch options"));
    }, timeoutMs);

    unsub = subscribeSteamLaunchOptions(appId, initialIsShortcut, (snap) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      unsub();
      resolve(snap);
    });
  });
}

export async function applySteamLaunchOptions(
  appId: number,
  initialIsShortcut: boolean,
  wrapperToken: string,
  enable: boolean
): Promise<{ ok: boolean; options: string; isShortcut: boolean; changed: boolean; message?: string }> {
  const apps = getSteamApps();
  if (!apps) {
    return { ok: false, options: "", isShortcut: initialIsShortcut, changed: false, message: "SteamClient Apps API unavailable" };
  }

  let current: LaunchOptionsSnapshot;
  try {
    current = await readSteamLaunchOptions(appId, initialIsShortcut);
  } catch (err) {
    return {
      ok: false,
      options: "",
      isShortcut: initialIsShortcut,
      changed: false,
      message: err instanceof Error ? err.message : String(err),
    };
  }

  const next = mergeLsfgLaunchOptions(current.options, wrapperToken, enable);
  if (normalizeLaunchOptions(next) === normalizeLaunchOptions(current.options)) {
    return { ok: true, options: current.options, isShortcut: current.isShortcut, changed: false };
  }

  const setter = current.isShortcut ? apps.SetShortcutLaunchOptions : apps.SetAppLaunchOptions;
  if (!setter) {
    return {
      ok: false,
      options: current.options,
      isShortcut: current.isShortcut,
      changed: false,
      message: current.isShortcut
        ? "Steam shortcut launch-options API unavailable"
        : "Steam launch-options API unavailable",
    };
  }

  try {
    setter.call(apps, appId, next);
  } catch (err) {
    return {
      ok: false,
      options: current.options,
      isShortcut: current.isShortcut,
      changed: false,
      message: err instanceof Error ? err.message : String(err),
    };
  }

  // Verify Steam accepted the new launch options (up to 1.5s readback)
  const expectedNorm = normalizeLaunchOptions(next);
  const deadline = Date.now() + 1500;
  while (Date.now() <= deadline) {
    try {
      const check = await readSteamLaunchOptions(appId, current.isShortcut, 500);
      if (normalizeLaunchOptions(check.options) === expectedNorm) {
        return { ok: true, options: check.options, isShortcut: check.isShortcut, changed: true };
      }
    } catch {
      // retry until deadline
    }
    await new Promise((r) => setTimeout(r, 120));
  }

  return {
    ok: false,
    options: current.options,
    isShortcut: current.isShortcut,
    changed: false,
    message: "Steam did not confirm launch options update",
  };
}
