// M3 recording: per-instance mesh LOD (t = 6 px) on 100 curated characters walking, the camera dollying out from 6 m to
// 120 m and back. Two takes: textured, and tinted by level (`loddebug`: lod0 white, lod1 yellow, lod2 red).
// Usage: node scripts/record-lod.mjs → ../../doc/design/AVATR/img/m3-lod-{textured,levels}.webm
import { chromium } from 'playwright-core';
import { mkdirSync, readdirSync, renameSync, rmSync } from 'node:fs';

const tmp = new URL('../../generated/rec/', import.meta.url);
const out = new URL('../../../doc/design/AVATR/img/', import.meta.url);
mkdirSync(tmp, { recursive: true });
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--window-size=1300,820'] });
for (const [name, extra] of [['textured', ''], ['levels', '&loddebug=1']]) {
  const ctx = await b.newContext({ viewport: { width: 1280, height: 720 }, recordVideo: { dir: tmp.pathname.slice(1), size: { width: 1280, height: 720 } } });
  const p = await ctx.newPage();
  await p.goto(`http://127.0.0.1:5331/?n=100&inst=1&lodt=6&scenario=walk-hit-4&cam=1.571,1.25,6,0,1,0${extra}`);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
  await p.addStyleTag({ content: '#panel{display:none!important} #perf{opacity:.75}' });
  await p.evaluate(() => {
    const st = document.getElementById('status');
    const t0 = performance.now();
    const step = () => {
      const t = (performance.now() - t0) / 1000;
      const k = 0.5 - 0.5 * Math.cos((t / 14) * 2 * Math.PI); // 0 → 1 → 0 over 14 s
      const r = 6 * Math.pow(20, k);
      window.__avatr.setCameraRadius(r);
      const x = window.__avatr.probe();
      st.textContent = `M3 · per-instance mesh LOD, t = 6 px · camera ${r.toFixed(0)} m · lod0 ${x.lod0} · lod1 ${x.lod1} · lod2 ${x.lod2} · draws ${x.drawCalls}`;
      if (t < 14) requestAnimationFrame(step);
    };
    requestAnimationFrame(step);
  });
  await p.waitForTimeout(14500);
  const video = p.video();
  await ctx.close();
  renameSync(await video.path(), new URL(`m3-lod-${name}.webm`, out));
  console.log(`m3-lod-${name}.webm`);
}
await b.close();
for (const f of readdirSync(tmp)) rmSync(new URL(f, tmp));
