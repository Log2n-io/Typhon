// M2 foot-slide AC (README §10): 6 speeds × 8 directions on N distinct models, offline in the page.
// Writes ../generated/m2-foot-slide[-<rig>].json. Usage: node scripts/foot-slide.mjs [count] [medium|large]
import { chromium } from 'playwright-core';
import { writeFileSync } from 'node:fs';

const count = Number(process.argv[2] ?? 10);
const rig = process.argv[3];
const b = await chromium.launch({ headless: true, args: ['--use-angle=d3d11'] });
const p = await b.newPage();
p.on('pageerror', (e) => console.error('pageerror', e.message));
await p.goto('http://127.0.0.1:5331/?n=1');
await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
const speeds = [0.15, 0.3, 0.375, 0.6, 0.8, 1.0]; // × run speed: 0.6 / 1.2 / 1.5 (walk) / 2.4 / 3.2 / 4.0 m/s at 2.3 m
const dirs = [0, 45, 90, 135, 180, -135, -90, -45];
const rows = await p.evaluate(([n, s, d, r]) => window.__avatr.footSlide(n, s, d, r), [count, speeds, dirs, rig]);
await b.close();
for (const r of rows) {
  console.log(`speed ${r.speed.toFixed(3)} dir ${String(r.dirDeg).padStart(5)}  contacts ${String(r.contacts).padStart(4)}  max ${String(r.maxSlideMm).padStart(6)} mm  p95 ${String(r.p95SlideMm).padStart(6)} mm  v ${r.speedMs} foot ${r.footSpeedMs} m/s  ${r.maxSlideMm > 20 ? 'FAIL ' + r.worst : ''}`);
}
writeFileSync(new URL(`../../generated/m2-foot-slide${rig ? '-' + rig : ''}.json`, import.meta.url), JSON.stringify(rows, null, 1));
