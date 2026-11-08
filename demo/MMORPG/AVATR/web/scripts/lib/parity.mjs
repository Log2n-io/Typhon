// Shared harness of the image checks (multidraw-check, vat-check): each mode is rendered TWICE — a cold load (fresh browser
// context, empty HTTP cache) and a warm reload — and both frames must be byte-identical, or the reference is not an oracle
// (the M4 flaky-reference finding: a concurrent asset build made the scene depend on which GLB finished first). Then the
// two modes are compared against a tolerance.
import { chromium } from 'playwright-core';

/** Pixels whose max channel difference exceeds 8/255 (or `over`), and the mean difference. */
export async function diff(page, a, c, over = 8) {
  return page.evaluate(async ([a, c, over]) => {
    const load = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
    const [ia, ic] = await Promise.all([load(a), load(c)]);
    const cv = new OffscreenCanvas(ia.width, ia.height);
    const x = cv.getContext('2d');
    const rd = (i) => { x.drawImage(i, 0, 0); return x.getImageData(0, 0, ia.width, ia.height).data; };
    const A = rd(ia), C = rd(ic);
    let n = 0, sum = 0;
    for (let i = 0; i < A.length; i += 4) { const v = Math.max(Math.abs(A[i] - C[i]), Math.abs(A[i + 1] - C[i + 1]), Math.abs(A[i + 2] - C[i + 2])); sum += v; if (v > over) n++; }
    return { pixelsOver8: n, total: A.length / 4, meanDiff: sum / (A.length / 4) };
  }, [a, c, over]);
}

/**
 * @param {{ base: string, modes: ([string, string] | [string, string, number])[], img: (k: string) => string, probe: (r: object) => object, maxDiff: number }} o
 *   base: URL up to the mode query; modes: [key, query, growTo?] — with growTo the page loads as given, then the lab grows the
 *   crowd to growTo through setOptions + setCount (the perf gate's setup path); img: screenshot path per key; probe: fields to
 *   print; maxDiff: largest allowed fraction of pixels over 8/255 between the two modes (0 = byte-identical frames).
 * @returns {Promise<boolean>} true when every assertion holds.
 */
export async function parityCheck(o) {
  const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
  let ok = true;
  const shots = {};
  for (const [k, q, growTo] of o.modes) {
    const frames = [];
    const ctx = await b.newContext({ viewport: { width: 1280, height: 720 } }); // cold: an empty cache per mode
    const p = await ctx.newPage();
    p.on('pageerror', (e) => console.log('pageerror', e.message.slice(0, 500)));
    for (const pass of ['cold', 'warm']) {
      await p.goto(o.base + q);
      const ready = await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 }).then(() => true, () => false);
      if (!ready) {
        console.log(k, pass, 'TIMEOUT');
        ok = false;
        break;
      }
      if (growTo) {
        await p.evaluate((n) => window.__avatr.setOptions({ inst: true, shadows: true, custom: true, models: 0 }).then(() => window.__avatr.setCount(n)), growTo);
        await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 240000 });
      }
      await p.waitForTimeout(2000);
      const r = await p.evaluate(() => window.__avatr.probe());
      if (pass === 'cold') {
        console.log(k, JSON.stringify(o.probe(r)));
      }
      await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
      await p.waitForTimeout(300);
      frames.push((await p.screenshot(pass === 'warm' ? { path: o.img(k) } : {})).toString('base64'));
    }
    if (frames.length === 2) {
      const same = frames[0] === frames[1];
      console.log(`${same ? 'ok  ' : 'FAIL'} ${k}: cold load and warm reload byte-identical`);
      ok &&= same;
      shots[k] = frames[1];
      if (!same) {
        console.log('     ', JSON.stringify(await diff(p, frames[0], frames[1])));
      }
    }
    await ctx.close();
  }
  const [ka, kb] = o.modes.map((m) => m[0]);
  if (shots[ka] && shots[kb]) {
    const ctx = await b.newContext();
    const p = await ctx.newPage();
    const d = await diff(p, shots[ka], shots[kb]);
    const frac = d.pixelsOver8 / d.total;
    const pass = o.maxDiff === 0 ? shots[ka] === shots[kb] : frac <= o.maxDiff;
    console.log('diff', JSON.stringify(d));
    console.log(`${pass ? 'ok  ' : 'FAIL'} ${ka} vs ${kb}: ${(frac * 100).toFixed(3)} % pixels over 8/255 (tolerance ${(o.maxDiff * 100).toFixed(3)} %)`);
    ok &&= pass;
  } else {
    ok = false;
  }
  await b.close();
  return ok;
}
