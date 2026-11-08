// M1 smoke check: open the client, wait for streaming to settle, report HUD text + console errors, screenshot.
// Usage: node scripts/smoke.mjs [url] [out.png]   (needs `npm run dev` and asset serve on 5300)
import { createRequire } from 'node:module';

const require = createRequire(new URL('../../RENDR/package.json', import.meta.url));
const { chromium } = require('playwright-core');

const url = process.argv[2] ?? 'http://localhost:5351/';
const out = process.argv[3] ?? 'smoke.png';
// Persistent profile (arg 4): a second run proves the store survives a browser restart (D26).
import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
const profile = process.argv[4] ?? mkdtempSync(join(tmpdir(), 'clint-smoke-'));
const opts = { channel: 'chrome', headless: false, args: ['--window-size=1280,760'], viewport: { width: 1280, height: 720 } };
const browser = await chromium.launchPersistentContext(profile, opts);
try {
  const page = await browser.newPage();
  const errors = [];
  page.on('console', (m) => (m.type() === 'error' || m.type() === 'warning') && errors.push(m.text() + ' ' + (m.location()?.url ?? '')));
  page.on('pageerror', (e) => errors.push(String(e)));
  // D26 audit: every network request the page makes for world or asset bytes (a warm store should make none but pointers).
  const net = new Map();
  page.on('request', (r) => {
    const u = new URL(r.url());
    if (u.pathname.startsWith('/world/') || u.pathname.startsWith('/asset-serve/')) net.set(u.pathname, (net.get(u.pathname) ?? 0) + 1);
  });
  await page.goto(url);
  const t0 = Date.now();
  let hud = '';
  while (Date.now() - t0 < 60_000) {
    hud = await page.evaluate(() => document.getElementById('hud')?.textContent ?? '');
    const status = await page.evaluate(() => document.getElementById('status')?.textContent ?? '');
    if (status) throw new Error(status);
    if (hud.includes(' idle')) break;
    await page.waitForTimeout(500);
  }
  await page.waitForTimeout(Number(process.env.SETTLE_MS ?? 1500));
  if (process.env.WALK_MS) {
    // Scripted walk: W held, with a jump halfway (exercises prediction, AVATR locomotion, the camera).
    await page.click('#view', { position: { x: 640, y: 360 }, button: 'middle' }).catch(() => {});
    await page.keyboard.down('KeyW');
    await page.waitForTimeout(Number(process.env.WALK_MS) / 2);
    await page.keyboard.press('Space');
    await page.waitForTimeout(Number(process.env.WALK_MS) / 2);
    await page.keyboard.up('KeyW');
    await page.waitForTimeout(500);
  }
  hud = await page.evaluate(() => document.getElementById('hud')?.textContent ?? '');
  await page.screenshot({ path: out });
  console.log(hud);
  if (process.env.EVAL) console.log('eval:', JSON.stringify(await page.evaluate(process.env.EVAL)));
  console.log(`network reads of world/asset files: ${net.size}${net.size ? ' e.g. ' + [...net.keys()].slice(0, 5).join(' ') : ''}`);
  console.log(`settled in ${((Date.now() - t0) / 1000).toFixed(1)} s; console errors: ${errors.length}`);
  for (const e of errors.slice(0, 10)) console.log('  ' + e);
} finally {
  await browser.close();
}
