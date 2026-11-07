// Socket check, catalogue 48 (head_top, chest, feet; overhead for reference): every curated character with its published
// sockets marked (`?socketmarks=`: sphere + local axes x red / y green / z blue, drawn over the mesh; head_top yellow,
// chest magenta, feet cyan, overhead white), seen from the front and the left, Idle_A paused.
// Usage: node scripts/socket-sheet.mjs [out.png] [ids comma list]
import { chromium } from 'playwright-core';

const [out = '../../doc/design/AVATR/img/m4-socket-check.png', only = ''] = process.argv.slice(2);
const B = 'http://127.0.0.1:5331/assets/';
const ptr = await (await fetch(B + 'catalogue.json')).json();
const cat = await (await fetch(B + ptr.catalogue)).json();
const ids = [];
for (const [id, a] of Object.entries(cat.assets)) {
  if (a.kind !== 'character' || (only && !only.split(',').includes(id))) continue;
  const d = await (await fetch(B + a.descriptor)).json();
  if (d.sockets) ids.push({ id, large: d.rig?.name === 'large' });
}
// ArcRotate alpha: the character faces +Z (alpha = π/2 is the front); behind-left / behind-right
const VIEWS = [Math.PI / 2, 0]; // front, left side
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--window-size=1300,820'] });
const p = await b.newPage({ viewport: { width: 1280, height: 760 } });
const shots = [];
for (const { id, large } of ids) {
  for (const a of VIEWS) {
    const r = large ? 10 : 6;
    const cam = [a, 1.25, r, 0, large ? 1.3 : 0.95, 0].map((v) => v.toFixed(3)).join(',');
    await p.goto(`http://127.0.0.1:5331/?char=${id}&clip=Idle_A&n=1&paused=1&sh=0&inst=0&merge=0&socketmarks=head_top,chest,feet,overhead&cam=${cam}`);
    await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
    await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
    await p.waitForTimeout(400);
    shots.push({ label: id.replace(/^kk\./, ''), png: (await p.screenshot({ type: 'png' })).toString('base64') });
  }
  console.log(id);
}
const cols = 8, cw = 260, ch = 330;
const rows = Math.ceil(shots.length / cols);
await p.setViewportSize({ width: cols * cw, height: rows * ch });
await p.setContent('<canvas id="o"></canvas>');
await p.evaluate(async ({ shots, cols, cw, ch, rows }) => {
  const o = document.getElementById('o');
  o.width = cols * cw; o.height = rows * ch;
  const x = o.getContext('2d');
  x.fillStyle = '#222'; x.fillRect(0, 0, o.width, o.height);
  x.font = '12px sans-serif';
  for (let i = 0; i < shots.length; i++) {
    const img = await createImageBitmap(await (await fetch('data:image/png;base64,' + shots[i].png)).blob());
    const cx = (i % cols) * cw, cy = Math.floor(i / cols) * ch;
    x.drawImage(img, img.width / 2 - 220, img.height / 2 - 270, 440, 540, cx, cy, cw, ch - 16);
    x.fillStyle = '#fff'; x.fillText(shots[i].label + [' · front', ' · left'][i % 2], cx + 4, cy + ch - 4);
  }
}, { shots, cols, cw, ch, rows });
await p.locator('#o').screenshot({ path: out });
await b.close();
console.log(`${ids.length} characters → ${out}`);
