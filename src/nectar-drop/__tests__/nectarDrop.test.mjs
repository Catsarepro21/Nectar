/**
 * Automated verification suite for Nectar Drop (zero external dependencies; runs on Node 18+).
 * Run with: node --test src/nectar-drop/__tests__/nectarDrop.test.mjs
 */

import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import * as helpers from "../companionHelpers.ts";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const dropRoot = path.resolve(__dirname, "..");
const repoRoot = path.resolve(dropRoot, "..", "..");

test("mapCompanionError maps every structured code to plain language without leaking raw errors", () => {
  const codes = [
    "missing_helper",
    "starting",
    "offline",
    "busy",
    "timeout",
    "protocol_mismatch",
    "invalid_paths",
    "invalid_peer",
    "device_unavailable",
    "shutting_down",
    "launch_failed",
    "io_error",
  ];

  for (const code of codes) {
    const mapped = helpers.mapCompanionError({ code });
    assert.equal(mapped.code, code);
    assert.ok(mapped.message.length > 0, `Empty message for ${code}`);
    assert.doesNotMatch(
      mapped.message,
      /nekodrop|pipe|ipc|rust|protocol|radio|win32/i,
      `Message for ${code} must not expose internal jargon: ${mapped.message}`
    );
  }

  assert.equal(helpers.mapCompanionError({ code: "missing_helper" }).action, "reinstall");
  assert.equal(helpers.mapCompanionError({ code: "missing_helper" }).actionLabel, "Reinstall Nectar");
  assert.equal(helpers.mapCompanionError({ code: "starting" }).action, "retry");
  assert.equal(helpers.mapCompanionError({ code: "timeout" }).action, "retry");
  assert.equal(helpers.mapCompanionError({ code: "invalid_paths" }).action, "clear");

  // Unknown raw Rust/IPC error strings must never pass through verbatim.
  const rawLeak = "Win32 named pipe \\\\.\\pipe\\nekodrop-nectar-v1 error 2";
  const fallback = helpers.mapCompanionError(rawLeak);
  assert.equal(fallback.code, "io_error");
  assert.ok(!fallback.message.includes("pipe"));
  assert.ok(!fallback.message.includes("nekodrop"));
});

test("extractDroppedPaths and mergeStagedPaths handle native file paths, file URIs, and deduplication", () => {
  const fromFiles = helpers.extractDroppedPaths({
    files: [
      { path: "C:\\Users\\alex\\Quarterly-Report.pdf" },
      { path: "c:\\users\\alex\\quarterly-report.pdf" },
      { path: "D:\\Clips\\Demo-Clip.mp4" },
    ],
    getData: () => "",
  });
  assert.deepEqual(fromFiles, [
    "C:\\Users\\alex\\Quarterly-Report.pdf",
    "D:\\Clips\\Demo-Clip.mp4",
  ]);

  const fromUri = helpers.extractDroppedPaths({
    files: [],
    getData: (type) =>
      type === "text/uri-list"
        ? "file:///C:/Users/alex/My%20Doc.pdf\r\nfile://remote-host/share/secret.txt\r\n"
        : "",
  });
  assert.deepEqual(fromUri, ["C:\\Users\\alex\\My Doc.pdf"]);

  assert.equal(helpers.getFileName("C:\\Users\\alex\\Quarterly-Report.pdf"), "Quarterly-Report.pdf");
  assert.equal(helpers.getFileName("/tmp/demo.png"), "demo.png");

  const merged = helpers.mergeStagedPaths(
    ["C:\\Users\\alex\\a.txt"],
    ["c:\\users\\alex\\A.txt", "C:\\Users\\alex\\b.txt"]
  );
  assert.deepEqual(merged, ["C:\\Users\\alex\\a.txt", "C:\\Users\\alex\\b.txt"]);
});

test("CompanionPanel enforces direct drop handoff, staged chips, plain copy, and explicit confirmation", () => {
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
  assert.match(companionTsx, /paused = false/);

  // Direct drop handoff: dropzone stages paths and peer card calls runSendFiles directly.
  assert.match(companionTsx, /extractDroppedPaths/);
  assert.match(companionTsx, /stagePaths\(droppedPaths\)/);
  assert.match(companionTsx, /void runSendFiles\(peer, pathsToSend\)/);
  assert.doesNotMatch(companionTsx, /runAction\("companion_open_send",\s*undefined,\s*true\)/);

  // Zero internal NekoDrop/radio jargon in user-facing CompanionPanel copy.
  assert.doesNotMatch(companionTsx, /NekoDrop|Companion is Offline|radio setup|Companion bridge/i);

  // Structured error codes and security invariants in Rust companion.
  assert.match(companionRs, /enum CompanionErrorCode/);
  assert.match(companionRs, /MissingHelper/);
  assert.match(companionRs, /ProtocolMismatch/);
  assert.match(companionRs, /InvalidPaths/);
  assert.match(companionRs, /SECURITY_SQOS_PRESENT|0x0011_0000/);
  assert.match(companionRs, /IPC_LOCK/);
  assert.match(companionRs, /validate_handoff_paths/);
  assert.match(companionRs, /symlink_metadata/);
  assert.match(bridgeCs, /NectarSendFiles/);
  assert.match(bridgeCs, /ReparsePoint/);
  assert.match(bridgeCs, /MessageBox\.Show/);
});

test("Shared notch drag-drop hook decouples Nectar Drop from Shelf and guards Linux", () => {
  const appTsx = fs.readFileSync(path.join(repoRoot, "src/App.tsx"), "utf8");
  const shelfTsx = fs.readFileSync(path.join(repoRoot, "src/components/NotchShelf.tsx"), "utf8");
  const dragHookTs = fs.readFileSync(path.join(repoRoot, "src/hooks/useNotchDragDrop.ts"), "utf8");

  // Native shelf-drag-drop listener extracted out of NotchShelf into useNotchDragDrop.
  assert.doesNotMatch(shelfTsx, /shelf-drag-drop/);
  assert.match(dragHookTs, /shelf-drag-drop/);
  assert.match(dragHookTs, /setup_shelf_drop/);

  // App.tsx enables drag-drop even when panelShelf is disabled, and guards drop behind isLinux.
  assert.match(appTsx, /useNotchDragDrop\(/);
  assert.match(appTsx, /panelShelf \|\| !isLinux/);
  assert.match(appTsx, /if \(m === 'drop' && \(isLinux \|\| !isNotchWindow \|\| settingsLegacyMode\)\) return false;/);
  assert.match(appTsx, /!isLinux && nectarMode === 'drop' && isHovered/);
});

test("Legacy orphaned Nectar Drop panel and test-only Rust module are pruned", () => {
  const mainRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/main.rs"), "utf8");

  assert.equal(fs.existsSync(path.join(repoRoot, "src-tauri/src/nectar_drop")), false);
  assert.doesNotMatch(mainRs, /mod nectar_drop;/);
  assert.equal(fs.existsSync(path.join(dropRoot, "NectarDropPanel.tsx")), false);
  assert.equal(fs.existsSync(path.join(dropRoot, "dropBridge.ts")), false);
  assert.equal(fs.existsSync(path.join(dropRoot, "useNectarDrop.ts")), false);
  assert.equal(fs.existsSync(path.join(dropRoot, "components/TransferProgressRing.tsx")), true);
  assert.equal(fs.existsSync(path.join(dropRoot, "nectarDrop.css")), true);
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
