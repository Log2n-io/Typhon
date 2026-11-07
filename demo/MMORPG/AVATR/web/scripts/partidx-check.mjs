// Part assemblies on multi-draw (M3 review): one record per character + an index entry per part (`partidx`, default) must
// draw exactly what one full instance per part draws (`?partidx=0`). Compares a paused frame (pixel diff), the sub-draw
// and shadow-instance counts, and checks that no instance was dropped (`multiDropped` = 0, slot / index capacity).
// Then reports the CPU of both modes under the part-swap table's conditions (report.md, part swaps).
// Usage: node scripts/partidx-check.mjs [N]   (dev server on 5331)
import { chromium } from 'playwright-core';

const n = Number(process.argv[2] ?? 100);
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 1280, height: 720 } });
p.on('pageerror', (e) => console.log('pageerror', e.message.slice(0, 300)));
const sample = async (frames) =>
  p.evaluate(async (k) => {
    const xs = [];
    for (let i = 0; i < k; i++) {
      await new Promise((r) => requestAnimationFrame(r));
      xs.push(window.__avatr.probe());
    }
    return xs;
  }, frames);
const med = (rows, k) => {
  const v = rows.map((x) => x[k]).filter((x) => typeof x === 'number').sort((a, c) => a - c);
  return v.length ? v[v.length >> 1] : null;
};
let fail = false;

// 1. parity, paused
const shots = {};
const counts = {};
for (const mode of ['1', '0']) {
  await p.goto(`http://127.0.0.1:5331/?n=${n}&inst=1&px=150&parts=1&clip=Walking_A&paused=1&perfState=1&partidx=${mode}`);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 240000 });
  await p.waitForTimeout(2000);
  const rows = await sample(20);
  counts[mode] = { sub: med(rows, 'multiSubDraws'), shadow: med(rows, 'shadowInstances'), dropped: Math.max(...rows.map((r) => r.multiDropped ?? 0)), calls: med(rows, 'multiCalls') };
  await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
  await p.waitForTimeout(300);
  shots[mode] = (await p.screenshot()).toString('base64');
}
const diff = await p.evaluate(async ([a, c]) => {
  const load = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
  const [ia, ic] = await Promise.all([load(a), load(c)]);
  const cv = new OffscreenCanvas(ia.width, ia.height);
  const x = cv.getContext('2d');
  const rd = (i) => {
    x.drawImage(i, 0, 0);
    return x.getImageData(0, 0, ia.width, ia.height).data;
  };
  const A = rd(ia);
  const C = rd(ic);
  let n8 = 0;
  for (let i = 0; i < A.length; i += 4) if (Math.max(Math.abs(A[i] - C[i]), Math.abs(A[i + 1] - C[i + 1]), Math.abs(A[i + 2] - C[i + 2])) > 8) n8++;
  return n8 / (A.length / 4);
}, [shots['1'], shots['0']]);
console.log('indexed', JSON.stringify(counts['1']), 'per-part', JSON.stringify(counts['0']), `pixels differing > 8/255: ${(diff * 100).toFixed(3)} %`);
for (const k of ['sub', 'shadow', 'calls']) {
  if (counts['1'][k] !== counts['0'][k]) {
    console.log(`MISMATCH ${k}`);
    fail = true;
  }
}
if (counts['1'].dropped || counts['0'].dropped) {
  console.log('MISMATCH dropped instances');
  fail = true;
}
if (diff > 0.001) {
  console.log('MISMATCH frame: more than 0.1 % of the pixels differ');
  fail = true;
}

// 2. CPU, the part-swap table's conditions (Walking_A, CPU mixer, shadows on, median of 120 frames)
for (const N of [100, 500]) {
  for (const mode of ['1', '0']) {
    await p.goto(`http://127.0.0.1:5331/?n=${N}&inst=1&px=${N > 100 ? 60 : 150}&parts=1&clip=Walking_A&perfState=1&partidx=${mode}`);
    await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 240000 });
    await p.waitForTimeout(2500);
    const rows = await sample(120);
    console.log(`n=${N}`, mode === '1' ? 'indexed ' : 'per-part', JSON.stringify({ cpu: med(rows, 'cpu')?.toFixed(2), calls: med(rows, 'multiCalls'), sub: med(rows, 'multiSubDraws'), dropped: Math.max(...rows.map((r) => r.multiDropped ?? 0)) }));
  }
}
await b.close();
console.log(fail ? 'partidx-check FAILED' : 'partidx-check OK');
process.exit(fail ? 1 : 0);
