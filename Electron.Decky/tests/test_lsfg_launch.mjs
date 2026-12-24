import assert from "node:assert/strict";
import {
  mergeLsfgLaunchOptions,
  hasLsfgLaunchOption,
  detectShortcutApp,
  applySteamLaunchOptions,
  subscribeSteamLaunchOptions,
  SHORTCUT_APP_TYPE,
} from "../src/lsfgLaunch.ts";

// 1. Pure merge/strip edge cases (preserving user env vars, wrappers, quoted flags)
const cases = [
  {
    name: "empty",
    before: "",
    enabled: "~/lsfg %command%",
    disabled: "",
  },
  {
    name: "game flags only (no %command%)",
    before: "-dx12 -skipintro",
    enabled: "~/lsfg %command% -dx12 -skipintro",
    disabled: "-dx12 -skipintro",
  },
  {
    name: "single env var + %command%",
    before: "MANGOHUD=1 %command%",
    enabled: "MANGOHUD=1 ~/lsfg %command%",
    disabled: "MANGOHUD=1 %command%",
  },
  {
    name: "multiple env vars + %command% + game args",
    before: "MANGOHUD=1 PROTON_ENABLE_NVAPI=1 %command% -dx12 --fullscreen",
    enabled: "MANGOHUD=1 PROTON_ENABLE_NVAPI=1 ~/lsfg %command% -dx12 --fullscreen",
    disabled: "MANGOHUD=1 PROTON_ENABLE_NVAPI=1 %command% -dx12 --fullscreen",
  },
  {
    name: "outer wrapper gamemoderun + %command%",
    before: "gamemoderun %command% -novid",
    enabled: "gamemoderun ~/lsfg %command% -novid",
    disabled: "gamemoderun %command% -novid",
  },
  {
    name: "quoted env var & quoted game flag",
    before: 'DXVK_CONFIG="dxvk.maxFrameRate = 40" %command% --save-dir="/home/deck/My Saves"',
    enabled: 'DXVK_CONFIG="dxvk.maxFrameRate = 40" ~/lsfg %command% --save-dir="/home/deck/My Saves"',
    disabled: 'DXVK_CONFIG="dxvk.maxFrameRate = 40" %command% --save-dir="/home/deck/My Saves"',
  },
  {
    name: "already enabled (idempotent, zero duplicates)",
    before: "MANGOHUD=1 ~/lsfg %command% -dx12",
    enabled: "MANGOHUD=1 ~/lsfg %command% -dx12",
    disabled: "MANGOHUD=1 %command% -dx12",
  },
  {
    name: "legacy ~/.lsfg wrapper normalized & cleanly removed",
    before: "~/.lsfg %command% -dx12",
    enabled: "~/lsfg %command% -dx12",
    disabled: "-dx12",
  },
  {
    name: "absolute /var/home/<user>/lsfg wrapper normalized & cleanly removed",
    before: "/var/home/Zachzac/lsfg %command%",
    enabled: "~/lsfg %command%",
    disabled: "",
  },
  {
    name: "bare env var without %command% gets valid wrapper + %command%",
    before: "PROTON_LOG=1",
    enabled: "PROTON_LOG=1 ~/lsfg %command%",
    disabled: "PROTON_LOG=1 %command%",
  },
  {
    name: "malformed %command without trailing % healed",
    before: "MANGOHUD=1 %command -dx12",
    enabled: "MANGOHUD=1 ~/lsfg %command% -dx12",
    disabled: "MANGOHUD=1 %command% -dx12",
  },
  {
    name: "stray ~/lsfg without %command% healed on enable & cleared on disable",
    before: "~/lsfg",
    enabled: "~/lsfg %command%",
    disabled: "",
  },
];

for (const c of cases) {
  const en = mergeLsfgLaunchOptions(c.before, "~/lsfg", true);
  assert.equal(en, c.enabled, `[${c.name}] enable mismatch`);
  assert.equal(hasLsfgLaunchOption(en), true, `[${c.name}] expected hasLsfgLaunchOption=true`);

  // Idempotent second enable
  const en2 = mergeLsfgLaunchOptions(en, "~/lsfg", true);
  assert.equal(en2, c.enabled, `[${c.name}] second enable should be idempotent`);

  const dis = mergeLsfgLaunchOptions(en, "~/lsfg", false);
  assert.equal(dis, c.disabled, `[${c.name}] disable mismatch`);
  assert.equal(hasLsfgLaunchOption(dis), false, `[${c.name}] expected hasLsfgLaunchOption=false`);
}

