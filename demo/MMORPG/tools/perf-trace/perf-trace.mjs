#!/usr/bin/env node
// perf-trace — D17 frame-cost measurement for any WebGL page. See README.md for flags, page contract and output.
import { chromium } from 'playwright-core';
import { readFileSync, writeFileSync } from 'node:fs';
import { acquireLock, LOCK_PATH, preflight, waitForBrowsersGone } from './machine.mjs';
import { angleBackend, isSoftwareRenderer } from './lib.mjs';

// The report's tool version comes from package.json: a literal drifted (0.6.5 in reports from 0.6.7, DUNGN).
const VERSION = JSON.parse(readFileSync(new URL('./package.json', import.meta.url), 'utf8')).version;
import { gpuReliability, linearFit, round3, roundAll, substitute, summary, topAllocations, topSelfTime } from './lib.mjs';

const HELP = `usage: perf-trace --url <url> [--ready <expr>] [--probe <expr>] [--setup <expr> --series a,b,c]
                  [--fast] [--fresh-check param] [--duration 10] [--warmup 3] [--vsync on|off] [--heap [bytes]] [--heap-top 20] [--cpu-profile [µs]]
                  [--gpu-pass] [--state-pass] [--size 1920x1080] [--canvas sel] [--visible-key k] [--visible-expect n] [--record expr] [--angle <backend|default>] [--allow-software] [--label <session>] [--idle-gpu 10] [--idle-cpu 15] [--headless] [--out report.json]`;

function parseArgs(argv) {
  const o = { duration: 10, warmup: 3, vsync: 'on', headless: false, ready: 'true', probe: null, setup: null, series: null, url: null, out: null, heap: 0, heapTop: 20, cpuProfile: 0, gpuPass: false, statePass: false, size: [1920, 1080], canvas: 'canvas', visibleKey: null, visibleExpect: null, record: null, freshCheck: null, label: null, idleGpu: 10, idleCpu: 15, angle: null, allowSoftware: false, refreshHz: 60 };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    const next = () => {
      if (i + 1 >= argv.length) {
        throw new Error(`${a} needs a value`);
      }
      return argv[++i];
    };
    switch (a) {
      case '--url': o.url = next(); break;
      case '--ready': o.ready = next(); break;
      case '--probe': o.probe = next(); break;
      case '--setup': o.setup = next(); break;
      case '--series': o.series = next().split(',').map((s) => s.trim()).filter(Boolean); break;
      // --fast: the D22 10-minute window preset (4 s measured, 2 s warm-up); a later --duration/--warmup overrides it
      case '--fast': o.duration = 4; o.warmup = 2; break;
      // --fresh-check <param>: after the GPU pass, reload each step FRESH (url&<param>=<value>, no setup) and compare its
      // GPU time with the setup path's; a > 2× gap flags a setup path that diverges from a fresh load (AVATR window #4)
      case '--fresh-check': o.freshCheck = next(); break;
      case '--duration': o.duration = Number(next()); break;
      case '--warmup': o.warmup = Number(next()); break;
      case '--vsync': o.vsync = next(); break;
      case '--headless': o.headless = true; break;
      case '--angle': o.angle = next(); break;
      case '--allow-software': o.allowSoftware = true; break;
      case '--refresh-hz': o.refreshHz = Number(next()); break;
      case '--heap': {
        const v = argv[i + 1];
        o.heap = v !== undefined && /^\d+$/.test(v) ? Number(argv[++i]) : 32768;
        break;
      }
      case '--heap-top': o.heapTop = Number(next()); break;
      case '--cpu-profile': {
        const v = argv[i + 1];
        o.cpuProfile = v !== undefined && /^\d+$/.test(v) ? Number(argv[++i]) : 200;
        break;
      }
      case '--out': o.out = next(); break;
      case '--gpu-pass': o.gpuPass = true; break;
      case '--state-pass': o.statePass = true; break;
      case '--size': {
        const m = /^(\d+)x(\d+)$/.exec(next());
        if (!m) {
          throw new Error('--size is WxH, e.g. 1920x1080');
        }
        o.size = [Number(m[1]), Number(m[2])];
        break;
      }
      case '--canvas': o.canvas = next(); break;
      case '--visible-key': o.visibleKey = next(); break;
      case '--visible-expect': o.visibleExpect = Number(next()); break;
      case '--record': o.record = next(); break;
      case '--label': o.label = next(); break;
      case '--idle-gpu': o.idleGpu = Number(next()); break;
      case '--idle-cpu': o.idleCpu = Number(next()); break;
      case '--help': case '-h': console.log(HELP); process.exit(0); break;
      default: throw new Error(`unknown argument ${a}\n${HELP}`);
    }
  }
  if (!o.url) {
    throw new Error(`--url is required\n${HELP}`);
  }
  if (o.series && !o.setup) {
    throw new Error('--series needs --setup (an expression using $v)');
  }
  if (o.vsync !== 'on' && o.vsync !== 'off') {
    throw new Error('--vsync is on or off');
  }
  return o;
}

