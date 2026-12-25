/**
 * Automated verification suite for Nectar Drop (zero external dependencies; runs on Node 18+).
 * Run with: node --test src/nectar-drop/__tests__/nectarDrop.test.mjs
 */

import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import vm from "node:vm";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const dropRoot = path.resolve(__dirname, "..");
const repoRoot = path.resolve(dropRoot, "..", "..");

function loadTransferMath() {
  const tsPath = path.join(dropRoot, "transferMath.ts");
  let src = fs.readFileSync(tsPath, "utf8");
  src = src.replace(/import type \{[\s\S]*?\} from "\.\/types";/g, "");
  src = src.replace(/export interface \w+ \{[\s\S]*?\}/g, "");

  const exportedNames = [];
  src = src.replace(/export (const|function) (\w+)/g, (_, kind, name) => {
    exportedNames.push(name);
    return `${kind} ${name}`;
  });

  src = src
    .replace(/:\s*ReadonlyArray<\{[^}]+\}>/g, "")
    .replace(/\):\s*\{[^}]+\}\s*\{/g, ") {")
    .replace(/\):\s*[A-Za-z0-9_|\s]+\{/g, ") {")
    .replace(
      /(\w+)\??:\s*(string|number|boolean|DeviceType|DevicePlatform|TransferSnapshot)(\s*\|\s*null)?/g,
      "$1"
    );

  const wrapped = `${src}\nmodule.exports = { ${exportedNames.join(", ")} };`;
  const sandbox = { module: { exports: {} }, exports: {} };
  vm.runInNewContext(wrapped, sandbox, { filename: "transferMath.ts" });
  return sandbox.module.exports;
}

const math = loadTransferMath();

test("validateFilenameClient rejects path traversal, reserved Windows names, and BiDi RLO attacks", () => {
  const malicious = [
    "",
    ".",
    "..",
    "../secret.txt",
    "..\\Windows\\System32\\cmd.exe",
    "sub/dir/file.txt",
    "sub\\dir\\file.txt",
    "CON",
    "PRN.txt",
    "AUX",
    "NUL.tar.gz",
    "COM1",
    "LPT9.exe",
    "stream:ads.txt",
    "invoice\u202Egpj.exe",
    "null\x00byte.png",
    "trailing.",
    " leading-space.txt",
    "a".repeat(201) + ".txt",
  ];
  for (const name of malicious) {
    assert.equal(math.validateFilenameClient(name).valid, false);
  }
  for (const name of ["IMG_2048.HEIC", "Quarterly Report (Final).pdf", "archive.tar.gz"]) {
    assert.equal(math.validateFilenameClient(name).valid, true);
  }
});

test("validateTransferBatch enforces file count, single-file size, and total session size caps", () => {
  assert.equal(math.validateTransferBatch([]).valid, false);
  const tooMany = Array.from({ length: 501 }, (_, i) => ({ name: `f${i}.txt`, size: 10 }));
  assert.equal(math.validateTransferBatch(tooMany).valid, false);
  assert.equal(
    math.validateTransferBatch([
      { name: "huge.iso", size: math.DEFAULT_MAX_SINGLE_FILE_BYTES + 1 },
    ]).valid,
    false
  );
  assert.equal(
    math.validateTransferBatch([{ name: "photo.heic", size: 2_400_000 }]).valid,
    true
  );
});

test("EWMA speed, ETA, platform inference, and Dynamic Island projection work accurately", () => {
  assert.equal(math.updateEwmaSpeed(0, 10_000_000), 10_000_000);
  assert.equal(math.updateEwmaSpeed(10_000_000, 20_000_000, 0.25), 12_500_000);
  assert.equal(math.computeEtaSeconds(2_000_000, 10_000_000, 2_000_000), 4);
  assert.equal(math.inferDevicePlatform("iPhone 16 Pro", "mobile", "Rehan's iPhone"), "iphone");
  assert.equal(math.inferDevicePlatform("MacBook Air", "desktop", "MacBook"), "macos");
  assert.equal(math.inferDevicePlatform("Pixel 9 Pro", "mobile", "Pixel"), "android");
  assert.equal(math.inferDevicePlatform("Windows 11", "desktop", "Workstation"), "windows");
});

