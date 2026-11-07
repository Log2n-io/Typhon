import { chromium } from 'playwright-core';
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 1282, height: 985 } });
const out = [];
for (const q of (process.argv[2] ?? 'n=750&lodt=6,n=1000&lodt=6,n=2048&lodt=6,n=2048&lodt=16,n=2048&lodt=6&sh=0').split(',')) {
  await p.goto(`http://127.0.0.1:5331/?char=kk.adv.knight&scenario=walk-hit-4&tiers=&custom=1&inst=1&street=150&vat=mid&vathit=1&paused=1&${q}`);
  await p.waitForFunction(() => window.__avatr?.ready === true, null, { timeout: 120000 });
  await p.waitForTimeout(1500);
  const r = await p.evaluate(() => { const x = window.__avatr.probe(); return { tris: Math.round(x.triangles), verts: Math.round(x.vertices), shTris: Math.round(x.shadowTriangles ?? 0), shVerts: Math.round(x.shadowVertices ?? 0), shInst: x.shadowInstances, lod: [x.lod0, x.lod1, x.lod2], sub: x.multiSubDraws, vis: x.visible }; });
  out.push({ q, ...r });
}
console.log(JSON.stringify(out, null, 0).replaceAll('},{', '},\n{'));
await b.close();