const opts = parseArgs(process.argv.slice(2));
const label = opts.label ?? `pid ${process.pid}`;

/** The URL a pass opens: `perfGpu=1` only in the GPU pass, so the page runs its GPU timer there and nowhere else. */
/** The URL a pass opens: `perfGpu=1` only in the GPU pass, `perfState=1` only in the state pass (page-side probes). */
function passUrl(perfGpu, perfState = false) {
  const u = new URL(opts.url);
  u.searchParams.set('perfGpu', perfGpu ? '1' : '0');
  u.searchParams.set('perfState', perfState ? '1' : '0');
  return u.toString();
}

let browser = null;
let page = null;
let cdp = null;
let gl = null;
let render = null;

// ANGLE backend per platform (win32 d3d11, darwin metal, linux default), overridable: a wrong one makes Chrome fall back
// to software rendering silently (seen on macOS with d3d11).
const angle = angleBackend(process.platform, opts.angle);

async function openPass(vsync, perfGpu, perfState = false) {
  browser = await chromium.launch({
    headless: opts.headless,
    args: [
      ...(angle === 'default' ? [] : [`--use-angle=${angle}`]),
      '--enable-gpu',
      '--ignore-gpu-blocklist',
      `--window-size=${opts.size[0] + 40},${opts.size[1] + 160}`,
      '--force-device-scale-factor=1',
      ...(vsync === 'off' ? ['--disable-gpu-vsync', '--disable-frame-rate-limit'] : []),
    ],
  });
  page = await browser.newPage({ viewport: { width: opts.size[0], height: opts.size[1] }, deviceScaleFactor: 1 });
  await page.goto(passUrl(perfGpu, perfState));
  // LOD / impostor switches are in pixels (ASSET): a run is comparable only at a fixed drawing-buffer size. Verified, not assumed.
  await page.waitForSelector(opts.canvas, { timeout: 60000 });
  render = await page.evaluate((sel) => {
    const c = document.querySelector(sel);
    return { canvasWidth: c?.width ?? 0, canvasHeight: c?.height ?? 0, dpr: window.devicePixelRatio, innerWidth: window.innerWidth, innerHeight: window.innerHeight };
  }, opts.canvas);
  if (render.canvasWidth !== opts.size[0] || render.canvasHeight !== opts.size[1] || render.dpr !== 1) {
    throw new Error(
      `render size mismatch: canvas ${render.canvasWidth}x${render.canvasHeight} at DPR ${render.dpr}, expected ${opts.size[0]}x${opts.size[1]} at DPR 1 ` +
        `(the page must size '${opts.canvas}' to the viewport with no device-ratio scaling)`,
    );
  }
  gl = await page.evaluate(() => {
    const c = document.createElement('canvas').getContext('webgl2');
    const e = c?.getExtension('WEBGL_debug_renderer_info');
    return { renderer: e ? c.getParameter(e.UNMASKED_RENDERER_WEBGL) : '?', timerQuery: !!c?.getExtension('EXT_disjoint_timer_query_webgl2') };
  });
  if (isSoftwareRenderer(gl.renderer) && !opts.allowSoftware) {
    throw new Error(
      `software WebGL renderer '${gl.renderer}' (ANGLE backend '${angle}', platform ${process.platform}): the numbers would not be ` +
        'evidence. Fix the backend with --angle, or pass --allow-software for a smoke run.',
    );
  }
  cdp = await page.context().newCDPSession(page);
}

/**
 * One step. `trace` = record the CDP trace (and the heap / CPU profiles): only the gating pass reads it (slow-frame
 * attribution, GC, GPU-process fallback). The GPU and state passes read the page probe only; tracing an uncapped
 * vsync-off pass (thousands of frames per second) cost 45–60 s per step for nothing (DUNGN, 2026-11-06).
 */
