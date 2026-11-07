// Skinning parity: the street (VAT tier, hit slot) with every influence evaluated (`vskin=full`) vs zero-weight influences
// skipped (`vskin=skip`, the weak-GPU candidate). The skipped terms are exactly zero, so only summation order differs.
// Each mode cold/warm byte-identical, the two within the tolerance. Exits non-zero otherwise.
// Usage: node scripts/vskin-check.mjs → ../../doc/design/AVATR/img/weak-vskin-{full,skip}.png
import { parityCheck } from './lib/parity.mjs';

const ok = await parityCheck({
  base: 'http://127.0.0.1:5331/?char=kk.adv.knight&scenario=walk-hit-4&tiers=&custom=1&inst=1&street=150&vat=mid&vathit=1&paused=1&n=500&lodt=6',
  modes: [['full', '&vskin=full'], ['skip', '&vskin=skip']],
  img: (k) => `../../doc/design/AVATR/img/weak-vskin-${k}.png`,
  probe: (r) => ({ tris: Math.round(r.triangles), verts: Math.round(r.vertices), sub: r.multiSubDraws, vis: r.visible }),
  maxDiff: Number(process.env.MAXDIFF ?? 0.0005),
});
console.log(ok ? 'vskin-check OK' : 'vskin-check FAILED');
process.exit(ok ? 0 : 1);
