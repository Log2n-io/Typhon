// M2 recordings: every scenario at 1 and 10 characters, each beside its event-free twin (left = mixed, right = twin),
// instanced path, lod0 (full detail: the lab has no per-instance LOD before M3), 1280×720 webm via Playwright's recorder. Correctness evidence, not timing.
// Usage: node scripts/record.mjs [seconds] [url-base]   → ../../doc/design/AVATR/img/m2-<scenario>-<n>.webm
import { chromium } from 'playwright-core';
import { mkdirSync, readdirSync, renameSync, rmSync } from 'node:fs';

const seconds = Number(process.argv[2] ?? 10);
const base = process.argv[3] ?? 'http://127.0.0.1:5331/';
const tmp = new URL('../../generated/rec/', import.meta.url);
const out = new URL('../../../doc/design/AVATR/img/', import.meta.url);
mkdirSync(tmp, { recursive: true });
const scenarios = process.argv[4] ? process.argv[4].split(',') : ['walk-hit-4', 'run-attack-hit', 'attack-heavy', 'hit-spam', 'cast-move', 'death', 'point-walk'];
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--window-size=1300,820'] });
for (const s of scenarios) {
  for (const n of [1, 10]) {
    const ctx = await b.newContext({ viewport: { width: 1280, height: 720 }, recordVideo: { dir: tmp.pathname.slice(1), size: { width: 1280, height: 720 } } });
    const p = await ctx.newPage();
    await p.goto(`${base}?n=${n}&twin=1&inst=1&lod=0&px=${n === 1 ? 330 : 170}&scenario=${s}`);
    await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
    await p.addStyleTag({ content: '#panel{display:none!important} #perf{opacity:.75}' });
    await p.evaluate(([s, n]) => { document.getElementById('status').textContent = `M2 · ${s} · ${n} character(s) mixing (left) beside their event-free twins (right) · instanced lod0`; }, [s, n]);
    await p.waitForTimeout(seconds * 1000);
    const video = p.video();
    await ctx.close();
    const path = await video.path();
    renameSync(path, new URL(`m2-${s}-${n}.webm`, out));
    console.log(`m2-${s}-${n}.webm`);
  }
}
await b.close();
for (const f of readdirSync(tmp)) rmSync(new URL(f, tmp));
