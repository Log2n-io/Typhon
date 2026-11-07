import { chromium } from 'playwright-core';
const q = process.argv[2] ?? '';
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 1280, height: 720 } });
const url = `http://127.0.0.1:5331/?n=39&inst=1&px=150&paused=1&sh=0&perfState=1&clip=Walking_A${q}`;
const shots = [];
for (let k = 0; k < 3; k++) {
  await p.goto(url);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
  await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
  await p.waitForTimeout(1500);
  shots.push((await p.screenshot()).toString('base64'));
}
const same = (a, c) => a === c;
console.log(q || '(default)', 'load1=load2', same(shots[0], shots[1]), 'load2=load3', same(shots[1], shots[2]));
await b.close();
