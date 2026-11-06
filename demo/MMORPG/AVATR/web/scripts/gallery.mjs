// M1 gallery: one framed shot per character (its weapon kit in the handslots, a pose clip), composed into contact
// sheets. Correctness evidence, not timing: headless is fine. Output: ../../doc/design/AVATR/img/m1-gallery-<clip>.png
// Usage: node scripts/gallery.mjs [--clip Idle_A] [--cols 8]
import { chromium } from 'playwright-core';
import { writeFileSync } from 'node:fs';

const args = process.argv.slice(2);
const clip = args.includes('--clip') ? args[args.indexOf('--clip') + 1] : 'Idle_A';
const cols = args.includes('--cols') ? Number(args[args.indexOf('--cols') + 1]) : 8;
const extra = args.includes('--extra') ? args[args.indexOf('--extra') + 1] : '&weapons=1';
const name = args.includes('--name') ? args[args.indexOf('--name') + 1] : clip;
const only = args.includes('--only') ? args[args.indexOf('--only') + 1].split(',') : null;
const W = 240, H = 300;
const b = await chromium.launch({ headless: true, args: ['--use-angle=d3d11', '--enable-gpu'] });
const p = await b.newPage({ viewport: { width: W * 2, height: H * 2 } });
await p.goto(`http://127.0.0.1:5331/?n=1&px=420&paused=1&clip=${clip}${extra}`);
await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
await p.addStyleTag({ content: '#panel,#perf,#status{display:none!important}' });
const ids = only ?? (await p.evaluate(() => [...document.querySelectorAll('#panel select')[0].options].map((o) => o.value)));
const shots = [];
for (const id of ids) {
  await p.evaluate(([id, clip]) => window.__avatr.setCharacter(id, clip), [id, clip]);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
  await p.waitForTimeout(400);
  shots.push({ id, png: (await p.screenshot({ type: 'png' })).toString('base64') });
}
const sheet = await p.evaluate(async ({ shots, cols, W, H, clip, name }) => {
  const rows = Math.ceil(shots.length / cols);
  const c = new OffscreenCanvas(cols * W, rows * H + 30);
  const x = c.getContext('2d');
  x.fillStyle = '#20232a'; x.fillRect(0, 0, c.width, c.height);
  x.fillStyle = '#e8e8e8'; x.font = '16px sans-serif';
  x.fillText(`AVATR gallery — ${name} (clip ${clip})`, 8, 20);
  for (const [i, s] of shots.entries()) {
    const img = await createImageBitmap(await (await fetch('data:image/png;base64,' + s.png)).blob());
    const gx = (i % cols) * W, gy = 30 + Math.floor(i / cols) * H;
    x.drawImage(img, gx, gy, W, H);
    x.fillStyle = 'rgba(0,0,0,0.6)'; x.fillRect(gx, gy + H - 18, W, 18);
    x.fillStyle = '#fff'; x.font = '12px sans-serif'; x.fillText(s.id.replace('kk.', ''), gx + 4, gy + H - 5);
  }
  const blob = await c.convertToBlob({ type: 'image/png' });
  const buf = new Uint8Array(await blob.arrayBuffer());
  let bin = ''; for (let i = 0; i < buf.length; i += 0x8000) bin += String.fromCharCode(...buf.subarray(i, i + 0x8000));
  return btoa(bin);
}, { shots, cols, W, H, clip, name });
await b.close();
const out = new URL(`../../../doc/design/AVATR/img/m1-gallery-${name}.png`, import.meta.url);
writeFileSync(out, Buffer.from(sheet, 'base64'));
console.log(`${shots.length} characters → ${out.pathname}`);