async function measureStep(value, trace = true) {
  // Ready BEFORE setup too: a setup that calls into the page must not run while the page is still booting (TERRA).
  await page.waitForFunction(opts.ready, null, { timeout: 180000, polling: 100 });
  if (opts.setup) {
    await page.evaluate((src) => Promise.resolve(new Function(`return (${src});`)()), substitute(opts.setup, value));
  }
  await page.waitForFunction(opts.ready, null, { timeout: 180000, polling: 100 });
  await page.waitForTimeout(opts.warmup * 1000);

  const events = [];
  const onData = (e) => events.push(...e.value);
  const traceDone = trace ? new Promise((r) => cdp.once('Tracing.tracingComplete', r)) : null;
  if (trace) {
    cdp.on('Tracing.dataCollected', onData);
    await cdp.send('Tracing.start', {
      categories: 'devtools.timeline,disabled-by-default-devtools.timeline,disabled-by-default-devtools.timeline.frame,v8,v8.gc,gpu',
      transferMode: 'ReportEvents',
    });
  }
  if (trace && opts.heap > 0) {
    await cdp.send('HeapProfiler.enable');
    await cdp.send('HeapProfiler.startSampling', {
      samplingInterval: opts.heap,
      includeObjectsCollectedByMajorGC: true,
      includeObjectsCollectedByMinorGC: true,
    });
  }
  if (trace && opts.cpuProfile > 0) {
    await cdp.send('Profiler.enable');
    await cdp.send('Profiler.setSamplingInterval', { interval: opts.cpuProfile });
    await cdp.send('Profiler.start');
  }
  const rows = await page.evaluate(
    ({ ms, probeSrc }) =>
      new Promise((resolve) => {
        const probe = probeSrc ? new Function(`return (${probeSrc});`) : null;
        const rows = [];
        const t0 = performance.now();
        let last = t0;
        function tick(now) {
          const row = { t: now, interval: now - last };
          if (probe) {
            const v = probe();
            if (v && typeof v === 'object') {
              for (const [k, x] of Object.entries(v)) {
                if (typeof x === 'number' && Number.isFinite(x)) {
                  row[k] = x;
                }
              }
            }
          }
          rows.push(row);
          last = now;
          if (now - t0 < ms) {
            requestAnimationFrame(tick);
          } else {
            resolve(rows);
          }
        }
        requestAnimationFrame(tick);
      }),
    { ms: opts.duration * 1000, probeSrc: opts.probe },
  );
  const cpuProfile = trace && opts.cpuProfile > 0 ? (await cdp.send('Profiler.stop')).profile : null;
  const heapProfile = trace && opts.heap > 0 ? (await cdp.send('HeapProfiler.stopSampling')).profile : null;
  if (trace) {
    await cdp.send('Tracing.end');
    await traceDone;
    cdp.off('Tracing.dataCollected', onData);
  }
  const step = analyse(value, rows, events);
  if (opts.visibleKey) {
    const seen = rows.slice(1).map((r) => r[opts.visibleKey]).filter((x) => typeof x === 'number');
    const min = seen.length ? Math.min(...seen) : null;
    const expected = opts.visibleExpect ?? (typeof value === 'number' ? value : null);
    step.visible = { key: opts.visibleKey, min, expected, ok: min !== null && (expected === null || min >= expected) };
    if (!step.visible.ok) {
      console.error(`perf-trace: STEP ${value} FAILED: ${opts.visibleKey} min ${min} < ${expected} (not every subject was inside the frustum)`);
    }
  }
  if (opts.record) {
    step.record = await page.evaluate((src) => new Function(`return (${src});`)(), opts.record);
  }
  if (cpuProfile) {
    step.cpuProfile = { samplingIntervalUs: opts.cpuProfile, ...topSelfTime(cpuProfile, opts.heapTop) };
  }
  if (heapProfile) {
    step.heap = { samplingIntervalBytes: opts.heap, ...topAllocations(heapProfile, opts.heapTop, opts.duration) };
    // per frame: load-independent at a capped frame rate (bytes per second drops with every missed frame); the sampling
    // window is the measured window, whose frames are `rows`
    step.heap.bytesPerFrame = rows.length > 0 ? Math.round(step.heap.sampledBytes / rows.length) : null;
  }
  return step;
}

