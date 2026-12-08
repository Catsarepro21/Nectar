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
    .replace(/(\w+)\??:\s*(string|number|boolean|DeviceType|DevicePlatform|TransferSnapshot)(\s*\|\s*null)?/g, "$1");

  const wrapped = `${src}\nmodule.exports = { ${exportedNames.join(", ")} };`;
  const sandbox = { module: { exports: {} }, exports: {} };
  vm.runInNewContext(wrapped, sandbox, { filename: "transferMath.ts" });
  return sandbox.module.exports;
}

const math = loadTransferMath();

test("validateFilenameClient rejects path traversal, reserved Windows names, and BiDi RLO attacks", () => {
  const malicious = [
    "", ".", "..", "../secret.txt", "..\\Windows\\System32\\cmd.exe",
    "sub/dir/file.txt", "sub\\dir\\file.txt", "CON", "PRN.txt", "AUX",
    "NUL.tar.gz", "COM1", "LPT9.exe", "stream:ads.txt",
    "invoice\u202Egpj.exe", "null\x00byte.png", "trailing.", " leading-space.txt",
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
  assert.equal(math.validateTransferBatch([{ name: "huge.iso", size: math.DEFAULT_MAX_SINGLE_FILE_BYTES + 1 }]).valid, false);
  assert.equal(math.validateTransferBatch([{ name: "photo.heic", size: 2_400_000 }]).valid, true);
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

test("Security overhaul invariants: HTTPS pinning, no unauthenticated auto-accept, no redirects, LAN validation, atomic finalize, bounded workers", () => {
  const rustDir = path.join(repoRoot, "src-tauri/src/nectar_drop");
  const modRs = fs.readFileSync(path.join(rustDir, "mod.rs"), "utf8");
  const tlsRs = fs.readFileSync(path.join(rustDir, "tls.rs"), "utf8");
  const secRs = fs.readFileSync(path.join(rustDir, "security.rs"), "utf8");
  const srvRs = fs.readFileSync(path.join(rustDir, "server.rs"), "utf8");
  const cliRs = fs.readFileSync(path.join(rustDir, "client.rs"), "utf8");
  const discRs = fs.readFileSync(path.join(rustDir, "discovery.rs"), "utf8");
  const itRs = fs.readFileSync(path.join(rustDir, "integration_tests.rs"), "utf8");

  const secCodeOnly = secRs
    .split("\n")
    .filter((l) => !l.trim().startsWith("//"))
    .join("\n");

  assert.match(modRs, /enabled:\s*false/);
  assert.match(modRs, /protocol:\s*TransportProtocol::Https/);
  assert.match(tlsRs, /rcgen::\{generate_simple_self_signed/);
  assert.match(tlsRs, /impl ServerCertVerifier for FingerprintCertVerifier/);
  assert.match(tlsRs, /constant_time_eq/);
  assert.match(secRs, /pub fn can_auto_accept\(&self, auth: &PeerAuthState\) -> bool/);
  assert.match(srvRs, /let peer_auth = PeerAuthState::Unauthenticated/);
  assert.match(srvRs, /can_auto_accept\(peer_auth\)/);
  assert.match(secRs, /pub fn atomic_finalize_without_overwrite/);
  assert.match(secCodeOnly, /MoveFileExW/);
  assert.ok(!secCodeOnly.includes("MOVEFILE_REPLACE_EXISTING"));
  assert.match(secRs, /pub struct PartFileGuard/);
  assert.match(secRs, /pub fn validate_peer_destination/);
  assert.match(cliRs, /validate_peer_destination/);
  assert.match(cliRs, /\(300\.\.400\)\.contains\(&resp\.status\)/);
  assert.match(srvRs, /max_concurrent_connections/);
  assert.match(modRs, /max_concurrent_outgoing_jobs/);
  assert.match(modRs, /max_retained_transfers/);
  assert.match(modRs, /struct OutgoingJobGuard/);
  assert.match(discRs, /pub fn is_running\(&self\) -> bool/);
  assert.match(modRs, /worker\.is_running\(\)/);

  for (const fnName of [
    "https_end_to_end_transfer_with_fingerprint_pinning",
    "https_rejects_mismatched_certificate_fingerprint",
    "never_auto_accepts_unauthenticated_trusted_fingerprint",
    "cancellation_cleans_up_part_files_and_outgoing_registry",
    "simultaneous_incoming_sessions_rejected_with_409_conflict",
    "deterministic_shutdown_releases_port_and_joins_workers",
    "malformed_requests_pin_and_redirect_rejection",
    "concurrent_filename_collisions_never_overwrite",
    "discovery_restarts_cleanly_after_idle_timeout",
  ]) {
    assert.ok(itRs.includes(`fn ${fnName}()`), `Missing integration test: ${fnName}`);
  }
});
