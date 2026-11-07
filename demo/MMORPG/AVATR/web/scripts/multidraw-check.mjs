// Multi-draw check: 39 curated characters, arrays per-template vs arrays + multi-draw, paused, no shadows. Each mode must
// render byte-identically on a cold load and a warm reload (deterministic reference), and the two modes must agree within
// the tolerance. Exits non-zero otherwise.
// Usage: node scripts/multidraw-check.mjs → ../../doc/design/AVATR/img/m3-multidraw-{arr,md}.png
import { parityCheck } from './lib/parity.mjs';

const ok = await parityCheck({
  base: `http://127.0.0.1:5331/?n=39&inst=1&px=150&paused=1&sh=${process.env.SH ?? '0'}&clip=Idle_A&perfState=1`,
  modes: [['arr', '&arrays=1&multidraw=0'], ['md', '&arrays=1&multidraw=1']],
  img: (k) => `../../doc/design/AVATR/img/m3-multidraw-${k}.png`,
  probe: (r) => ({ draws: r.drawCalls, glDraws: r.glDraws, prog: r.glProgramSwitches, tex: r.glTextureBinds, multiCalls: r.multiCalls, sub: r.multiSubDraws, vis: r.visible }),
  maxDiff: Number(process.env.MAXDIFF ?? 0.001), // measured 0.076 % (deterministic since M4)
});
console.log(ok ? 'multidraw-check OK' : 'multidraw-check FAILED');
process.exit(ok ? 0 : 1);