test("NekoDrop primary integration invariants: local-only pipe, anti-impersonation, disabled by default, zero driver install", () => {
  const rustDir = path.join(repoRoot, "src-tauri/src/nectar_drop");
  const modRs = fs.readFileSync(path.join(rustDir, "mod.rs"), "utf8");
  const nekoRs = fs.readFileSync(path.join(rustDir, "nekodrop.rs"), "utf8");
  const protoRs = fs.readFileSync(path.join(rustDir, "protocol.rs"), "utf8");
  const nekoTestsRs = fs.readFileSync(path.join(rustDir, "nekodrop_tests.rs"), "utf8");
  const panelTsx = fs.readFileSync(path.join(dropRoot, "NectarDropPanel.tsx"), "utf8");
  const radarTsx = fs.readFileSync(path.join(dropRoot, "components/DeviceRadar.tsx"), "utf8");
  const integrationDoc = fs.readFileSync(
    path.join(repoRoot, "docs/nectar-drop/NEKODROP_INTEGRATION.md"),
    "utf8"
  );

  // 1. All providers strictly disabled by default
  assert.match(modRs, /localsend_enabled:\s*false/);
  assert.match(modRs, /nekodrop_client:\s*None/);
  assert.match(modRs, /discovery_worker:\s*None/);
  assert.match(modRs, /http_server:\s*None/);

  // 2. Local-only named-pipe validation & anti-impersonation flags
  assert.match(nekoRs, /pub const NEKODROP_PIPE_PATH:\s*&str\s*=\s*r"\\\\\.\\pipe\\nekodrop"/);
  assert.match(nekoRs, /pub fn validate_local_pipe_path/);
  assert.match(nekoRs, /SECURITY_SQOS_PRESENT/);
  assert.match(nekoRs, /SECURITY_IDENTIFICATION/);
  assert.match(nekoRs, /MAX_PIPE_LINE_BYTES/);

  // 3. Zero automatic driver installation, elevation, or system networking mutations
  const combinedRust = `${modRs}\n${nekoRs}`;
  for (const forbidden of [
    "pnputil",
    "sc.exe",
    "netsh",
    "runas",
    "ShellExecuteW",
    "winawdl_regproxy.inf",
  ]) {
    assert.ok(
      !combinedRust.toLowerCase().includes(forbidden.toLowerCase()),
      `Rust backend must NEVER invoke or bundle system/driver command: ${forbidden}`
    );
  }

  // 4. Native AirDrop primary + Android protocols + LocalSend fallback
  for (const variant of [
    "AirDrop",
    "QuickShare",
    "AndroidMta",
    "XiaomiShare",
    "HuaweiShare",
    "LocalSend",
  ]) {
    assert.ok(protoRs.includes(variant), `Missing ShareProtocol variant: ${variant}`);
  }
  assert.match(radarTsx, /AirDrop/);
  assert.match(radarTsx, /Quick Share/);
  assert.match(radarTsx, /Android MTA/);
  assert.match(radarTsx, /LocalSend/);

  // 5. Reuses Liquid Glass radar and Dynamic Island transfer components
  assert.match(panelTsx, /DeviceRadar/);
  assert.match(panelTsx, /DynamicIslandTransferExpanded/);
  assert.match(panelTsx, /IncomingTransferSheet/);

  // 6. Intel AX210 and GPL-2.0 isolation documented
  assert.match(integrationDoc, /8086:2725/);
  assert.match(integrationDoc, /Platinum/);
  assert.match(integrationDoc, /GPL-2\.0/);

  // 7. All 7 Rust NekoDrop integration tests present
  for (const fnName of [
    "nekodrop_pipe_path_validation_rejects_remote_and_traversal",
    "nekodrop_live_supervisor_state_and_ax210_cards_parsing",
    "nekodrop_device_discovery_maps_airdrop_and_android_protocols",
    "nekodrop_send_progress_and_finished_emits_dynamic_island_snapshots",
    "nekodrop_incoming_request_rejects_malicious_filenames_and_prompts_for_safe_ones",
    "nekodrop_discards_oversized_pipe_line_and_recovers",
    "all_providers_start_disabled_with_zero_background_services",
  ]) {
    assert.ok(nekoTestsRs.includes(`fn ${fnName}()`), `Missing Rust NekoDrop test: ${fnName}`);
  }
});

