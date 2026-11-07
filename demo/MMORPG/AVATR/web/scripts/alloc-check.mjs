// Allocation guard (README §10 M3 AC): steady-state JS allocation of the near tier (100 characters on the CPU mixer,
// walk-hit-4, all procedural stages) must stay within budget. Reads the perf JSON written by
// `bash scripts/gate-m3.sh near-heap` (perf-trace >= 0.6.12 --heap: step.heap.bytesPerFrame) and exits non-zero over
// budget. The metric is BYTES PER FRAME: at a vsync-capped frame rate it does not depend on machine load (bytes per second
// falls with every missed frame), so the guard runs outside perf windows. MB/s at 60 fps is derived for reading.
// The volume includes Babylon's own per-frame garbage, the perf panel and perf-trace's probe.
// Usage: node scripts/alloc-check.mjs [json] [budget bytes/frame, default 166 667 = 10 MB/s at 60 fps]
import { readFileSync } from 'node:fs';

const file = process.argv[2] ?? new URL('../../generated/gate-m3-near-heap.json', import.meta.url);
const budget = Number(process.argv[3] ?? 166667);
const d = JSON.parse(readFileSync(file, 'utf8'));
let fail = false;
for (const s of d.steps) {
  const bpf = s.heap?.bytesPerFrame ?? NaN;
  const ok = Number.isFinite(bpf) && bpf <= budget;
  fail ||= !ok;
  const missed = s.missedVsync ? `; missed vsync ${s.missedVsync}/${s.frames} (the per-frame number holds)` : '';
  console.log(
    `N=${s.value}: ${(bpf / 1e3).toFixed(1)} kB/frame = ${((bpf * 60) / 1e6).toFixed(2)} MB/s at 60 fps (budget ${(budget / 1e3).toFixed(1)} kB/frame) ` +
      `${ok ? 'OK' : Number.isFinite(bpf) ? 'OVER BUDGET' : 'NO bytesPerFrame (perf-trace < 0.6.12?)'}; GC ${s.gc.perSecond}/s, max ${s.gc.maxMs} ms${missed}`,
  );
  if (!ok && s.heap?.top) {
    for (const r of s.heap.top.slice(0, 5)) console.log(`   ${r.function} ${r.url.split('/').pop()}:${r.line}:${r.column} ${(r.share * 100).toFixed(1)} %`);
  }
}
process.exit(fail ? 1 : 0);
