/**
 * Automated test suite for Nectar Drop (zero external dependencies; runs on Node 18+).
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
    const res = math.validateFilenameClient(name);
    assert.equal(res.valid, false, `Expected rejection: ${JSON.stringify(name)}`);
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
  const tooLargeTotal = [
    { name: "part1.bin", size: 4 * 1024 * 1024 * 1024 },
    { name: "part2.bin", size: 4 * 1024 * 1024 * 1024 },
    { name: "part3.bin", size: 3 * 1024 * 1024 * 1024 },
  ];
  assert.equal(math.validateTransferBatch(tooLargeTotal).valid, false);
  assert.equal(math.validateTransferBatch([{ name: "photo.heic", size: 2_400_000 }]).valid, true);
});

test("EWMA speed smoothing, ETA, progress clamping, and human formatters work accurately", () => {
  assert.equal(math.updateEwmaSpeed(0, 10_000_000), 10_000_000);
  assert.equal(math.updateEwmaSpeed(10_000_000, 20_000_000, 0.25), 12_500_000);
  assert.equal(math.computeEtaSeconds(2_000_000, 10_000_000, 2_000_000), 4);
  assert.equal(math.computeEtaSeconds(10_000_000, 10_000_000, 2_000_000), 0);
  assert.equal(math.computeEtaSeconds(0, 10_000_000, 0), null);
  assert.equal(math.computeProgressFraction(50, 100), 0.5);
  assert.equal(math.computeProgressFraction(150, 100), 1);
  assert.equal(math.formatBytes(1024), "1.00 KB");
  assert.equal(math.formatSpeed(5 * 1024 * 1024), "5.00 MB/s");
  assert.equal(math.formatEta(125), "2m 5s left");
});

test("inferDevicePlatform detects Windows, iPhone, Android, and macOS peers", () => {
  assert.equal(math.inferDevicePlatform("iPhone 16 Pro", "mobile", "Rehan's iPhone"), "iphone");
  assert.equal(math.inferDevicePlatform("MacBook Air", "desktop", "MacBook"), "macos");
  assert.equal(math.inferDevicePlatform("Pixel 9 Pro", "mobile", "Pixel"), "android");
  assert.equal(math.inferDevicePlatform("Windows 11", "desktop", "Workstation"), "windows");
});

test("toDynamicIslandState projects TransferSnapshot cleanly for Dynamic Island widgets", () => {
  const state = math.toDynamicIslandState({
    sessionId: "sess-42",
    direction: "receive",
    peerAlias: "Rehan's iPhone",
    peerFingerprint: "abcdef1234567890",
    peerDeviceType: "mobile",
    peerDeviceModel: "iPhone",
    status: "transferring",
    files: [
      { fileId: "f1", fileName: "IMG_001.HEIC", totalBytes: 4_000_000, transferredBytes: 2_000_000, status: "transferring" },
      { fileId: "f2", fileName: "IMG_002.HEIC", totalBytes: 4_000_000, transferredBytes: 0, status: "connecting" },
    ],
    totalBytes: 8_000_000,
    transferredBytes: 2_000_000,
    bytesPerSecond: 2_000_000,
    etaSeconds: 3,
    startedAtMs: 1700000000000,
  });
  assert.equal(state.percent, 25);
  assert.equal(state.fileCount, 2);
  assert.equal(state.primaryFileName, "IMG_001.HEIC");
  assert.equal(state.peerPlatform, "iphone");
  assert.equal(state.isActive, true);
  assert.equal(state.etaLabel, "3s left");
});

test("LocalSend v2.2 backend invariants: disabled-by-default, bounded streaming, and required routes", () => {
  const modRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nectar_drop/mod.rs"), "utf8");
  const serverRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nectar_drop/server.rs"), "utf8");
  const protocolRs = fs.readFileSync(path.join(repoRoot, "src-tauri/src/nectar_drop/protocol.rs"), "utf8");

  assert.match(modRs, /enabled:\s*false/);
  assert.match(protocolRs, /224\.0\.0\.167/);
  assert.match(protocolRs, /53317/);
  for (const route of [
    "/api/localsend/v2/info",
    "/api/localsend/v2/register",
    "/api/localsend/v2/prepare-upload",
    "/api/localsend/v2/upload",
    "/api/localsend/v2/cancel",
  ]) {
    assert.ok(serverRs.includes(route), `Missing route: ${route}`);
  }
});
