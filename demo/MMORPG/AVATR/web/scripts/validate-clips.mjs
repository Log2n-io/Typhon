// M1 clip validation driver (README §10): opens the lab, runs window.__avatr.validate() over every character × clip,
// writes ../generated/clip-check[-raw].json and exits 1 on any failure. Correctness only (not perf): headless is fine.
// Usage: node scripts/validate-clips.mjs [--raw] [--url http://127.0.0.1:5331/] [--chars id,id]
import { chromium } from 'playwright-core';
import { mkdirSync, writeFileSync } from 'node:fs';

const args = process.argv.slice(2);
const raw = args.includes('--raw'); // verbatim clips (no retarget): the head-pop "before" numbers
const url = args.includes('--url') ? args[args.indexOf('--url') + 1] : 'http://127.0.0.1:5331/?n=1';
const chars = args.includes('--chars') ? args[args.indexOf('--chars') + 1].split(',') : undefined;

const browser = await chromium.launch({ headless: true, args: ['--use-angle=d3d11', '--enable-gpu'] });
const page = await browser.newPage();
page.on('pageerror', (e) => console.error('pageerror', e.message));
await page.goto(url);
await page.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
const t0 = Date.now();
const result = await page.evaluate((o) => window.__avatr.validate(o), { retarget: !raw, characters: chars });
await browser.close();

const failures = [];
for (const c of result.characters) {
  const why = [];
  if (c.error) why.push(`error: ${c.error}`);
  if (c.failedClips > 0) why.push(`${c.failedClips} clips with issues ${JSON.stringify(c.issueCounts)}, aabb max ×${c.aabbMaxRatio.toFixed(2)}`);
  if (!raw && c.headChestMaxErrMm > 1) why.push(`head–chest err ${c.headChestMaxErrMm.toFixed(2)} mm`);
  if (!c.facing.leftAtPlusX || !c.facing.toesForward) why.push(`facing ${JSON.stringify(c.facing)}`);
  if (c.fkVsBabylonMm > 0.5) why.push(`core FK differs from Babylon by ${c.fkVsBabylonMm.toFixed(2)} mm`);
  if (why.length) failures.push({ id: c.id, why });
}
const summary = {
  mode: raw ? 'verbatim (no retarget)' : 'translation-delta retarget',
  seconds: (Date.now() - t0) / 1000,
  characters: result.characters.length,
  clipsChecked: result.characters.reduce((s, c) => s + c.clips, 0),
  samples: result.characters.reduce((s, c) => s + c.samples, 0),
  failures: failures.length,
  headChestMaxErrMmByRig: Object.fromEntries(
    ['medium', 'large'].map((rig) => [rig, Math.max(0, ...result.characters.filter((c) => c.rig === rig).map((c) => c.headChestMaxErrMm))]),
  ),
  aabbMaxRatio: Math.max(...result.characters.map((c) => c.aabbMaxRatio)),
  fkVsBabylonMaxMm: Math.max(...result.characters.map((c) => c.fkVsBabylonMm)),
};
mkdirSync(new URL('../../generated/', import.meta.url), { recursive: true });
const out = new URL(`../../generated/clip-check${raw ? '-raw' : ''}.json`, import.meta.url);
writeFileSync(out, JSON.stringify({ summary, failures, ...result }, null, 1));
console.log(JSON.stringify({ summary, failures: failures.slice(0, 15) }, null, 1));
process.exit(failures.length ? 1 : 0);
