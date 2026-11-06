// Allocation guard (README §10 M3 AC): steady-state JS allocation of the near tier (100 characters on the CPU mixer,
// walk-hit-4, all procedural stages) must stay within budget. Reads the perf JSON written by
// `bash scripts/gate-m3.sh near-heap` (perf-trace --heap: step.heap.bytesPerSecond) and exits non-zero over budget.
// The rate includes Babylon's own per-frame garbage, the perf panel and perf-trace's probe (~3 MB/s of the measured 7.7).
// Usage: node scripts/alloc-check.mjs [json] [budget MB/s]
import { readFileSync } from 'node:fs';

const file = process.argv[2] ?? new URL('../../generated/gate-m3-near-heap.json', import.meta.url);
const budget = Number(process.argv[3] ?? 10);
const d = JSON.parse(readFileSync(file, 'utf8'));
let fail = false;
for (const s of d.steps) {
  const mbs = (s.heap?.bytesPerSecond ?? NaN) / 1e6;
  const ok = Number.isFinite(mbs) && mbs <= budget;
  fail ||= !ok;
  console.log(`N=${s.value}: ${mbs.toFixed(2)} MB/s (budget ${budget}) ${ok ? 'OK' : 'OVER BUDGET'}; GC ${s.gc.perSecond}/s, max ${s.gc.maxMs} ms`);
  if (!ok && s.heap?.top) {
    for (const r of s.heap.top.slice(0, 5)) console.log(`   ${r.function} ${r.url.split('/').pop()}:${r.line}:${r.column} ${(r.share * 100).toFixed(1)} %`);
  }
}
process.exit(fail ? 1 : 0);
