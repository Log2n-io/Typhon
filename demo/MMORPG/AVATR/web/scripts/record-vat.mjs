// M3 recording for Loïc's judgement of VAT mixing option (a): the same 6 characters and walk-hit-4 scenario, CPU mixer
// (hit reactions as additive layers) vs VAT tier (crossfade-only: a hit is a full-body clip switch, no additive).
// Usage: node scripts/record-vat.mjs [url extra] [file tag] → ../../doc/design/AVATR/img/m3-vat-hits[-tag]-{cpu,vat,vathit}.webm
import { chromium } from 'playwright-core';
import { mkdirSync, readdirSync, renameSync, rmSync } from 'node:fs';

const tmp = new URL('../../generated/rec/', import.meta.url);
const out = new URL('../../../doc/design/AVATR/img/', import.meta.url);
mkdirSync(tmp, { recursive: true });
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--window-size=1300,820'] });
for (const [name, extra, label] of [['cpu', '', 'CPU mixer: hit reactions as additive layers over the walk'], ['vat', '&vat=all', 'VAT (a): crossfade only, a hit is a full-body clip switch'], ['vathit', '&vat=all&vathit=1', 'VAT (b): additive hit slot over the baked walk']]) {
  const ctx = await b.newContext({ viewport: { width: 1280, height: 720 }, recordVideo: { dir: tmp.pathname.slice(1), size: { width: 1280, height: 720 } } });
  const p = await ctx.newPage();
  await p.goto(`http://127.0.0.1:5331/?${process.argv[2] ?? 'n=6&inst=1&px=260'}&scenario=walk-hit-4${extra}`);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
  await p.addStyleTag({ content: '#panel{display:none!important} #perf{opacity:.75}' });
  await p.evaluate((l) => { document.getElementById('status').textContent = `M3 · walk-hit-4 · ${l}`; }, label);
  await p.waitForTimeout(10000);
  const video = p.video();
  await ctx.close();
  renameSync(await video.path(), new URL(`m3-vat-hits${process.argv[3] ? '-' + process.argv[3] : ''}-${name}.webm`, out));
  console.log(`m3-vat-hits-${name}.webm`);
}
await b.close();
for (const f of readdirSync(tmp)) rmSync(new URL(f, tmp));
