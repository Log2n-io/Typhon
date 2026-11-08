// Character-layer check (`/layer.html`, @mmorpg/avatr as CLINT drives it). The same scene 15 km from the world origin and
// at the origin (large-world rendering, D6), fixed dt, frame 240: both must draw every tier, VAT included, with no page
// error; the far frame must match the origin frame in geometry (floating origin: < 0.01 % of pixels over 64/255). Writes
// ../../doc/design/AVATR/img/layer-far.png. Usage: node scripts/layer-check.mjs  (lab dev server on 5331, asset serve 5300)
import { chromium } from 'playwright-core';
import { diff } from './lib/parity.mjs';

const F = 240;
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
let ok = true;
const check = (c, msg) => {
  console.log(`${c ? 'ok  ' : 'FAIL'} ${msg}`);
  ok &&= c;
};
const shots = {};
let page = null;
// Late arrivals FIRST, while the browser's shader cache is cold (a warm cache compiles before the rebuild disposes and hides
// the bug): models that were never preloaded spawn every 3 frames while the crowd renders, each an async load + multi-draw
// rebuild. Releasing a still-compiling effect made Babylon query a deleted program (12-84× GL_INVALID_VALUE glGetProgramiv,
// CLINT 2026-11-08); RENDR 0.1.4 frees after compilation.
{
  const ctx = await b.newContext({ viewport: { width: 1280, height: 720 } });
  const p = await ctx.newPage();
  const errors = [];
  p.on('pageerror', (e) => errors.push(e.message.slice(0, 300)));
  p.on('console', (m) => (m.type() === 'error' || m.type() === 'warning') && !m.text().startsWith('Failed to load resource') && errors.push(`${m.type()}: ${m.text().slice(0, 200)}`));
  await p.goto(`http://127.0.0.1:5331/layer.html?n=50&late=8&lateEvery=3&frames=300`);
  const ready = await p.waitForFunction('window.__layer?.error || (window.__layer?.ready === true && window.__layer.frame >= 300)', null, { timeout: 240000 }).then(() => true, () => false);
  await p.waitForTimeout(1000);
  const s = ready ? await p.evaluate(() => window.__layerStats()) : null;
  check(ready && s.total > 51 && s.loading === 0, `late: ${s ? s.total - 51 : '?'} late models loaded mid-session, none left loading`);
  const uniq = [...new Set(errors)];
  check(errors.length === 0, `late: no page error, console error or warning${uniq.length ? `: ${uniq.map((m) => `${m} ×${errors.filter((x) => x === m).length}`).join(' | ')}` : ''}`);
  await ctx.close();
}
for (const [k, at] of [['far', '15000,-12000'], ['origin', '0,0']]) {
  const ctx = await b.newContext({ viewport: { width: 1280, height: 720 } });
  const p = await ctx.newPage();
  page = p;
  const errors = [];
  p.on('pageerror', (e) => errors.push(e.message.slice(0, 300)));
  p.on('response', (r) => r.status() >= 400 && !r.url().endsWith('/favicon.ico') && errors.push(`${r.status()} ${r.url()}`));
  p.on('console', (m) => (m.type() === 'error' || m.type() === 'warning') && !m.text().startsWith('Failed to load resource') && errors.push(`${m.type()}: ${m.text().slice(0, 300)}`));
  await p.goto(`http://127.0.0.1:5331/layer.html?at=${at}&n=200&frames=${F}${process.env.LAYER_Q ?? ''}`);
  const ready = await p.waitForFunction(`window.__layer?.error || (window.__layer?.ready === true && window.__layer.frame >= ${F})`, null, { timeout: 240000 }).then(() => true, () => false);
  const err = await p.evaluate(() => window.__layer?.error ?? '');
  check(ready && !err, `${k}: ready at frame ${F}${err ? ` (${err})` : ''}`);
  if (!ready || err) continue;
  await p.waitForTimeout(500);
  const s = await p.evaluate(() => window.__layerStats());
  console.log(`     ${k}: ${JSON.stringify(s)}`);
  check(s.total === 201 && s.loading === 0, `${k}: 201 characters alive, none loading`);
  check(s.tiers.every((n) => n > 0), `${k}: every tier populated (${s.tiers.join('/')})`);
  check(s.vat > 0 && s.updates > 0, `${k}: VAT ${s.vat} and CPU poses ${s.updates}`);
  check(s.drawn > 20 && s.draws > 0, `${k}: drawn ${s.drawn}, ${s.draws} multi-draw calls`);
  await p.addStyleTag({ content: '#hud{display:none!important}' });
  await p.waitForTimeout(200);
  const png = await p.screenshot({ path: k === 'far' ? '../../doc/design/AVATR/img/layer-far.png' : (process.env.LAYER_ORIGIN_PNG ?? undefined) });
  shots[k] = png.toString('base64');
  check(errors.length === 0, `${k}: no page error, console error or warning${errors.length ? `: ${errors.join(' | ')}` : ''}`);
}
// Allocation guard (CLINT heap profile, 2026-11-08: the layer was ~8.5 % of a 144 kB/frame client). Steady state, 100
// remotes + hero: V8's sampling heap profiler over 3 s; every allocation whose frame is AVATR (layer, babylon, core) or RENDR
// code counts. Measured 23 kB/frame before the fix (Math.hypot varargs, doubles boxed into Vector3 fields and call
// arguments, Map iterators), ~0.8 kB/frame after: the CPU mixer's near-tier helpers, which the bound leaves room for.
{
  const ctx = await b.newContext({ viewport: { width: 1280, height: 720 } });
  const p = await ctx.newPage();
  await p.goto(`http://127.0.0.1:5331/layer.html?n=100`);
  await p.waitForFunction('window.__layer?.ready === true && window.__layer.frame >= 300', null, { timeout: 240000 });
  const c = await ctx.newCDPSession(p);
  await c.send('HeapProfiler.enable');
  await c.send('HeapProfiler.startSampling', { samplingInterval: 256, includeObjectsCollectedByMajorGC: true, includeObjectsCollectedByMinorGC: true });
  const f0 = await p.evaluate(() => window.__layer.frame);
  await p.waitForTimeout(3000);
  const f1 = await p.evaluate(() => window.__layer.frame);
  const { profile } = await c.send('HeapProfiler.stopSampling');
  const ours = (u) => /\/src\/(layer|babylon|core)\//.test(u) || u.includes('/RENDR/src/');
  const by = new Map();
  const walk = (n) => {
    if (n.selfSize && ours(n.callFrame.url)) {
      const k = `${n.callFrame.functionName} ${n.callFrame.url.split('/').slice(-2).join('/').split('?')[0]}`;
      by.set(k, (by.get(k) ?? 0) + n.selfSize);
    }
    n.children.forEach(walk);
  };
  walk(profile.head);
  const frames = Math.max(1, f1 - f0);
  let sum = 0;
  for (const v of by.values()) sum += v;
  const top = [...by.entries()].sort((x, y) => y[1] - x[1]).slice(0, 3).map(([k, v]) => `${k} ${(v / frames / 1024).toFixed(2)}`).join(', ');
  check(sum / frames < 1.5 * 1024, `steady-state allocation, AVATR + RENDR code: ${(sum / frames / 1024).toFixed(2)} kB/frame over ${frames} frames (bound 1.5; top: ${top || 'none'})`);
  await ctx.close();
}
if (shots.far && shots.origin && page) {
  // Geometry parity: a character displaced or rotated by precision loss moves a silhouette, character against ground
  // (> 64/255). Shading is not compared tightly: the lab's environment probe renders slightly differently 15 km out
  // (Babylon large-world rendering; metal parts 9-48/255, the rest ≤ 8), a scene matter, not the layer's.
  const g = await diff(page, shots.far, shots.origin, 64);
  const d = await diff(page, shots.far, shots.origin);
  check(g.pixelsOver8 / g.total < 0.0001, `far vs origin geometry: ${(100 * g.pixelsOver8 / g.total).toFixed(4)} % of pixels over 64/255 (shading: ${(100 * d.pixelsOver8 / d.total).toFixed(3)} % over 8/255, mean ${d.meanDiff.toFixed(3)})`);
}
await b.close();
console.log(ok ? 'LAYER CHECK OK' : 'LAYER CHECK FAILED');
process.exit(ok ? 0 : 1);
