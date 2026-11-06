// LOD comparison (README §6.2): the same paused character at lodA and lodB, at each projected height, on an exact
// magenta key (`?key=1`, no sky / ground). Pixels split into EDGE (covered by one level only, or within 2 px of either
// silhouette) and INTERIOR (covered by both, away from edges). Geometry loss shows on edges; a shading / material
// offset shows as an interior luminance shift. Reports per px: footprint, edge share, interior % differing > 8/255,
// interior mean signed luminance delta (B − A, /255).
// Usage: node scripts/lod-threshold.mjs <character> <lodA> <lodB> [px list] [extra query, e.g. "&direct=1&inst=0"]
import { chromium } from 'playwright-core';

const [id = 'kk.adv.rogue', la = '0', lb = '1', pxs = '420,300,150,80,40,25', extra = '&inst=1'] = process.argv.slice(2);
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--window-size=1300,820'] });
const p = await b.newPage({ viewport: { width: 1280, height: 760 } });
const shot = async (lod, px) => {
  await p.goto(`http://127.0.0.1:5331/?char=${id}&clip=Idle_A&n=1&px=${px}&lod=${lod}&paused=1&sh=0&key=1${extra}`);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
  await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
  await p.waitForTimeout(500);
  return (await p.screenshot({ type: 'png' })).toString('base64');
};
for (const px of pxs.split(',').map(Number)) {
  const [a, c] = [await shot(la, px), await shot(lb, px)];
  const r = await p.evaluate(async ([a, c]) => {
    const load = async (s) => createImageBitmap(await (await fetch('data:image/png;base64,' + s)).blob());
    const [ia, ic] = await Promise.all([load(a), load(c)]);
    const w = ia.width, h = ia.height;
    const cv = new OffscreenCanvas(w, h);
    const x = cv.getContext('2d');
    const read = (img) => { x.drawImage(img, 0, 0); return x.getImageData(0, 0, w, h).data; };
    const da = read(ia), dc = read(ic);
    const cover = (d) => {
      const m = new Uint8Array(w * h);
      for (let i = 0; i < w * h; i++) {
        const k = i * 4;
        m[i] = d[k] > 240 && d[k + 1] < 15 && d[k + 2] > 240 ? 0 : 1; // magenta key (antialiased rims count as covered)
      }
      return m;
    };
    const ma = cover(da), mc = cover(dc);
    // edge = within 2 px of a boundary of either mask
    const edge = new Uint8Array(w * h);
    for (let y = 0; y < h; y++) {
      for (let xx = 0; xx < w; xx++) {
        const i = y * w + xx;
        if (!ma[i] && !mc[i]) continue;
        let e = ma[i] !== mc[i];
        for (let dy = -2; dy <= 2 && !e; dy++) {
          for (let dx = -2; dx <= 2 && !e; dx++) {
            const yy = y + dy, x2 = xx + dx;
            if (yy < 0 || yy >= h || x2 < 0 || x2 >= w) { e = true; break; }
            const j = yy * w + x2;
            if (!ma[j] || !mc[j]) e = true;
          }
        }
        edge[i] = e ? 1 : 0;
      }
    }
    let foot = 0, nEdge = 0, nIn = 0, diffIn = 0, dl = 0, diffEdge = 0;
    for (let i = 0; i < w * h; i++) {
      if (!ma[i] && !mc[i]) continue;
      foot++;
      const k = i * 4;
      const d = Math.max(Math.abs(da[k] - dc[k]), Math.abs(da[k + 1] - dc[k + 1]), Math.abs(da[k + 2] - dc[k + 2]));
      if (edge[i]) {
        nEdge++;
        if (d > 8) diffEdge++;
        continue;
      }
      nIn++;
      if (d > 8) diffIn++;
      dl += 0.2126 * (dc[k] - da[k]) + 0.7152 * (dc[k + 1] - da[k + 1]) + 0.0722 * (dc[k + 2] - da[k + 2]);
    }
    return { foot, nEdge, nIn, diffIn, diffEdge, dl: nIn ? dl / nIn : 0 };
  }, [a, c]);
  const pct = (n, d) => ((100 * n) / Math.max(1, d)).toFixed(1);
  console.log(
    `px ${String(px).padStart(3)}  foot ${String(r.foot).padStart(6)}  edge ${pct(r.nEdge, r.foot).padStart(5)} % (differ ${pct(r.diffEdge, r.nEdge)} %)` +
      `  interior differ ${pct(r.diffIn, r.nIn).padStart(5)} %  interior dLum ${r.dl >= 0 ? '+' : ''}${r.dl.toFixed(2)}/255`,
  );
}
await b.close();