function analyse(value, rows, events) {
  const frames = rows.slice(1);
  const threads = (re) =>
    new Set(events.filter((e) => e.ph === 'M' && e.name === 'thread_name' && re.test(e.args?.name ?? '')).map((e) => `${e.pid}:${e.tid}`));
  const mainTids = threads(/^CrRendererMain$/);
  const gpuTids = threads(/^CrGpuMain$/);
  // Trace ts are µs on the trace clock, rows are performance.now() ms: aligned on the first FireAnimationFrame task
  // (approximate to one task, enough to attribute 20 ms frames).
  const raf = events.filter((e) => e.ph === 'X' && e.name === 'FireAnimationFrame' && mainTids.has(`${e.pid}:${e.tid}`)).sort((a, b) => a.ts - b.ts);
  const offset = raf.length && frames.length ? raf[0].ts / 1000 - frames[0].t : 0;
  const gc = events.filter((e) => e.ph === 'X' && /^(MinorGC|MajorGC|V8\.GCScavenger|V8\.GCFinalizeMC)$/.test(e.name) && e.dur > 0);
  const gpuTasks = events.filter((e) => e.ph === 'X' && e.name === 'RunTask' && gpuTids.has(`${e.pid}:${e.tid}`));
  const overlap = (list, s, e) => list.filter((x) => x.ts / 1000 < e && (x.ts + x.dur) / 1000 > s);
  const longest = (tids, s, e) =>
    events
      .filter((x) => x.ph === 'X' && x.dur > 1000 && tids.has(`${x.pid}:${x.tid}`) && x.ts / 1000 < e && (x.ts + x.dur) / 1000 > s)
      .sort((a, b) => b.dur - a.dur)
      .slice(0, 4)
      .map((x) => `${x.name} ${(x.dur / 1000).toFixed(1)}`);
  const window = (f) => [f.t - f.interval + offset, f.t + offset];
  const gpuProcess = frames.map((f) => {
    const [s, e] = window(f);
    return overlap(gpuTasks, s, e).reduce((acc, x) => acc + Math.min(e, (x.ts + x.dur) / 1000) - Math.max(s, x.ts / 1000), 0);
  });
  const keys = [...new Set(frames.flatMap((f) => Object.keys(f)).filter((k) => k !== 't' && k !== 'interval'))];
  const col = (k) => frames.map((f) => f[k]).filter((v) => v !== undefined);
  const slow = frames
    .filter((f) => f.interval > 20)
    .map((f) => {
      const [s, e] = window(f);
      return {
        atMs: round3(f.t),
        interval: round3(f.interval),
        ...Object.fromEntries(keys.map((k) => [k, round3(f[k])])),
        gcMs: round3(overlap(gc, s, e).reduce((acc, x) => acc + x.dur, 0) / 1000),
        main: longest(mainTids, s, e),
        gpuProcess: longest(gpuTids, s, e),
      };
    });
  const hasGpu = col('gpu').length > 0;
  // The DISPLAY period, not the frame interval: with vsync off the interval is the frame cost itself, so a GPU-bound
  // frame would match "one period" and be flagged by mistake (AVATR gate run, 2026-11-06). --refresh-hz, default 60.
  const period = 1000 / opts.refreshHz;
  const gpuCheck = hasGpu ? gpuReliability(col('gpu'), period) : { reliable: false, reason: 'fallback source' };
  return {
    value,
    frames: frames.length,
    cpu: col('cpu').length ? roundAll(summary(col('cpu'))) : null,
    gpu: hasGpu
      ? {
          source: 'probe.gpu (page-reported GPU execution time, e.g. EXT_disjoint_timer_query_webgl2)',
          reliable: gpuCheck.reliable,
          ...(gpuCheck.reliable ? {} : { UNRELIABLE: gpuCheck.reason }),
          ...roundAll(summary(col('gpu'))),
        }
      : { source: 'trace: GPU-process main-thread busy time per frame (FALLBACK, not GPU execution time)', ...roundAll(summary(gpuProcess)) },
    gpuProcessMsPerFrame: roundAll(summary(gpuProcess)),
    interval: roundAll(summary(frames.map((f) => f.interval))),
    missedVsync: frames.filter((f) => f.interval > 25).length,
    framesOver20ms: slow.length,
    extras: Object.fromEntries(keys.filter((k) => k !== 'cpu' && k !== 'gpu').map((k) => [k, roundAll(summary(col(k)))])),
    gc: {
      events: gc.length,
      perSecond: round3(gc.length / opts.duration),
      totalMs: round3(gc.reduce((s, x) => s + x.dur, 0) / 1000),
      maxMs: round3(Math.max(0, ...gc.map((x) => x.dur)) / 1000),
    },
    slowFrames: slow.slice(0, 30),
  };
}

