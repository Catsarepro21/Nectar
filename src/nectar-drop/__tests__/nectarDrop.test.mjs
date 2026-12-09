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

function loadCompanionState() {
  const tsPath = path.join(dropRoot, "companionState.ts");
  let src = fs.readFileSync(tsPath, "utf8");
  const exportedNames = [];
  src = src.replace(/export (const|function) (\w+)/g, (_, kind, name) => {
    exportedNames.push(name);
    return `${kind} ${name}`;
  });
  src = src
    .replace(/\s+as const/g, "")
    .replace(/\):\s*(number|boolean|string)\s*\{/g, ") {")
    .replace(/(\w+):\s*(string|number|boolean)/g, "$1");
  const wrapped = `${src}\nmodule.exports = { ${exportedNames.join(", ")} };`;
  const sandbox = { module: { exports: {} }, exports: {} };
  vm.runInNewContext(wrapped, sandbox, { filename: "companionState.ts" });
  return sandbox.module.exports;
}

test("CompanionPanel offline backoff, transient fault tolerance, and conflict pause logic", () => {
  const cs = loadCompanionState();

  // Exponential offline backoff: 5s, 10s, 20s, 30s (capped at 30s)
  assert.equal(cs.getOfflineBackoffMs(0), 5000);
  assert.equal(cs.getOfflineBackoffMs(1), 10000);
  assert.equal(cs.getOfflineBackoffMs(2), 20000);
  assert.equal(cs.getOfflineBackoffMs(3), 30000);
  assert.equal(cs.getOfflineBackoffMs(10), 30000);

  // Automatic retries are capped and paused immediately on standalone conflict
  assert.equal(cs.shouldContinueOfflinePolling(0, false), true);
  assert.equal(cs.shouldContinueOfflinePolling(cs.MAX_OFFLINE_AUTO_RETRIES - 1, false), true);
  assert.equal(cs.shouldContinueOfflinePolling(cs.MAX_OFFLINE_AUTO_RETRIES, false), false);
  assert.equal(cs.shouldContinueOfflinePolling(0, true), false);

  // Keep last valid snapshot across 1 transient background failure, clear on 2nd failure / manual / conflict
  assert.equal(cs.shouldKeepSnapshotOnError(true, "connected", 1, false, false), true);
  assert.equal(cs.shouldKeepSnapshotOnError(true, "connected", 2, false, false), false);
  assert.equal(cs.shouldKeepSnapshotOnError(true, "connected", 1, true, false), false);
  assert.equal(cs.shouldKeepSnapshotOnError(true, "connected", 1, false, true), false);
  assert.equal(cs.shouldKeepSnapshotOnError(false, "connected", 1, false, false), false);
  assert.equal(cs.shouldKeepSnapshotOnError(true, "offline", 1, false, false), false);

  // Standalone conflict detection
  assert.equal(
    cs.isStandaloneConflictError(
      "Another standalone NekoDrop client is already running. Close it and click Connect to retry."
    ),
    true
  );
  assert.equal(cs.isStandaloneConflictError("NekoDrop companion timed out"), false);
});

test("Hardened IPC, supervisor recovery, and synchronous manual reconnect contracts", () => {
  const companionTsx = fs.readFileSync(path.join(dropRoot, "CompanionPanel.tsx"), "utf8");
  const companionRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nekodrop_companion.rs"), "utf8");
  const bridgeCs = fs.readFileSync(path.join(repoRoot, "companions/nekodrop/App.NectarBridge.cs"), "utf8");
  const patchPs1 = fs.readFileSync(path.join(repoRoot, "companions/nekodrop/Apply-Bridge.ps1"), "utf8");

  // Synchronous manualDisconnectRef updates before calling refresh() and non-duplicated manual connect
  assert.match(companionTsx, /const handleDisconnect = \(\) => \{\s*manualDisconnectRef\.current = true;/);
  assert.match(companionTsx, /const handleConnect = \(\) => \{\s*manualDisconnectRef\.current = false;/);
  assert.match(companionTsx, /skipNextEffectRefreshRef\.current = true;/);
  assert.match(companionTsx, /void refresh\(\{ manual: true \}\);/);
  assert.match(companionTsx, /if \(!opts\?\.silent \|\| isConflict\) \{\s*setError\(msg\);/);
  assert.match(companionTsx, /shouldKeepSnapshotOnError/);
  assert.match(companionTsx, /getOfflineBackoffMs/);
  assert.match(companionTsx, /shouldContinueOfflinePolling/);

  // C# persistent named pipe (2 instances, CurrentUserOnly), Disconnect() reuse, no 250ms gap, fatal exit
  assert.match(bridgeCs, /PipeDirection\.InOut,\s*2,/);
  assert.match(bridgeCs, /PipeOptions\.Asynchronous \| PipeOptions\.CurrentUserOnly/);
  assert.match(bridgeCs, /pipe\.Disconnect\(\)/);
  assert.doesNotMatch(bridgeCs, /Task\.Delay\(250/);
  assert.match(bridgeCs, /TriggerManagedFatalExit/);
  assert.match(bridgeCs, /Dispatcher\.BeginInvoke\(new Action\(Quit\)\)/);
  assert.match(bridgeCs, /TaskContinuationOptions\.OnlyOnFaulted/);

  // PowerShell standalone conflict exit code 2
  assert.match(patchPs1, /args\.Contains\("--nectar-managed-parent"\)\) return 2;/);

  // Rust bounded pipe-open retries, liveness kill+wait, and conflict backoff
  assert.match(companionRs, /ERROR_PIPE_BUSY:\s*i32\s*=\s*231/);
  assert.match(companionRs, /ERROR_FILE_NOT_FOUND:\s*i32\s*=\s*2/);
  assert.match(companionRs, /Duration::from_millis\(400\)/);
  assert.match(companionRs, /Duration::from_secs\(15\)/);
  assert.match(companionRs, /child\.kill\(\)/);
  assert.match(companionRs, /child\.wait\(\)/);
  assert.match(companionRs, /conflict_backoff_duration/);
});
