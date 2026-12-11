#!/usr/bin/env node
import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { createRequire } from "node:module";

const outIdx = process.argv.indexOf("--out");
const outDir = path.resolve(outIdx !== -1 && process.argv[outIdx + 1] ? process.argv[outIdx + 1] : process.argv[2] || "screenshots/latest");
const distDir = path.resolve("dist");
const port = Number(process.env.PREVIEW_PORT || 4173);
const previewHost = process.env.PREVIEW_HOST || "127.0.0.1";
const baseUrl = `http://${previewHost}:${port}/preview.html`;

fs.mkdirSync(outDir, { recursive: true });

const MIME = {
  ".html": "text/html; charset=utf-8",
  ".js": "application/javascript; charset=utf-8",
  ".mjs": "application/javascript; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".svg": "image/svg+xml",
  ".png": "image/png",
  ".jpg": "image/jpeg",
  ".woff2": "font/woff2",
  ".json": "application/json",
};

function startStaticServer() {
  return new Promise((resolve, reject) => {
    const srv = http.createServer((req, res) => {
      const urlPath = decodeURIComponent((req.url || "/").split("?")[0]);
      const rel = urlPath === "/" ? "preview.html" : urlPath.replace(/^\/+/, "");
      const filePath = path.resolve(distDir, rel);
      if (!filePath.startsWith(distDir) || !fs.existsSync(filePath) || fs.statSync(filePath).isDirectory()) {
        res.writeHead(404);
        res.end("Not Found");
        return;
      }
      const ext = path.extname(filePath).toLowerCase();
      res.writeHead(200, { "Content-Type": MIME[ext] || "application/octet-stream" });
      fs.createReadStream(filePath).pipe(res);
    });
    srv.on("error", reject);
    srv.listen(port, "127.0.0.1", () => resolve(srv));
  });
}

async function loadPlaywright() {
  const candidates = [
    process.env.PLAYWRIGHT_MODULE,
    "playwright",
    "playwright-core",
  ].filter(Boolean);
  for (const mod of candidates) {
    try {
      const m = await import(mod);
      return m.chromium || m.default?.chromium;
    } catch {
      try {
        const req = createRequire(import.meta.url);
        const m = req(mod);
        if (m?.chromium) return m.chromium;
      } catch {
        // try next
      }
    }
  }
  throw new Error("Could not load playwright or playwright-core");
}

function findChromeExecutable() {
  if (process.env.PLAYWRIGHT_USE_BUNDLED === "1") return undefined;
  const candidates = [
    process.env.CHROMIUM_PATH,
    "/usr/bin/chromium",
    "/usr/bin/google-chrome",
    "/usr/bin/chromium-browser",
  ].filter(Boolean);
  for (const p of candidates) {
    if (fs.existsSync(p)) return p;
  }
  return undefined;
}

const server = await startStaticServer();

