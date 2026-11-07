// Socket check, numbers (catalogue 48): per curated character, Idle_A paused, each published socket's world position
// against the posed bounds and joints. Expected:
//   feet:     y ≈ 0 (on the ground), x/z inside the footprint;
//   head_top: above the head joint, at or below the bounds' top (a hat may rise higher), x/z near the head;
//   chest:    between the chest joint and the head joint in height, in front of the chest joint (character faces +z),
//             not outside the bounds;
//   overhead: above the bounds' top (reference).
// Flags anything outside those bands. Usage: node scripts/socket-report.mjs [ids comma list]
import { chromium } from 'playwright-core';

const only = process.argv[2] ?? '';
const B = 'http://127.0.0.1:5331/assets/';
const ptr = await (await fetch(B + 'catalogue.json')).json();
const cat = await (await fetch(B + ptr.catalogue)).json();
const ids = [];
for (const [id, a] of Object.entries(cat.assets)) {
  if (a.kind !== 'character' || (only && !only.split(',').includes(id))) continue;
  const d = await (await fetch(B + a.descriptor)).json();
  if (d.sockets) ids.push({ id, sockets: d.sockets });
}
const b = await chromium.launch({ headless: false, args: ['--use-angle=d3d11'] });
const p = await b.newPage({ viewport: { width: 800, height: 600 } });
const f = (v) => v.toFixed(3);
let flagged = 0;
for (const { id, sockets } of ids) {
  await p.goto(`http://127.0.0.1:5331/?char=${id}&clip=Idle_A&n=1&paused=1&sh=0&inst=0&merge=0&socketmarks=head_top,chest,feet,overhead`);
  await p.waitForFunction('window.__avatr?.ready === true', null, { timeout: 120000 });
  const r = await p.evaluate(() => window.__avatr.socketReport());
  const issues = [];
  const s = r.sockets;
  const h = r.max[1];
  for (const n of ['head_top', 'chest', 'feet']) {
    if (!s[n]) issues.push(`${n} missing (published: ${!!sockets[n]})`);
  }
  if (s.feet) {
    if (Math.abs(s.feet[1]) > 0.03) issues.push(`feet y ${f(s.feet[1])} (ground 0)`);
    if (s.feet[0] < r.min[0] || s.feet[0] > r.max[0] || s.feet[2] < r.min[2] || s.feet[2] > r.max[2]) issues.push(`feet outside footprint`);
  }
  if (s.head_top && r.head) {
    if (s.head_top[1] <= r.head[1]) issues.push(`head_top y ${f(s.head_top[1])} below the head joint ${f(r.head[1])}`);
    if (s.head_top[1] > h + 0.02) issues.push(`head_top y ${f(s.head_top[1])} above the bounds' top ${f(h)}`);
    const dxz = Math.hypot(s.head_top[0] - r.head[0], s.head_top[2] - r.head[2]);
    if (dxz > 0.15 * h) issues.push(`head_top ${f(dxz)} m off the head axis`);
  }
  if (s.chest && r.chest && r.head) {
    if (s.chest[1] < r.chest[1] - 0.05 * h || s.chest[1] > r.head[1]) issues.push(`chest y ${f(s.chest[1])} outside [chest ${f(r.chest[1])}, head ${f(r.head[1])}]`);
    if (s.chest[2] < r.chest[2]) issues.push(`chest z ${f(s.chest[2])} behind the chest joint ${f(r.chest[2])} (faces +z)`);
    if (s.chest[2] > r.max[2] + 0.02) issues.push(`chest z ${f(s.chest[2])} in front of the bounds ${f(r.max[2])}`);
  }
  if (s.overhead && s.overhead[1] < h) issues.push(`overhead y ${f(s.overhead[1])} below the bounds' top ${f(h)}`);
  flagged += issues.length ? 1 : 0;
  const rel = (n) => (s[n] ? `${n} ${f(s[n][1] / h)}h` : `${n} -`);
  console.log(`${issues.length ? 'FLAG' : 'ok  '} ${id.padEnd(30)} h ${f(h)} · ${rel('feet')} · ${rel('chest')} · ${rel('head_top')} · ${rel('overhead')}${issues.length ? '\n       ' + issues.join('\n       ') : ''}`);
}
await b.close();
console.log(`${ids.length} characters, ${flagged} flagged`);
