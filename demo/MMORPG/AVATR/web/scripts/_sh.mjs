import { chromium } from 'playwright-core';
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--disable-gpu-vsync', '--disable-frame-rate-limit'] });
const p = await b.newPage({ viewport: { width: 1920, height: 1080 } });
p.on('pageerror', (e) => console.log('pageerror', e.message));
for (const q of ['&shadowd=40&pcf=low', '&shadowd=40&pcf=low&sfrust=60', '&shadowd=40&sfrust=60', '&sh=0']) {
  await p.goto(`http://127.0.0.1:5331/?n=2048&inst=1&lodt=6&tiers=&vat=mid&vathit=1&scenario=walk-hit-4&custom=1&street=150&perfGpu=1${q}`);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 240000 });
  await p.waitForTimeout(3000);
  const r = await p.evaluate(async () => { const xs = []; for (let i = 0; i < 150; i++) { await new Promise((res) => requestAnimationFrame(res)); xs.push(window.__avatr.probe()); } return xs; });
  const med = (k) => { const v = r.map((x) => x[k]).filter((x) => typeof x === 'number').sort((a, b) => a - b); return v.length ? v[v.length >> 1] : NaN; };
  console.log(q, JSON.stringify({ gpu: med('gpu').toFixed(3), cpu: med('cpu').toFixed(2) }));
  if (q === '&shadowd=40&pcf=low&sfrust=60') { await p.addStyleTag({ content: '#panel,#status,#perf{display:none!important}' }); await p.screenshot({ path: '../../doc/design/AVATR/img/m3-street-sfrust60.png' }); }
}
await b.close();
