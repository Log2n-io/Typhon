// Clip analysis table (README §4.7) → ../generated/clips.json, the curation input for ASSET (`animset.clips[]`).
// Usage: node scripts/clip-table.mjs
import { chromium } from 'playwright-core';
import { writeFileSync } from 'node:fs';

const b = await chromium.launch({ headless: true, args: ['--use-angle=d3d11'] });
const p = await b.newPage();
p.on('pageerror', (e) => console.error('pageerror', e.message));
await p.goto('http://127.0.0.1:5331/?n=1');
await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
const t = await p.evaluate(() => window.__avatr.clipTable());
await b.close();
writeFileSync(new URL('../../generated/clips.json', import.meta.url), JSON.stringify(t, null, 1));
for (const [rig, r] of Object.entries(t)) {
  let n = 0, cyc = 0;
  for (const clips of Object.values(r.animsets)) for (const [name, c] of Object.entries(clips)) {
    n++;
    if (c.natural_speed_mps > 0) { cyc++; console.log(`${rig} ${name.padEnd(28)} ${c.natural_speed_mps} m/s dir ${c.direction} loop ${c.loop}`); }
  }
  console.log(`${rig}: ${n} clips, ${cyc} with a gait (mannequin height ${r.height_m} m)`);
}
