// Face close-ups (eyes investigation): every character × path/LOD column, paused Idle_A frame, front view.
// Columns: skinned parts lod0 (hero path) | instanced lod0 | instanced lod1 | instanced lod2.
// Usage: node scripts/face-sheet.mjs [out prefix] [ids comma list]
import { chromium } from 'playwright-core';

const [prefix = '../../doc/design/AVATR/img/m1-faces', only = ''] = process.argv.slice(2);
const B = 'http://127.0.0.1:5331/assets/';
const ptr = await (await fetch(B + 'catalogue.json')).json();
const cat = await (await fetch(B + ptr.catalogue)).json();
const ids = only ? only.split(',') : Object.entries(cat.assets).filter(([, a]) => a.kind === 'character').map(([id]) => id);
const COLS = [
  ['skinned lod0', '&inst=0&merge=0&lod=0'],
  ['inst lod0', '&inst=1&lod=0'],
  ['inst lod1', '&inst=1&lod=1'],
  ['inst lod2', '&inst=1&lod=2'],
];
const PX = 600; // reference 2.3 m character height in pixels: the head fills the crop
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--window-size=1300,1100'] });
const p = await b.newPage({ viewport: { width: 1280, height: 1040 } });
const rows = [];
for (const id of ids) {
  const row = { id, shots: [] };
  for (const [, q] of COLS) {
    await p.goto(`http://127.0.0.1:5331/?char=${id}&clip=Idle_A&n=1&px=${PX}&paused=1&sh=0${q}${process.env.CATALOGUE ? '&catalogue=' + process.env.CATALOGUE : ''}`);
    await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
    await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
    await p.waitForTimeout(300);
    row.shots.push((await p.screenshot({ type: 'png' })).toString('base64'));
  }
  rows.push(row);
  console.log(id);
}
const cw = 300, ch = 260, per = 13;
for (let s = 0; s * per < rows.length; s++) {
  const part = rows.slice(s * per, s * per + per);
  await p.setViewportSize({ width: 180 + COLS.length * cw, height: 20 + part.length * ch });
  await p.setContent('<canvas id="o"></canvas>');
  await p.evaluate(async ({ part, cols, cw, ch }) => {
    const o = document.getElementById('o');
    o.width = 180 + cols.length * cw; o.height = 20 + part.length * ch;
    const x = o.getContext('2d');
    x.fillStyle = '#222'; x.fillRect(0, 0, o.width, o.height);
    x.fillStyle = '#fff'; x.font = '13px sans-serif';
    cols.forEach((c, i) => x.fillText(c, 180 + i * cw + 8, 15));
    for (let r = 0; r < part.length; r++) {
      x.fillStyle = '#fff'; x.fillText(part[r].id.replace(/^kk\./, ''), 4, 20 + r * ch + ch / 2);
      for (let c = 0; c < part[r].shots.length; c++) {
        const img = await createImageBitmap(await (await fetch('data:image/png;base64,' + part[r].shots[c])).blob());
        // the upper part of the frame: the head of a centred, 600 px tall character
        x.drawImage(img, img.width / 2 - cw / 2, img.height / 2 - 115 - ch / 2, cw, ch, 180 + c * cw, 20 + r * ch, cw, ch);
      }
    }
  }, { part, cols: COLS.map((c) => c[0]), cw, ch });
  await p.locator('#o').screenshot({ path: `${prefix}-${s + 1}.png` });
  console.log(`${prefix}-${s + 1}.png`);
}
await b.close();