try {
  const chromium = await loadPlaywright();
  const executablePath = findChromeExecutable();
  const browser = await chromium.launch({
    headless: true,
    ...(executablePath ? { executablePath } : {}),
    args: [
      "--no-sandbox",
      "--disable-setuid-sandbox",
      "--disable-dev-shm-usage", "--no-proxy-server",
      ...(previewHost !== "127.0.0.1" ? [`--host-resolver-rules=MAP ${previewHost} 127.0.0.1`] : []),
    ],
  });

  const context = await browser.newContext({
    viewport: { width: Number(process.env.VIEWPORT_WIDTH || 1280), height: Number(process.env.VIEWPORT_HEIGHT || 800) },
    deviceScaleFactor: Number(process.env.SCALE || 2),
    ignoreHTTPSErrors: true,
  });
  const page = await context.newPage();
  page.on("pageerror", (err) => console.error("PAGEERROR:", err.message));
  page.on("console", (msg) => {
    if (msg.type() === "error") console.error("CONSOLE ERROR:", msg.text());
  });

  const capture = async (name, url, afterLoad) => {
    await page.goto(url, { waitUntil: "networkidle" });
    await page.waitForTimeout(700);
    if (afterLoad) {
      await afterLoad(page);
      await page.waitForTimeout(550);
    }
    const dest = path.join(outDir, `${name}.png`);
    await page.screenshot({ path: dest, fullPage: false });
    console.log(`Captured ${name}.png`);
  };

  const hoverNotch = async (p) => {
    const notch = p.locator(".nectar").first();
    await notch.waitFor({ state: "visible", timeout: 5000 });
    const box = await notch.boundingBox();
    if (box) {
      await p.mouse.move(box.x + box.width / 2, box.y + Math.min(box.height / 2, 18));
      await p.waitForTimeout(650);
    }
  };

  const clickNotchTab = async (p, labelRegex) => {
    await hoverNotch(p);
    const direct = p.locator(".nectar-tab-bar button, .notch-nav button").filter({ hasText: labelRegex }).first();
    if (await direct.count()) {
      await direct.click();
      return;
    }
    const moreBtn = p.locator("button[aria-label*='More'], .notch-more-btn, .nectar-more-btn").first();
    if (await moreBtn.count()) {
      await moreBtn.click();
      await p.waitForTimeout(250);
      const item = p.locator(".notch-more-menu button, .nectar-more-menu button").filter({ hasText: labelRegex }).first();
      if (await item.count()) await item.click();
    }
  };

  // 1. Notch Collapsed
  await capture("01-notch-collapsed", `${baseUrl}?surface=notch&bare=1&expanded=0`);

  // 2. Notch Expanded — Status
  await capture("02-notch-status", `${baseUrl}?surface=notch&bare=1`, async (p) => {
    await clickNotchTab(p, /status/i);
  });

  // 3. Notch Expanded — Command Center
  await capture("03-notch-command-center", `${baseUrl}?surface=notch&bare=1`, async (p) => {
    await clickNotchTab(p, /control|command/i);
  });

  // 4. Notch Expanded — Music
  await capture("04-notch-music", `${baseUrl}?surface=notch&bare=1`, async (p) => {
    await clickNotchTab(p, /music|media/i);
  });

  // 5. Notch Expanded — Notifications
  await capture("05-notch-notifications", `${baseUrl}?surface=notch&bare=1`, async (p) => {
    await clickNotchTab(p, /alerts|notif/i);
  });

  // 6. Notch Expanded — Hardware
  await capture("06-notch-hardware", `${baseUrl}?surface=notch&bare=1`, async (p) => {
    await clickNotchTab(p, /hardware|system|perf/i);
  });

  // 7. Notch Expanded — Nectar Drop
  await capture("07-notch-drop", `${baseUrl}?surface=notch&bare=1`, async (p) => {
    await clickNotchTab(p, /drop/i);
  });

  // 8. Dock
  await capture("08-dock", `${baseUrl}?surface=dock&bare=1`, async (p) => {
    const dock = p.locator(".dock").first();
    if (await dock.count()) {
      const box = await dock.boundingBox();
      if (box) {
        await p.mouse.move(box.x + box.width * 0.42, box.y + box.height / 2);
        await p.waitForTimeout(550);
      }
    }
  });

  // 9. Settings — Appearance
  await capture("09-settings-appearance", `${baseUrl}?surface=settings&bare=1`, async (p) => {
    const tab = p.locator(".sidebar-tab").filter({ hasText: /appearance/i }).first();
    if (await tab.count()) await tab.click();
  });

  // 10. Settings — Notch
  await capture("10-settings-notch", `${baseUrl}?surface=settings&bare=1`, async (p) => {
    const tab = p.locator(".sidebar-tab").filter({ hasText: /notch/i }).first();
    if (await tab.count()) await tab.click();
  });

  // 11. Calendar Window
  await capture("11-calendar", `${baseUrl}?surface=calendar&bare=1`);

  // 12. Overlay HUD (Volume)
  await capture("12-overlay-hud", `${baseUrl}?surface=overlay&bare=1`);

  // 13. Spotlight Search & Productivity (Deep Abyssal Glass)
  await capture("13-notch-search-productivity", `${baseUrl}?surface=notch&bare=1`, async (p) => {
    await clickNotchTab(p, /search/i);
  });

  // 14. Kinetic Orbit Circular Alt+Tab (Deep Abyssal Glass)
  await capture("14-orbit-dark", `${baseUrl}?surface=orbit&bare=1&theme=dark&wall=abyssal`);

  // 15. Kinetic Orbit Circular Alt+Tab (Daylight Sea Glass)
  await capture("15-orbit-light", `${baseUrl}?surface=orbit&bare=1&theme=light&wall=seaday`);

  // 16. Floating Dock — Daylight Sea Glass (Light Theme, Bright Wallpaper, Idle)
  await capture("16-dock-light-idle", `${baseUrl}?surface=dock&bare=1&theme=light&wall=seaday`);

  // 17. Control Center — Daylight Sea Glass (Light Theme, Bright Wallpaper)
  await capture("17-command-center-light", `${baseUrl}?surface=notch&bare=1&theme=light&wall=seaday`, async (p) => {
    await clickNotchTab(p, /control|command/i);
  });

  // 18. Settings Appearance — Daylight Sea Glass + Busy Wallpaper Check
  await capture("18-settings-light-busy", `${baseUrl}?surface=settings&bare=1&theme=light&wall=busy`, async (p) => {
    const tab = p.locator(".sidebar-tab").filter({ hasText: /appearance/i }).first();
    if (await tab.count()) await tab.click();
  });

  await browser.close();
  console.log(`All screenshots saved to ${outDir}`);
} finally {
  server.close();
}