const values = (opts.series ?? [null]).map((v) => (v === null ? null : Number.isFinite(Number(v)) ? Number(v) : v));
const release = await acquireLock(label);
// A browser still exiting (ours or a previous run's) must not be sampled as "another session" (mmo-main, 2026-11-06).
const before = await waitForBrowsersGone(15000);
const pre = { browsersWait: before, ...(await preflight(2000, opts.idleGpu, opts.idleCpu)) };
for (const w of pre.warnings) {
  console.error(`perf-trace: WARNING ${w}`);
}

// Pass 1 (gating): the requested vsync mode, page GPU timer OFF (perfGpu=0): page CPU, missed vsyncs, extras.
const steps = [];
await openPass(opts.vsync, false);
for (const v of values) {
  const step = await measureStep(v);
  steps.push(step);
  console.error(
    `step ${v ?? '-'}: cpu p50 ${step.cpu?.p50 ?? 'n/a'} ms, gpu p50 ${step.gpu.p50} ms${step.gpu.reliable === false ? ' (UNRELIABLE)' : ''}, ` +
      `missed vsync ${step.missedVsync}/${step.frames}${step.heap ? `, alloc ${(step.heap.bytesPerFrame / 1e3).toFixed(1)} kB/frame (${(step.heap.bytesPerSecond / 1e6).toFixed(2)} MB/s)` : ''}`,
  );
}
await browser.close();
await waitForBrowsersGone(15000);

// Pass 2 (--gpu-pass): vsync OFF, page GPU timer ON (perfGpu=1): GPU execution time only (D17: never read GPU time with
// vsync on, never gate CPU with the timer running).
if (opts.gpuPass) {
  await openPass('off', true);
  for (const [i, v] of values.entries()) {
    const g = await measureStep(v, false);
    // Did vsync-off actually take effect? With it off, frames run faster than the display period; a median interval at
    // the period means the flags were ignored (suspected on macOS / Metal) and the GPU numbers then span present waits.
    const effective = (g.interval.p50 ?? 0) < 0.75 * (1000 / opts.refreshHz) ? 'off' : 'ON (vsync flags ignored)';
    steps[i].gpuPass = {
      vsync: 'off',
      vsyncEffective: effective,
      flags: ['--disable-gpu-vsync', '--disable-frame-rate-limit'],
      ...g.gpu,
      ...(effective === 'off' ? {} : { reliable: false, UNRELIABLE: `vsync still on in the GPU pass (interval p50 ${g.interval.p50} ms)` }),
      cpuWithTimer: g.cpu,
    };
    console.error(`gpu pass ${v ?? '-'}: gpu p50 ${g.gpu.p50} ms${g.gpu.reliable === false ? ' (UNRELIABLE)' : ''}`);
  }
  if (opts.freshCheck) {
    for (const [i, v] of values.entries()) {
      const u = new URL(passUrl(true));
      u.searchParams.set(opts.freshCheck, String(v));
      await page.goto(u.toString());
      await page.waitForFunction(opts.ready, null, { timeout: 180000, polling: 100 });
      await page.waitForTimeout(opts.warmup * 1000);
      const gpus = await page.evaluate(
        ({ probeSrc }) =>
          new Promise((resolve) => {
            const probe = new Function(`return (${probeSrc});`);
            const xs = [];
            const t0 = performance.now();
            const tick = () => {
              const g = probe()?.gpu;
              if (typeof g === 'number' && Number.isFinite(g)) xs.push(g);
              if (performance.now() - t0 < 2000) requestAnimationFrame(tick);
              else resolve(xs);
            };
            requestAnimationFrame(tick);
          }),
        { probeSrc: opts.probe },
      );
      const fresh = gpus.length ? summary(gpus).p50 : null;
      const setupP50 = steps[i].gpuPass?.p50 ?? null;
      const ratio = fresh && setupP50 ? setupP50 / fresh : null;
      const ok = ratio === null || (ratio <= 2 && ratio >= 0.5);
      steps[i].freshCheck = { param: opts.freshCheck, gpuP50: fresh === null ? null : round3(fresh), ratio: ratio === null ? null : round3(ratio), ok };
      if (!ok) {
        console.error(`perf-trace: WARNING step ${v}: setup-path GPU ${setupP50} ms vs fresh load ${round3(fresh)} ms (×${round3(ratio)}): the setup path diverges`);
      } else {
        console.error(`fresh check ${v}: gpu p50 ${fresh === null ? 'n/a' : round3(fresh)} ms (×${ratio === null ? 'n/a' : round3(ratio)})`);
      }
    }
  }
  await browser.close();
  await waitForBrowsersGone(15000);
}

