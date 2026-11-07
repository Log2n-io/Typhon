import { chromium } from 'playwright-core';
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 1282, height: 985 } });
await p.goto('http://127.0.0.1:5331/?char=kk.adv.knight&scenario=walk-hit-4&tiers=&custom=1&inst=1&street=150&vat=mid&vathit=1&paused=1&n=200&lodt=6');
await p.waitForFunction(() => window.__avatr?.ready === true, null, { timeout: 120000 });
const r = await p.evaluate(() => {
  const scene = window.__avatr.lab.scene;
  const per = {};
  const tot = [0, 0, 0, 0, 0];
  for (const m of scene.meshes) {
    if (!m.name.endsWith('.tpl')) continue;
    const vb = m.getVertexBuffer?.('dynWeights');
    const w = vb?.getData?.() ?? null;
    if (!w) { per[m.name] = 'nodata'; continue; }
    const inf = [0, 0, 0, 0, 0];
    for (let i = 0; i + 3 < w.length; i += 4) { let k = 0; for (let c = 0; c < 4; c++) if (w[i + c] > 1e-4) k++; inf[k]++; tot[k]++; }
    per[m.name] = inf.join('/');
  }
  return { tot, sample: Object.entries(per).slice(0, 12) };
});
console.log(JSON.stringify(r));
await b.close();