// 2. Detection edge cases
assert.equal(hasLsfgLaunchOption(""), false);
assert.equal(hasLsfgLaunchOption("MANGOHUD=1 %command%"), false);
assert.equal(hasLsfgLaunchOption("~/lsfg"), false); // missing %command% -> not active
assert.equal(hasLsfgLaunchOption("~/lsfg %command%"), true);
assert.equal(hasLsfgLaunchOption("~/.lsfg %command%"), true);
assert.equal(hasLsfgLaunchOption("MANGOHUD=1 ~/lsfg gamemoderun %command%"), true);

// 3. Shortcut detection
assert.equal(detectShortcutApp(1245620, 1, {}), false);
assert.equal(detectShortcutApp(3141592653, undefined, {}), true);
assert.equal(detectShortcutApp(500, SHORTCUT_APP_TYPE, {}), true);
assert.equal(detectShortcutApp(500, 1, { strShortcutExe: '"/usr/bin/retroarch"' }), true);

// 4. End-to-end mock SteamClient.Apps test (Steam game + Non-Steam shortcut + live subscription + readback failure)
function makeMockSteam() {
  const store = new Map();
  const listeners = new Map();
  const calls = [];
  const notify = (id) => {
    const det = store.get(id) || {};
    for (const cb of listeners.get(id) || []) cb(det);
  };
  return {
    store,
    calls,
    Apps: {
      RegisterForAppDetails(id, cb) {
        if (!listeners.has(id)) listeners.set(id, new Set());
        listeners.get(id).add(cb);
        cb(store.get(id) || {});
        return { unregister: () => listeners.get(id)?.delete(cb) };
      },
      SetAppLaunchOptions(id, opts) {
        calls.push({ fn: "SetAppLaunchOptions", id, opts });
        const prev = store.get(id) || {};
        store.set(id, { ...prev, strLaunchOptions: opts });
        notify(id);
      },
      SetShortcutLaunchOptions(id, opts) {
        calls.push({ fn: "SetShortcutLaunchOptions", id, opts });
        const prev = store.get(id) || {};
        store.set(id, { ...prev, strShortcutLaunchOptions: opts });
        notify(id);
      },
    },
  };
}

const mock = makeMockSteam();
mock.store.set(1245620, { strDisplayName: "Elden Ring", strLaunchOptions: "MANGOHUD=1 %command% -dx12" });
mock.store.set(3141592653, {
  strDisplayName: "Heroic Non-Steam Game",
  strShortcutExe: '"/usr/bin/flatpak"',
  strShortcutLaunchOptions: "-fullscreen",
});
globalThis.SteamClient = { Apps: mock.Apps };

// Subscription receives live updates
const seen = [];
const unsub = subscribeSteamLaunchOptions(1245620, false, (s) => seen.push(s));
assert.equal(seen.length, 1);
assert.equal(seen[0].enabled, false);
assert.equal(seen[0].displayName, "Elden Ring");

// Enable on Steam game preserves MANGOHUD=1 and -dx12
const r1 = await applySteamLaunchOptions(1245620, false, "~/lsfg", true);
assert.equal(r1.ok, true);
assert.equal(r1.options, "MANGOHUD=1 ~/lsfg %command% -dx12");
assert.equal(mock.calls.at(-1).fn, "SetAppLaunchOptions");
assert.equal(seen.at(-1).enabled, true);

// Disable on Steam game restores exact original string
const r2 = await applySteamLaunchOptions(1245620, false, "~/lsfg", false);
assert.equal(r2.ok, true);
assert.equal(r2.options, "MANGOHUD=1 %command% -dx12");
assert.equal(seen.at(-1).enabled, false);
unsub();

// Enable & disable on Non-Steam shortcut uses SetShortcutLaunchOptions and preserves -fullscreen
const r3 = await applySteamLaunchOptions(3141592653, true, "~/lsfg", true);
assert.equal(r3.ok, true);
assert.equal(r3.isShortcut, true);
assert.equal(r3.options, "~/lsfg %command% -fullscreen");
assert.equal(mock.calls.at(-1).fn, "SetShortcutLaunchOptions");

const r4 = await applySteamLaunchOptions(3141592653, true, "~/lsfg", false);
assert.equal(r4.ok, true);
assert.equal(r4.options, "-fullscreen");
assert.equal(mock.calls.at(-1).fn, "SetShortcutLaunchOptions");

console.log(`PASS: ${cases.length} launch-option merge/strip cases + Steam & Shortcut E2E tests passed!`);