test("CompanionPanel enforces explicit confirmation, clean disconnect, and secure file handoff", () => {
  const companionTsx = fs.readFileSync(path.join(dropRoot, "CompanionPanel.tsx"), "utf8");
  const companionRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nekodrop_companion.rs"), "utf8");
  const bridgeCs = fs.readFileSync(path.join(repoRoot, "companions/nekodrop/App.NectarBridge.cs"), "utf8");
  
  assert.match(companionTsx, /companion_snapshot/);
  assert.match(companionTsx, /companion_open_send/);
  assert.match(companionTsx, /companion_open_receive/);
  assert.match(companionTsx, /companion_send_to/);
  assert.match(companionTsx, /companion_send_files/);
  assert.match(companionTsx, /sendFilesSupported/);
  assert.match(companionTsx, /handleDisconnect/);
  assert.match(companionTsx, /Review &amp; Accept \/ Decline/);
  assert.doesNotMatch(companionTsx, /autoAccept|auto_accept/i);
  assert.match(companionRs, /SECURITY_SQOS_PRESENT|0x0011_0000/);
  assert.match(companionRs, /IPC_LOCK/);
  assert.match(companionRs, /validate_handoff_paths/);
  assert.match(companionRs, /symlink_metadata/);
  assert.match(bridgeCs, /NectarSendFiles/);
  assert.match(bridgeCs, /ReparsePoint/);
  assert.match(bridgeCs, /MessageBox\.Show/);
    assert.match(companionTsx, /paused = false/);

});


test("Bundled companion is launched only on demand from the application directory", () => {
  const native = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nekodrop_companion.rs"), "utf8");
  const bridge = fs.readFileSync(path.join(repoRoot, "companions/nekodrop/App.NectarBridge.cs"), "utf8");
  const patch = fs.readFileSync(path.join(repoRoot, "companions/nekodrop/Apply-Bridge.ps1"), "utf8");
  assert.match(native, /std::env::current_exe\(\)/);
  assert.match(native, /join\("companion"\)/);
  assert.match(native, /join\("nekodrop.exe"\)/);
  assert.match(native, /Duration::from_secs\(30\)/);
  assert.match(native, /child.try_wait\(\)/);
  assert.match(native, /arg\("--nectar-managed-parent"\)/);
  assert.match(bridge, /parent.WaitForExitAsync\(stop\)/);
  assert.match(patch, /if \(!NectarManaged\) CreateTray\(\)/);
  assert.match(patch, /if \(!NectarManaged\) updates.Start\(\)/);
  assert.match(bridge, /MessageBox\.Show/);
});

