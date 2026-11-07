// Lab smoke test (M4 AC): load each world in a private headless Chrome (own user-data dir, never the shared MCP profile),
// walk forward 2 s, require 0 console errors and a moving hero, save a screenshot per world.
// Usage: node scripts/lab-smoke.mjs <outDir>   (the lab dev server must be running: npm run lab)
import { createRequire } from 'node:module';
import { mkdtempSync, mkdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const require = createRequire(import.meta.url);
const { chromium } = require('../../../tools/perf-trace/node_modules/playwright-core');
const out = process.argv[2] ?? 'lab-shots';
mkdirSync(out, { recursive: true });
const profile = mkdtempSync(join(tmpdir(), 'motor-lab-'));
const ctx = await chromium.launchPersistentContext(profile, {
  channel: 'chrome',
  headless: true,
  viewport: { width: 1280, height: 720 },
  args: ['--enable-unsafe-swiftshader', '--use-angle=swiftshader'],
});
let failed = 0;
for (const world of ['kit', 'terra-hills', 'lake', 'synthetic', 'dungeon']) {
  const page = await ctx.newPage();
  const errors = [];
  page.on('console', (m) => m.type() === 'error' && errors.push(m.text()));
  page.on('pageerror', (e) => errors.push(String(e)));
  await page.goto(`http://127.0.0.1:5320/?world=${world}`);
  await page.waitForFunction(() => (document.getElementById('hud')?.textContent ?? '').includes('pos'), null, { timeout: 30000 });
  const before = await page.evaluate(() => document.getElementById('hud').textContent);
  await page.click('canvas');
  await page.keyboard.down('KeyW');
  await page.waitForTimeout(2000);
  await page.keyboard.up('KeyW');
  const after = await page.evaluate(() => document.getElementById('hud').textContent);
  await page.screenshot({ path: join(out, `lab-${world}.png`) });
  const pos = (t) => (t.match(/pos (\S+) (\S+) (\S+)/) ?? []).slice(1).map(Number);
  const [a, b] = [pos(before), pos(after)];
  const moved = a.length === 3 && b.length === 3 ? Math.hypot(b[0] - a[0], b[2] - a[2]) : 0;
  const ok = errors.length === 0 && moved > 0.5;
  failed += ok ? 0 : 1;
  console.log(`${ok ? 'OK  ' : 'FAIL'} ${world}: moved ${moved.toFixed(2)} m, console errors ${errors.length}${errors.length ? ': ' + errors.slice(0, 3).join(' | ') : ''}`);
  console.log(`     ${after.split('\n').slice(2, 5).join(' / ')}`);
  await page.close();
}
await ctx.close();
rmSync(profile, { recursive: true, force: true });
process.exit(failed ? 1 : 0);
