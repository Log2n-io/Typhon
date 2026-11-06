// Merged-structure parity (M5 recommendation as the default render path): renders the same views with ?merge=0
// (thin instances) and ?merge=1 (structure merged per level), compares the pixels and the GL state counts.
// usage: node perf/parity.mjs [outDir]   — needs host 5320 + viewer 5321 up. Not a perf measurement (no window needed).
import { mkdirSync, writeFileSync } from 'node:fs';
import { chromium } from '../../tools/perf-trace/node_modules/playwright-core/index.mjs';

const out = process.argv[2] ?? new URL('../generated/parity/', import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1');
mkdirSync(out, { recursive: true });
const p64 = (preset) => Buffer.from(JSON.stringify({ preset, theme: 'keep', compactness: 0, tiles: 'kit' })).toString('base64url');
const cases = [
  { preset: 'small', seed: 2 },
  { preset: 'medium', seed: 4 },
  { preset: 'large', seed: 7 },
];
const views = ['orbit', 'fp', 'tp'];
const browser = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--enable-gpu', '--ignore-gpu-blocklist', '--window-size=1300,820', '--force-device-scale-factor=1'] });
const results = [];
for (const c of cases) {
  for (const view of views) {
    const row = { preset: c.preset, seed: c.seed, view };
    for (const merge of [0, 1]) {
      const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
      const errors = [];
      page.on('pageerror', (e) => errors.push(e.message));
      await page.goto(`http://127.0.0.1:5321/?seed=${c.seed}&p=${p64(c.preset)}&view=${view === 'orbit' ? 'fp' : view}&lights=8&merge=${merge}&perfState=1`);
      await page.waitForFunction(() => window.__dungn?.ready, null, { timeout: 60000 });
      if (view === 'orbit') await page.evaluate(() => window.__dungn.frameAll());
      await page.evaluate(() => {
        for (const id of ['panel', 'perf', 'status']) {
          const el = document.getElementById(id);
          if (el) el.style.display = 'none';
        }
      });
      await page.waitForTimeout(1500);
      const probe = await page.evaluate(() => window.__dungn.probe());
      const file = `${out}/${c.preset}-${view}-merge${merge}.png`;
      await page.locator('#view').screenshot({ path: file });
      row[`m${merge}`] = { file, errors, draws: probe.glDraws, programs: probe.glProgramSwitches, vao: probe.glVaoBinds, uniforms: probe.glUniformUploads, instances: probe.instances, triangles: probe.triangles, meshes: probe.meshes };
      await page.close();
    }
    results.push(row);
  }
}
await browser.close();
writeFileSync(`${out}/parity.json`, JSON.stringify(results, null, 1));
console.log(JSON.stringify(results.map((r) => ({ case: `${r.preset}/${r.seed}/${r.view}`, draws: `${r.m0.draws}→${r.m1.draws}`, programs: `${r.m0.programs}→${r.m1.programs}`,
  triangles: r.m0.triangles === r.m1.triangles ? r.m0.triangles : `${r.m0.triangles}≠${r.m1.triangles}`, instances: r.m0.instances === r.m1.instances, errors: r.m0.errors.length + r.m1.errors.length }))));