test("CompanionPanel handleDisconnect invokes companion_disconnect and sets disconnected state", async () => {
  const companionTsx = fs.readFileSync(path.join(dropRoot, "CompanionPanel.tsx"), "utf8");
  const match = companionTsx.match(/const handleDisconnect = \(\) => \{[\s\S]*?\n  \};/);
  assert.ok(match, "Expected handleDisconnect handler in CompanionPanel.tsx");

  const calls = [];
  const state = {
    manualDisconnect: false,
    status: "connected",
    snapshot: { state: "ready" },
    error: "err",
    hint: "hint",
  };
  const manualDisconnectRef = { current: false };

  const sandbox = {
    manualDisconnectRef,
    sessionStorage: { setItem: () => {} },
    connectionGenerationRef: { current: 0 },
    manualConnectPendingRef: { current: false },
    hasValidSnapshotRef: { current: true },
    consecutiveFailuresRef: { current: 0 },
    offlineRetriesRef: { current: 0 },
    conflictPausedRef: { current: false },
    statusRef: { current: "connected" },
    disconnectPendingRef: { current: null },
    setManualDisconnect: (v) => { state.manualDisconnect = v; },
    setStatus: (v) => { state.status = v; },
    setSnapshot: (v) => { state.snapshot = v; },
    setError: (v) => { state.error = v; },
    setHint: (v) => { state.hint = v; },
    invoke: (cmd, args) => {
      calls.push({ cmd, args });
      return Promise.resolve();
    },
  };

  vm.runInNewContext(`${match[0]}\nhandleDisconnect();`, sandbox, {
    filename: "CompanionPanel.handleDisconnect.js",
  });
  await Promise.resolve();

  assert.equal(manualDisconnectRef.current, true);
  assert.equal(state.manualDisconnect, true);
  assert.equal(state.status, "disconnected");
  assert.equal(state.snapshot, null);
  assert.equal(state.error, "");
  assert.equal(state.hint, "");
  assert.deepEqual(calls, [{ cmd: "companion_disconnect", args: undefined }]);
});

test("Managed companion uses Windows Job Object, explicit shutdown hooks, parent start-time check, and modal exit fallback", () => {
  const cargoToml = fs.readFileSync(path.join(repoRoot, "src-tauri/Cargo.toml"), "utf8");
  const native = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nekodrop_companion.rs"), "utf8");
  const mainWin = fs.readFileSync(path.join(repoRoot, "src-tauri/src/main_windows.rs"), "utf8");
  const commandsRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/commands.rs"), "utf8");
  const updaterRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/updater.rs"), "utf8");
  const bridge = fs.readFileSync(path.join(repoRoot, "companions/nekodrop/App.NectarBridge.cs"), "utf8");

  assert.match(cargoToml, /"Win32_System_JobObjects"/);
  assert.match(native, /JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE/);
  assert.match(native, /CREATE_SUSPENDED/);
  assert.match(native, /Stdio::null\(\)/);
  assert.match(native, /AssignProcessToJobObject/);
  assert.match(native, /ResumeThread/);
  assert.match(native, /pub fn stop_managed\(\)/);
  assert.match(native, /pub async fn companion_disconnect\(\)/);
  assert.match(native, /--nectar-managed-parent-start/);

  assert.match(mainWin, /nekodrop_companion::companion_disconnect/);
  assert.equal(
    (mainWin.match(/nekodrop_companion::stop_managed\(\)/g) || []).length,
    3,
    "main_windows.rs should call stop_managed in ctrl_handler, tray restart, and RunEvent::Exit"
  );
  assert.equal(
    (commandsRs.match(/nekodrop_companion::stop_managed\(\)/g) || []).length,
    3,
    "commands.rs should call stop_managed in restore_taskbar_and_exit, uninstall_nectar, and relaunch_nectar"
  );
  assert.match(updaterRs, /nekodrop_companion::stop_managed\(\)/);

  assert.match(bridge, /--nectar-managed-parent-start/);
  assert.match(bridge, /StartTime\.ToFileTimeUtc\(\)/);
  assert.match(bridge, /TimeSpan\.FromSeconds\(3\)/);
  assert.match(bridge, /Environment\.Exit\(0\)/);
});


