// Grip check (ASSET `weapon` blocks, grip_verified): every weapon prop in its published hand on one Medium character,
// paused in a pose that shows the grip for its family. One contact sheet, one cell per weapon.
// Usage: node scripts/grip-check.mjs [character] [out.png] [id substring filter]
import { chromium } from 'playwright-core';

const [char = 'kk.adv.rogue', out = '../../doc/design/AVATR/img/m1-grip-check.png', filter = ''] = process.argv.slice(2);
const B = 'http://127.0.0.1:5331/assets/';
const ptr = await (await fetch(B + 'catalogue.json')).json();
const cat = await (await fetch(B + ptr.catalogue)).json();
const weapons = [];
for (const [id, a] of Object.entries(cat.assets)) {
  if (a.kind !== 'prop') continue;
  const d = await (await fetch(B + a.descriptor)).json();
  if (d.weapon && id.includes(filter)) weapons.push({ id, ...d.weapon });
}
// family → the clip whose pose shows the grip (KayKit Rig_Medium names)
const CLIP = {
  rifle: 'Ranged_2H_Aiming', shotgun: 'Ranged_2H_Aiming', heavy: 'Ranged_2H_Aiming', pistol: 'Ranged_1H_Aiming',
  crossbow: 'Ranged_1H_Aiming', thrown: 'Throw', shield: 'Melee_Blocking', '2h': 'Melee_2H_Idle', '1h': 'Idle_A',
  tool: 'Idle_A', wand: 'Ranged_Magic_Raise',
};
const clipOf = (w) => (w.family === 'crossbow' && w.hand === 'both' ? 'Ranged_2H_Aiming' : CLIP[w.family] ?? 'Idle_A');
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11', '--window-size=1300,820'] });
const p = await b.newPage({ viewport: { width: 1280, height: 760 } });
const shots = [];
for (const w of weapons) {
  const clip = clipOf(w);
  await p.goto(`http://127.0.0.1:5331/?char=${char}&clip=${clip}&n=1&px=300&sh=0&weapons=1&weapon=${w.id}`);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
  await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
  await p.waitForTimeout(900); // playing: the pose is mid-clip, not frame 0
  shots.push({ label: `${w.id.replace(/^kk\./, '')} · ${w.family}/${w.hand} · ${clip}`, png: (await p.screenshot({ type: 'png' })).toString('base64') });
  console.log(w.id, clip);
}
const cols = 6, cw = 440, ch = 400;
const rows = Math.ceil(shots.length / cols);
await p.setViewportSize({ width: cols * cw, height: rows * ch });
await p.setContent('<canvas id="o"></canvas>');
await p.evaluate(async ({ shots, cols, cw, ch, rows }) => {
  const o = document.getElementById('o');
  o.width = cols * cw; o.height = rows * ch;
  const x = o.getContext('2d');
  x.fillStyle = '#222'; x.fillRect(0, 0, o.width, o.height);
  x.font = '11px sans-serif';
  for (let i = 0; i < shots.length; i++) {
    const img = await createImageBitmap(await (await fetch('data:image/png;base64,' + shots[i].png)).blob());
    const cx = (i % cols) * cw, cy = Math.floor(i / cols) * ch;
    // centre crop, 1:1 pixels
    x.drawImage(img, img.width / 2 - cw / 2, img.height / 2 - (ch - 16) / 2 + 10, cw, ch - 16, cx, cy, cw, ch - 16);
    x.fillStyle = '#fff'; x.fillText(shots[i].label, cx + 4, cy + ch - 4);
  }
}, { shots, cols, cw, ch, rows });
await p.locator('#o').screenshot({ path: out });
await b.close();
console.log(`${shots.length} weapons → ${out}`);
