// RENDR lab check: the static multi-draw core against Babylon's own thin instances of the same templates (reference),
// paused, base variants only (the reference has no UV offset): pixel parity, one multi-draw call per class material and
// pass, no dropped instance. Then the variant scene's counts (same calls whatever the variety) and a screenshot.
// Usage: node scripts/lab-check.mjs [N]   (lab on 5351: npm run dev; asset serve on 5300)
import { chromium } from 'playwright-core';

const n = Number(process.argv[2] ?? 2000);
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 1280, height: 720 } });
p.on('pageerror', (e) => console.log('pageerror', e.message.slice(0, 300)));
p.on('console', (m) => { if (m.type() === 'error') console.log('console', m.text().slice(0, 300)); });
const load = async (q) => {
  await p.goto(`http://127.0.0.1:5351/?n=${n}&paused=1${q}`);
  await p.waitForFunction('window.__rendr?.ready === true', null, { timeout: 240000 });
  await p.waitForTimeout(1500);
  await p.addStyleTag({ content: '#hud{display:none!important}' });
  await p.waitForTimeout(300);
  return { probe: await p.evaluate(() => window.__rendr.probe()), png: (await p.screenshot()).toString('base64') };
};
let fail = false;
const check = (ok, msg) => {
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${msg}`);
  fail ||= !ok;
};
const md = await load('&variants=0');
const ref = await load('&ref=1');
const diff = await p.evaluate(async ([a, c]) => {
  const ld = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
  const [ia, ic] = await Promise.all([ld(a), ld(c)]);
  const cv = new OffscreenCanvas(ia.width, ia.height);
  const x = cv.getContext('2d');
  const rd = (i) => { x.drawImage(i, 0, 0); return x.getImageData(0, 0, ia.width, ia.height).data; };
  const A = rd(ia), C = rd(ic);
  let n8 = 0;
  for (let i = 0; i < A.length; i += 4) if (Math.max(Math.abs(A[i] - C[i]), Math.abs(A[i + 1] - C[i + 1]), Math.abs(A[i + 2] - C[i + 2])) > 8) n8++;
  return n8 / (A.length / 4);
}, [md.png, ref.png]);
console.log('multi-draw', JSON.stringify(md.probe));
console.log('reference ', JSON.stringify(ref.probe));
check(diff < 0.005, `pixel parity vs thin instances: ${(diff * 100).toFixed(3)} % differ > 8/255`);
check(md.probe.dropped === 0, 'no dropped instance');
check(md.probe.multiCalls > 0 && md.probe.multiCalls <= 2 * md.probe.families * 2, `multi-draw calls ${md.probe.multiCalls} for ${md.probe.families} families (lit + shadow)`);
const vr = await load('');
console.log('variants  ', JSON.stringify(vr.probe));
check(vr.probe.multiCalls === md.probe.multiCalls && vr.probe.dropped === 0, `variants (${vr.probe.variants}) draw with the same ${vr.probe.multiCalls} calls`);
const gr = await load('&variants=0&slots=16');
const gdiff = await p.evaluate(async ([a, c]) => {
  const ld = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
  const [ia, ic] = await Promise.all([ld(a), ld(c)]);
  const cv = new OffscreenCanvas(ia.width, ia.height); const x = cv.getContext('2d');
  const rd = (i) => { x.drawImage(i, 0, 0); return x.getImageData(0, 0, ia.width, ia.height).data; };
  const A = rd(ia), C = rd(ic); let n8 = 0;
  for (let i = 0; i < A.length; i += 4) if (Math.max(Math.abs(A[i] - C[i]), Math.abs(A[i + 1] - C[i + 1]), Math.abs(A[i + 2] - C[i + 2])) > 8) n8++;
  return n8 / (A.length / 4);
}, [md.png, gr.png]);
console.log('grow      ', JSON.stringify(gr.probe));
check(gr.probe.grows >= 1 && gr.probe.dropped === 0 && gdiff < 1e-4, `growth path (16 initial slots): ${gr.probe.grows} grow(s) to ${gr.probe.slots} slots, nothing dropped, frame identical (${(gdiff * 100).toFixed(3)} %)`);
const tn = await load('&tint=1');
console.log('tint      ', JSON.stringify(tn.probe));
const t2 = await load('&tint=1&tintmax=2');
const tdiff = await p.evaluate(async ([a, c]) => {
  const ld = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
  const [ia, ic] = await Promise.all([ld(a), ld(c)]);
  const cv = new OffscreenCanvas(ia.width, ia.height); const x = cv.getContext('2d');
  const rd = (i) => { x.drawImage(i, 0, 0); return x.getImageData(0, 0, ia.width, ia.height).data; };
  const A = rd(ia), C = rd(ic); let n8 = 0, n0 = 0;
  for (let i = 0; i < A.length; i += 4) {
    const d = Math.max(Math.abs(A[i] - C[i]), Math.abs(A[i + 1] - C[i + 1]), Math.abs(A[i + 2] - C[i + 2]));
    if (d > 8) n8++;
    if (d > 0) n0++;
  }
  return [n8 / (A.length / 4), n0 / (A.length / 4)];
}, [tn.png, t2.png]);
// tintMax 2 halves the precision (one step = 2/255): same image within quantisation, and the decode must actually run
check(tdiff[0] < 0.005 && tdiff[1] > 0 && t2.probe.dropped === 0, `tintMax 2 vs 1, same tints: ${(tdiff[0] * 100).toFixed(3)} % differ > 8/255 (${(tdiff[1] * 100).toFixed(1)} % differ at all: the coarser step is live)`);
await p.setViewportSize({ width: 1280, height: 720 });
await p.goto(`http://127.0.0.1:5351/?n=${n}&paused=1&tint=1`);
await p.waitForFunction('window.__rendr?.ready === true', null, { timeout: 240000 });
await p.waitForTimeout(1500);
await p.screenshot({ path: 'img/lab-variants-tints.png' });
await b.close();
console.log(fail ? 'lab-check FAILED' : 'lab-check OK');
process.exit(fail ? 1 : 0);
