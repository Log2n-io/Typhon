import { chromium } from 'playwright-core';
import { createHash } from 'node:crypto';
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 1282, height: 985 } });
const errs = [];
p.on('console', (m) => { if (m.type() === 'error') errs.push(m.text().slice(0, 200)); });
await p.addInitScript(() => {});
const out = [];
for (const mode of ['full', 'skip', 'one', 'off', 'nolerp']) {
  errs.length = 0;
  await p.goto(`http://127.0.0.1:5331/?char=kk.adv.knight&scenario=walk-hit-4&tiers=&custom=1&inst=1&street=150&vat=mid&vathit=1&paused=1&n=500&lodt=6&vskin=${mode}`);
  await p.waitForFunction(() => window.__avatr?.ready === true, null, { timeout: 120000 });
  await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
  await p.waitForTimeout(2000);
  const png = await p.locator('canvas').first().screenshot();
  const defs = await p.evaluate(() => JSON.stringify(window.__avatr.effectDefines?.() ?? '').match(/DYNVSKIN[^\,"]*/g)?.slice(0, 2));
  out.push({ mode, hash: createHash('sha1').update(png).digest('hex').slice(0, 10), errors: errs.slice(0, 2), defs });
}
console.log(JSON.stringify(out, null, 1));
await b.close();
