/**
 * Automated verification suite for Orbit switcher surface & theme token integration.
 * Run with: node --test src/__tests__/orbitTheme.test.mjs
 */

import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const srcDir = path.resolve(__dirname, "..");

const orbitMain = fs.readFileSync(path.join(srcDir, "orbit-main.tsx"), "utf8");
const orbitCss = fs.readFileSync(path.join(srcDir, "orbit.css"), "utf8");

test("orbit-main.tsx imports surfaces.css and initializes theme without notch/dock backdrop", () => {
  assert.match(
    orbitMain,
    /import\s+["']\.\/surfaces\.css["'];/,
    "src/orbit-main.tsx must import ./surfaces.css for shared glass tokens"
  );
  assert.match(
    orbitMain,
    /import\s+["']\.\/orbit\.css["'];/,
    "src/orbit-main.tsx must import ./orbit.css"
  );
  assert.match(
    orbitMain,
    /initTheme\(\s*\)/,
    "src/orbit-main.tsx must call initTheme() without enabling the notch/dock wallpaper backdrop"
  );
  assert.doesNotMatch(
    orbitMain,
    /initTheme\(\s*\{\s*backdrop\s*:\s*true/,
    "Orbit is a floating window and must not enable the notch/dock wallpaper backdrop cache"
  );
});

test("orbit.css defines rules for all four Nectar surface modes and light-mode glass variants", () => {
  for (const selector of [
    /:root\.style-solid\s+\.orbit\b/,
    /:root\.style-material\s+\.orbit\b/,
    /:root\.style-frosted\s+\.orbit\b/,
    /:root\.style-frosted\.light-mode\s+\.orbit\b/,
    /:root\.style-liquid\s+\.orbit\b/,
    /:root\.style-liquid\.light-mode\s+\.orbit\b/,
  ]) {
    assert.match(orbitCss, selector, `src/orbit.css is missing surface selector matching ${selector}`);
  }
});

test("orbit.css uses shared theme and surface tokens instead of opaque static shell gradients", () => {
  for (const token of [
    "--nectar-bg",
    "--nectar-bg-panel",
    "--nectar-border",
    "--nectar-group-bg",
    "--nectar-accent",
    "--surface-outline",
    "--liquid-specular-top",
    "--liquid-depth-shadow",
  ]) {
    assert.ok(orbitCss.includes(token), `src/orbit.css should reference theme/surface token ${token}`);
  }

  for (const forbidden of [
    "rgba(38,42,55,.97)",
    "rgba(15,18,27,.97)",
    "#eef0f6",
    "#cfd4df",
  ]) {
    assert.ok(
      !orbitCss.toLowerCase().includes(forbidden.toLowerCase()),
      `src/orbit.css must not hardcode legacy opaque static gradient color ${forbidden}`
    );
  }
});
