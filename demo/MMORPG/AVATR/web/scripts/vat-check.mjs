// VAT parity check: 39 curated characters, Walking_A paused, CPU skinning vs the VAT tier (vat=all). Each mode must render
// byte-identically on a cold load and a warm reload (deterministic reference), and the two must agree within the
// tolerance. Exits non-zero otherwise.
// Usage: node scripts/vat-check.mjs → ../../doc/design/AVATR/img/m3-vat-{arr,md}.png
import { parityCheck } from './lib/parity.mjs';

const ok = await parityCheck({
  base: `http://127.0.0.1:5331/?n=39&inst=1&px=150&paused=1&sh=${process.env.SH ?? '0'}&perfState=1&clip=Walking_A`,
  modes: [['arr', ''], ['md', '&vat=all']],
  img: (k) => `../../doc/design/AVATR/img/m3-vat-${k}.png`,
  probe: (r) => ({ vat: r.vatCharacters, rows: r.vatRows, bakeMs: r.vatBakeMs, draws: r.drawCalls, glDraws: r.glDraws, prog: r.glProgramSwitches, tex: r.glTextureBinds, multiCalls: r.multiCalls, sub: r.multiSubDraws, vis: r.visible }),
  maxDiff: Number(process.env.MAXDIFF ?? 0.002), // measured 0.185 % (deterministic since M4)
});
console.log(ok ? 'vat-check OK' : 'vat-check FAILED');
process.exit(ok ? 0 : 1);
