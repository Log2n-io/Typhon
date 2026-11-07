// Street determinism check (M4, mmo-main): the perspective street at the gate's configuration (street-C-slod, N = 2 048)
// must render byte-identically on a cold load and a warm reload, through a fresh load AND through the gate's setup path
// (load at n = 1, grow with setOptions + setCount), and the two paths must give byte-identical frames. Exits non-zero
// otherwise. Background: the grow path silently lost `charrecv=0` when the lab rewrote the URL (0.283 % of the pixels).
// Usage: node scripts/street-check.mjs → ../../doc/design/AVATR/img/m4-street-{fresh,grow}.png
import { readFileSync } from 'node:fs';
import { parityCheck } from './lib/parity.mjs';

// the gate's own street-C-slod flags, read from gate-m3.sh so the check follows the gate
const gate = readFileSync(new URL('./gate-m3.sh', import.meta.url), 'utf8');
const m = /\[street-C-slod\]="street \S+ (\S*) ([\d,]+)"/.exec(gate);
if (!m) {
  console.log('street-C-slod not found in gate-m3.sh');
  process.exit(1);
}
const flags = m[1];
const n = Math.max(...m[2].split(',').map(Number));
const ok = await parityCheck({
  base: `http://127.0.0.1:5331/?char=kk.adv.knight&scenario=walk-hit-4&lodt=6&tiers=&custom=1&inst=1&street=150&paused=1${flags}`,
  modes: [['fresh', `&n=${n}`], ['grow', '&n=1', n]],
  img: (k) => `../../doc/design/AVATR/img/m4-street-${k}.png`,
  probe: (r) => ({ characters: r.characters, multiCalls: r.multiCalls, sub: r.multiSubDraws, shadow: r.shadowInstances, dropped: r.multiDropped, vat: r.vatCharacters, near: r.tierNear, mid: r.tierMid, far: r.tierFar, farthest: r.tierFarthest }),
  maxDiff: 0,
});
console.log(ok ? 'street-check OK' : 'street-check FAILED');
process.exit(ok ? 0 : 1);
