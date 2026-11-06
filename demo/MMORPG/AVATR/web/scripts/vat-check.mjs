// VAT parity check: 39 curated characters, Walking_A paused, CPU skinning vs the VAT tier (vat=all): state counts + pixel diff.
// Usage: node scripts/vat-check.mjs → ../../doc/design/AVATR/img/m3-vat-{arr,md}.png
import { chromium } from 'playwright-core';
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 1280, height: 720 } });
p.on('pageerror', (e) => console.log('pageerror', e.message.slice(0, 500)));
p.on('console', (m) => { if (m.type() === 'error') console.log('err', m.text().slice(0, 800)); });
const shots = {};
for (const [k, q] of [["arr", "&clip=Walking_A"], ["md", "&clip=Walking_A&vat=all"]]) {
  await p.goto(`http://127.0.0.1:5331/?n=39&inst=1&px=150&paused=1&sh=${process.env.SH ?? "0"}&perfState=1${q}`);
  const ok = await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 }).then(() => 1, () => 0);
  if (!ok) { console.log(k, 'TIMEOUT'); continue; }
  await p.waitForTimeout(2000);
  const r = await p.evaluate(() => window.__avatr.probe());
  console.log(k, JSON.stringify({ vat: r.vatCharacters, rows: r.vatRows, bakeMs: r.vatBakeMs, draws: r.drawCalls, glDraws: r.glDraws, prog: r.glProgramSwitches, tex: r.glTextureBinds, multiCalls: r.multiCalls, sub: r.multiSubDraws, vis: r.visible }));
  await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
  await p.waitForTimeout(300);
  shots[k] = (await p.screenshot({ path: `../../doc/design/AVATR/img/m3-vat-${k}.png` })).toString('base64');
}
if (shots.arr && shots.md) {
  const d = await p.evaluate(async ([a, c]) => {
    const load = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
    const [ia, ic] = await Promise.all([load(a), load(c)]);
    const cv = new OffscreenCanvas(ia.width, ia.height); const x = cv.getContext('2d');
    const rd = (i) => { x.drawImage(i, 0, 0); return x.getImageData(0, 0, ia.width, ia.height).data; };
    const A = rd(ia), C = rd(ic); let n = 0, sum = 0;
    for (let i = 0; i < A.length; i += 4) { const v = Math.max(Math.abs(A[i] - C[i]), Math.abs(A[i + 1] - C[i + 1]), Math.abs(A[i + 2] - C[i + 2])); sum += v; if (v > 8) n++; }
    return { pixelsOver8: n, total: A.length / 4, meanDiff: sum / (A.length / 4) };
  }, [shots.arr, shots.md]);
  console.log('diff', JSON.stringify(d));
}
await b.close();
