// Grow-path guard (M3 window #4; M4 window #8): the gate builds a crowd with setOptions + setCount(N) on a page loaded at
// n = 1; that scene must equal a fresh load at ?n=N. For EVERY configuration the gate measures — the street series read
// from scripts/gate-m3.sh (so the two cannot drift) and the crowd far / near series — at the gate's N (2 048 / 100):
// scene state (meshes, materials, textures, shadow casters, multi-draw meshes), per-frame counts (draws, multi-draw calls,
// tiers, LODs, VAT characters), a paused frame (pixel diff) and the GPU time (> 2× apart flagged). Exits non-zero on any
// mismatch.
// Background: window #4, shared class materials kept the first build's bone-row texture (30 ms GPU vs 5.6); window #8, a
// class mesh and its twin with equal effects drew with the other's base table (charrecv=0, garbage characters).
// Usage: node scripts/grow-check.mjs [config name ...]   (default: all)   ·   SAVE=<dir> keeps the frames
import { readFileSync } from 'node:fs';
import { chromium } from 'playwright-core';

const gate = readFileSync(new URL('./gate-m3.sh', import.meta.url), 'utf8');
const GATE_STREET = 'char=kk.adv.knight&scenario=walk-hit-4&lodt=6&tiers=&custom=1&inst=1&street=150';
const GATE_CROWD = 'char=kk.adv.knight&scenario=walk-hit-4&lodt=6&tiers=&custom=1&inst=1&models=0';
const configs = [];
for (const m of gate.matchAll(/\[(street[^\]]*)\]="street \S+ (\S*) ([\d,]+)"/g)) {
  const steps = m[3].split(',').map(Number);
  configs.push({ name: m[1], query: `${GATE_STREET}${m[2]}`, n: Math.max(...steps) });
}
configs.push({ name: 'crowd-far', query: `${GATE_CROWD}&px=40&vat=far&vathit=0`, n: 2048 });
configs.push({ name: 'crowd-near', query: `${GATE_CROWD}&px=150&vat=far&vathit=0`, n: 100 });
const only = process.argv.slice(2);
const run = only.length ? configs.filter((c) => only.includes(c.name)) : configs;

const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--disable-gpu-vsync', '--disable-frame-rate-limit'] });
const p = await b.newPage({ viewport: { width: 1280, height: 720 } });
const COUNTS = ['drawCalls', 'multiCalls', 'multiSubDraws', 'multiDropped', 'vatCharacters', 'tierNear', 'tierMid', 'tierFar', 'tierFarthest', 'lod0', 'lod1', 'lod2', 'visible', 'characters'];
let fail = false;
for (const c of run) {
  // paused: both loads sample the same clocks, so the paused frames are comparable
  const base = `http://127.0.0.1:5331/?${c.query}&perfGpu=1&paused=1`;
  const out = {};
  for (const mode of ['fresh', 'grow']) {
    await p.goto(mode === 'fresh' ? `${base}&n=${c.n}` : `${base}&n=1`);
    await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 240000 });
    if (mode === 'grow') {
      await p.evaluate((n) => window.__avatr.setOptions({ inst: true, shadows: true, custom: true, models: 0 }).then(() => window.__avatr.setCount(n)), c.n);
      await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 240000 });
    }
    await p.waitForTimeout(2500);
    const state = await p.evaluate(() => window.__avatr.sceneState());
    const rows = await p.evaluate(async () => { const xs = []; for (let i = 0; i < 60; i++) { await new Promise((r) => requestAnimationFrame(r)); xs.push(window.__avatr.probe()); } return xs; });
    const med = (k) => { const v = rows.map((x) => x[k]).filter((x) => typeof x === 'number').sort((a, d) => a - d); return v.length ? v[v.length >> 1] : null; };
    const counts = Object.fromEntries(COUNTS.map((k) => [k, med(k)]));
    await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
    await p.waitForTimeout(300);
    const png = (await p.screenshot(process.env.SAVE ? { path: `${process.env.SAVE}/grow-${c.name}-${mode}.png` } : {})).toString('base64');
    out[mode] = { state, counts, gpu: med('gpu'), png };
  }
  const diff = await p.evaluate(async ([a, d]) => {
    const load = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
    const [ia, id] = await Promise.all([load(a), load(d)]);
    const cv = new OffscreenCanvas(ia.width, ia.height); const x = cv.getContext('2d');
    const rd = (i) => { x.drawImage(i, 0, 0); return x.getImageData(0, 0, ia.width, ia.height).data; };
    const A = rd(ia), C = rd(id); let n8 = 0;
    for (let i = 0; i < A.length; i += 4) if (Math.max(Math.abs(A[i] - C[i]), Math.abs(A[i + 1] - C[i + 1]), Math.abs(A[i + 2] - C[i + 2])) > 8) n8++;
    return n8 / (A.length / 4);
  }, [out.fresh.png, out.grow.png]);
  let bad = false;
  const cmp = (label, x, y) => {
    for (const k of Object.keys(x)) {
      // textures / materials: the asset cache keeps whichever characters were loaded first (the n = 1 build's knight), so
      // they legitimately differ by a few; everything that is drawn must match exactly
      const tol = k === 'textures' || k === 'materials' ? 4 : 0;
      if (Math.abs((x[k] ?? 0) - (y[k] ?? 0)) > tol) {
        console.log(`  MISMATCH ${c.name} ${label}.${k}: fresh ${x[k]} vs grow ${y[k]}`);
        bad = true;
      }
    }
  };
  cmp('state', out.fresh.state, out.grow.state);
  cmp('counts', out.fresh.counts, out.grow.counts);
  const ratio = (out.grow.gpu ?? 0) / Math.max(1e-3, out.fresh.gpu ?? 0);
  if (ratio > 2 || ratio < 0.5) {
    console.log(`  MISMATCH ${c.name} gpu: more than 2× apart`);
    bad = true;
  }
  if (out.fresh.png !== out.grow.png) {
    // byte-identical since M4 (the URL-rewrite and bind fixes): any difference is a real divergence of the setup path
    console.log(`  MISMATCH ${c.name} frame: not byte-identical (${(diff * 100).toFixed(3)} % of the pixels over 8/255)`);
    bad = true;
  }
  console.log(`${bad ? 'FAIL' : 'ok  '} ${c.name} n=${c.n}: gpu fresh ${out.fresh.gpu?.toFixed(2)} ms, grow ${out.grow.gpu?.toFixed(2)} ms (×${ratio.toFixed(2)}); frame pixels differing > 8/255: ${(diff * 100).toFixed(3)} %`);
  fail ||= bad;
}
await b.close();
console.log(fail ? 'grow-check FAILED' : `grow-check OK (${run.length} gate configurations)`);
process.exit(fail ? 1 : 0);
