// M2 metrics driver: every scenario at 1 / 10 / 50 characters, offline in the page (correctness: headless is fine).
// Writes ../generated/m2-metrics.json and prints a table. Usage: node scripts/mix-metrics.mjs [url]
import { chromium } from 'playwright-core';
import { writeFileSync } from 'node:fs';

const url = process.argv[2] && process.argv[2].startsWith('http') ? process.argv[2] : 'http://127.0.0.1:5331/?n=1';
const b = await chromium.launch({ headless: true, args: ['--use-angle=d3d11'] });
const p = await b.newPage();
p.on('pageerror', (e) => console.error('pageerror', e.message));
await p.goto(url);
await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
const rows = [];
const ks = (process.argv[3] ?? '1').split(',').map(Number);
const only = process.argv[4] ? process.argv[4].split(',') : null;
for (const name of (only ?? ['walk-hit-4', 'run-attack-hit', 'attack-heavy', 'hit-spam', 'cast-move', 'death', 'point-walk'])) {
  for (const k of ks) for (const n of [1, 10, 50]) {
    const r = await p.evaluate(([name, n, k]) => window.__avatr.mixMetrics(name, n, k), [name, n, k]);
    rows.push(r);
    console.log(`${name.padEnd(15)} k=${k} n=${String(n).padStart(2)}  vel ${r.popRatio.toFixed(2)} accel ${r.accelRatio.toFixed(2)} (${r.maxMixedStepDeg}° vs ${r.maxClipStepDeg}°)  return ${r.additiveReturnDeg}°  phaseΔ ${r.phaseMaxDiff}  aim ${r.aimErrorDeg ?? '-'}°  ${r.usPerCharacter} µs/char  ignored ${r.ignoredEvents}`);
  }
}
await b.close();
if (!only) writeFileSync(new URL('../../generated/m2-metrics.json', import.meta.url), JSON.stringify(rows, null, 1));