test("Companion pipe retries preserve managed job isolation and explicit disconnect", () => {
  const native = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nekodrop_companion.rs"), "utf8");
  const bridge = fs.readFileSync(path.join(repoRoot, "companions/nekodrop/App.NectarBridge.cs"), "utf8");
  const panel = fs.readFileSync(path.join(dropRoot, "CompanionPanel.tsx"), "utf8");
  assert.match(native, /PIPE_OPEN_RETRY_BUDGET/);
  assert.match(native, /MANUAL_DISCONNECTED/);
  assert.match(native, /AssignProcessToJobObject/);
  assert.match(native, /ExchangeError::Busy/);
  assert.match(bridge, /PipeOptions.CurrentUserOnly/);
  assert.match(bridge, /pipe\.Disconnect\(\)/);
  assert.match(panel, /connectionGenerationRef/);
  assert.match(panel, /shouldContinueOfflinePolling/);
});

test("NekoDrop companion discovery checks Windows install paths, exposes in-notch setup, and release workflow bundles nekodrop.exe", () => {
  const native = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nekodrop_companion.rs"), "utf8");
  const mainWin = fs.readFileSync(path.join(repoRoot, "src-tauri/src/main_windows.rs"), "utf8");
  const companionTsx = fs.readFileSync(path.join(dropRoot, "CompanionPanel.tsx"), "utf8");
  const stateTs = fs.readFileSync(path.join(dropRoot, "companionState.ts"), "utf8");
  const releaseYml = fs.readFileSync(path.join(repoRoot, ".github/workflows/release.yml"), "utf8");

  assert.match(native, /fn find_companion_executable\(/);
  assert.match(native, /LOCALAPPDATA/);
  assert.match(native, /ProgramFiles/);
  assert.match(native, /NekoDropCompanion/);
  assert.match(native, /pub async fn companion_open_folder\(/);
  assert.match(mainWin, /nekodrop_companion::companion_open_folder/);

  assert.match(stateTs, /export function isMissingCompanionError\(/);
  assert.match(companionTsx, /Get Companion/);
  assert.match(companionTsx, /Open Folder/);
  assert.match(companionTsx, /Check Again/);
  assert.match(companionTsx, /companion_open_folder/);

  assert.match(releaseYml, /Apply-Bridge\.ps1/);
  assert.match(releaseYml, /dotnet publish upstream-nekodrop\/app\/client\/NekoDrop\.csproj/);
});

test("Semicircular AirDrop radar removes Ready pill, supports drag-hover focus, and merges native LAN peers", () => {
  const companionTsx = fs.readFileSync(path.join(dropRoot, "CompanionPanel.tsx"), "utf8");
  const dropCss = fs.readFileSync(path.join(dropRoot, "nectarDrop.css"), "utf8");
  const liveBannerTsx = fs.readFileSync(path.join(repoRoot, "src/components/NotchLiveBanner.tsx"), "utf8");

  assert.match(companionTsx, /className="nd-semicircle-radar"/);
  assert.match(companionTsx, /className="nd-radar-svg"/);
  assert.match(companionTsx, /className="nd-radar-arc-peers"/);
  assert.match(companionTsx, /className="nd-radar-overflow-row"/);
  assert.match(companionTsx, /Release to send/);
  assert.match(companionTsx, /Searching for nearby devices\.\.\./);
  assert.match(companionTsx, /Enable Native AirDrop/);
  assert.match(companionTsx, /fetchDropPeers/);
  assert.doesNotMatch(companionTsx, /nd-status-pill/);
  assert.doesNotMatch(companionTsx, /nd-dropzone/);
  assert.doesNotMatch(liveBannerTsx, /"Ready"/);
  assert.match(dropCss, /\.nd-semicircle-radar\s*\{/);
  assert.match(dropCss, /\.nd-radar-pill--drop\s*\{/);
});


test("NekoDrop cloaks all nekodrop.exe windows and detects non-bridged upstream companion without popping GUI", () => {
  const servicesRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/services.rs"), "utf8");
  const companionRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nekodrop_companion.rs"), "utf8");

  assert.match(servicesRs, /is_nekodrop_process_path\(&exe_path\)/);
  assert.doesNotMatch(companionRs, /"do":"open-send"/);
  assert.doesNotMatch(companionRs, /"do":"open-receive"/);
  assert.match(companionRs, /non-bridged upstream NekoDrop companion/);
});
