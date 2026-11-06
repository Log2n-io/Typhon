// Grow-path guard (M3, after window #4): the gate builds a crowd with setOptions + setCount(N) on a page loaded at n = 1;
// that scene must equal a fresh load at ?n=N. Compares the scene state (meshes, materials, textures, shadow casters,
// multi-draw meshes), the per-frame counts (draws, multi-draw calls, tiers, LODs, VAT characters) and a paused frame
// (pixel diff), plus the GPU time with a > 2× gap flagged. Exits non-zero on any mismatch.
// Background: shared class materials kept the first build's bone-row texture on the grow path (30 ms GPU vs 5.6).
// Usage: node scripts/grow-check.mjs [N] [extra query]
import { chromium } from 'playwright-core';

const n = Number(process.argv[2] ?? 300);
const extra = process.argv[3] ?? '&lodt=6&tiers=&vat=mid&street=150';
// paused: both loads sample the same clocks, so the paused frames are comparable
const base = `http://127.0.0.1:5331/?char=kk.adv.knight&scenario=walk-hit-4&custom=1&perfGpu=1&paused=1${extra}`;
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--disable-gpu-vsync', '--disable-frame-rate-limit'] });
const p = await b.newPage({ viewport: { width: 1280, height: 720 } });
const COUNTS = ['drawCalls', 'multiCalls', 'multiSubDraws', 'vatCharacters', 'tierNear', 'tierMid', 'tierFar', 'tierFarthest', 'lod0', 'lod1', 'lod2', 'visible', 'characters'];
const out = {};
for (const mode of ['fresh', 'grow']) {
  await p.goto(mode === 'fresh' ? `${base}&n=${n}&inst=1` : base);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 240000 });
  if (mode === 'grow') {
    await p.evaluate((n) => window.__avatr.setOptions({ inst: true, shadows: true, custom: true, models: 0 }).then(() => window.__avatr.setCount(n)), n);
    await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 240000 });
  }
  await p.waitForTimeout(2500);
  const state = await p.evaluate(() => window.__avatr.sceneState());
  const rows = await p.evaluate(async () => { const xs = []; for (let i = 0; i < 60; i++) { await new Promise((r) => requestAnimationFrame(r)); xs.push(window.__avatr.probe()); } return xs; });
  const med = (k) => { const v = rows.map((x) => x[k]).filter((x) => typeof x === 'number').sort((a, c) => a - c); return v.length ? v[v.length >> 1] : null; };
  const counts = Object.fromEntries(COUNTS.map((k) => [k, med(k)]));
  await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
  await p.waitForTimeout(300);
  const png = (await p.screenshot()).toString('base64');
  out[mode] = { state, counts, gpu: med('gpu'), png };
}
const diff = await p.evaluate(async ([a, c]) => {
  const load = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
  const [ia, ic] = await Promise.all([load(a), load(c)]);
  const cv = new OffscreenCanvas(ia.width, ia.height); const x = cv.getContext('2d');
  const rd = (i) => { x.drawImage(i, 0, 0); return x.getImageData(0, 0, ia.width, ia.height).data; };
  const A = rd(ia), C = rd(ic); let n8 = 0;
  for (let i = 0; i < A.length; i += 4) if (Math.max(Math.abs(A[i] - C[i]), Math.abs(A[i + 1] - C[i + 1]), Math.abs(A[i + 2] - C[i + 2])) > 8) n8++;
  return n8 / (A.length / 4);
}, [out.fresh.png, out.grow.png]);
await b.close();
let fail = false;
const cmp = (label, x, y) => {
  for (const k of Object.keys(x)) {
    // textures / materials: the asset cache keeps whichever characters were loaded first (the n = 1 build's knight), so
    // they legitimately differ by a few; everything that is drawn must match exactly
    const tol = k === 'textures' || k === 'materials' ? 4 : 0;
    if (Math.abs((x[k] ?? 0) - (y[k] ?? 0)) > tol) {
      console.log(`MISMATCH ${label}.${k}: fresh ${x[k]} vs grow ${y[k]}`);
      fail = true;
    }
  }
};
cmp('state', out.fresh.state, out.grow.state);
cmp('counts', out.fresh.counts, out.grow.counts);
const ratio = (out.grow.gpu ?? 0) / Math.max(1e-3, out.fresh.gpu ?? 0);
console.log(`gpu fresh ${out.fresh.gpu?.toFixed(2)} ms, grow ${out.grow.gpu?.toFixed(2)} ms (×${ratio.toFixed(2)}); paused-frame pixels differing > 8/255: ${(diff * 100).toFixed(3)} %`);
if (ratio > 2 || ratio < 0.5) {
  console.log('MISMATCH gpu: more than 2× apart');
  fail = true;
}
if (diff > 0.01) {
  console.log('MISMATCH frame: more than 1 % of the pixels differ');
  fail = true;
}
console.log(fail ? 'grow-check FAILED' : 'grow-check OK');
process.exit(fail ? 1 : 0);