// Pass 3 (--state-pass): vsync on, page state probe ON (perfState=1): GL draw calls and state changes per frame (D21).
// Counts do not depend on timing; the probe's CPU cost never reaches the gating pass.
if (opts.statePass) {
  await openPass(opts.vsync, false, true);
  for (const [i, v] of values.entries()) {
    const g = await measureStep(v, false);
    steps[i].statePass = Object.fromEntries(Object.entries(g.extras).filter(([k]) => k.startsWith('gl')));
    const d = steps[i].statePass.glDraws?.p50;
    console.error(`state pass ${v ?? '-'}: draws p50 ${d ?? 'n/a'}, program switches p50 ${steps[i].statePass.glProgramSwitches?.p50 ?? 'n/a'}`);
  }
  await browser.close();
  await waitForBrowsersGone(15000);
}
release();

const fit = (pick) => {
  const pts = steps.filter((s) => typeof s.value === 'number').map((s) => ({ x: s.value, y: pick(s) })).filter((p) => p.y !== null && p.y !== undefined);
  const f = linearFit(pts);
  return f ? { slope: round3(f.slope), intercept: round3(f.intercept), r2: round3(f.r2), points: f.points } : null;
};
const extraKeys = [...new Set(steps.flatMap((s) => Object.keys(s.extras)))];
const report = {
  tool: `perf-trace ${VERSION} (D17, D21)`,
  refreshHz: opts.refreshHz,
  size: { requested: opts.size, ...render },
  label,
  url: opts.url,
  lock: LOCK_PATH,
  preflight: pre,
  headless: opts.headless,
  vsync: opts.vsync,
  gl,
  platform: process.platform,
  angle,
  allowSoftware: opts.allowSoftware,
  duration: opts.duration,
  warmup: opts.warmup,
  setup: opts.setup,
  probe: opts.probe,
  steps,
  fit:
    steps.length > 1
      ? {
          note: 'linear least squares over the series: slope = marginal cost per unit of $v, intercept = fixed overhead',
          cpuP50: fit((s) => s.cpu?.p50),
          cpuP95: fit((s) => s.cpu?.p95),
          gpuP50: steps.every((s) => s.gpu.reliable !== false) ? fit((s) => s.gpu.p50) : 'not fitted: a step has an UNRELIABLE gpu series',
          ...(opts.gpuPass
            ? {
                gpuPassP50: steps.every((s) => s.gpuPass?.reliable !== false) ? fit((s) => s.gpuPass?.p50) : 'not fitted: a GPU-pass step is UNRELIABLE',
                gpuPassP95: steps.every((s) => s.gpuPass?.reliable !== false) ? fit((s) => s.gpuPass?.p95) : 'not fitted: a GPU-pass step is UNRELIABLE',
              }
            : {}),
          ...(opts.statePass
            ? Object.fromEntries(
                [...new Set(steps.flatMap((s) => Object.keys(s.statePass ?? {})))].map((k) => [`state.${k}P50`, fit((s) => s.statePass?.[k]?.p50)]),
              )
            : {}),
          ...Object.fromEntries(extraKeys.map((k) => [`${k}P50`, fit((s) => s.extras[k]?.p50)])),
        }
      : null,
};
const text = JSON.stringify(report, null, 1);
if (opts.out) {
  writeFileSync(opts.out, text);
}
console.log(text);
const failed = steps.filter((s) => s.visible && !s.visible.ok).map((s) => s.value);
if (failed.length) {
  console.error(`perf-trace: ${failed.length} step(s) FAILED the --visible-key check: ${failed.join(', ')}`);
  process.exit(1);
}
