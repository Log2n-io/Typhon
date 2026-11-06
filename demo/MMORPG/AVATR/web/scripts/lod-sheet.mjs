// lod0 | lod1 | lod2 side by side at several projected heights (instanced path, key bg), for the visual band check.
import { chromium } from 'playwright-core';
const [id = 'kk.adv.rogue', out = '../../doc/design/AVATR/img/m1-lod-bands-rogue.png'] = process.argv.slice(2);
const pxs = [150, 80, 40, 20];
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--window-size=1300,820'] });
const p = await b.newPage({ viewport: { width: 1280, height: 760 } });
const crops = [];
for (const px of pxs) for (const lod of [0, 1, 2]) {
  await p.goto(`http://127.0.0.1:5331/?char=${id}&clip=Idle_A&n=1&px=${px}&lod=${lod}&paused=1&sh=0&key=1&inst=1`);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
  await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
  await p.waitForTimeout(400);
  crops.push({ px, lod, png: (await p.screenshot({ type: 'png' })).toString('base64') });
}
await p.setViewportSize({ width: 3 * 200, height: pxs.length * 200 + 20 });
await p.setContent('<canvas id="o"></canvas>');
await p.evaluate(async ({ crops, pxs }) => {
  const o = document.getElementById('o'); o.width = 600; o.height = pxs.length * 200 + 20;
  const x = o.getContext('2d'); x.fillStyle = '#9fb3c8'; x.fillRect(0, 0, o.width, o.height);
  x.fillStyle = '#000'; x.font = '14px sans-serif'; ['lod0', 'lod1', 'lod2'].forEach((t, i) => x.fillText(t, i * 200 + 85, 15));
  for (const c of crops) {
    const img = await createImageBitmap(await (await fetch('data:image/png;base64,' + c.png)).blob());
    const t = new OffscreenCanvas(img.width, img.height); const tx = t.getContext('2d'); tx.drawImage(img, 0, 0);
    const d = tx.getImageData(0, 0, img.width, img.height);
    for (let k = 0; k < d.data.length; k += 4) if (d.data[k] > 240 && d.data[k + 1] < 15 && d.data[k + 2] > 240) d.data[k + 3] = 0;
    tx.putImageData(d, 0, 0);
    const r = pxs.indexOf(c.px);
    // 1:1 pixels, centre crop 200x200
    x.drawImage(t, img.width / 2 - 100, img.height / 2 - 100, 200, 200, c.lod * 200, 20 + r * 200, 200, 200);
    if (c.lod === 0) x.fillText(c.px + ' px', 4, 20 + r * 200 + 16);
  }
}, { crops, pxs });
await p.locator('#o').screenshot({ path: out });
await b.close();
console.log(out);
