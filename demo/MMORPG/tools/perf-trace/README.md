# perf-trace — D17 frame-cost measurement

**Owner:** `mmo-avatr` — [session](https://claude.ai/code/session_01UCUestHmC75DWuUB3FNKFi) (maintainer), shared by every
MMORPG prototype. Rule: [`0MAIN/decisions.md` D17](../../doc/design/0MAIN/decisions.md).

Measures what a WebGL page costs per frame, the D17 way: **headed Chrome**, gated on **page CPU per frame**, **GPU
time** and **missed vsyncs**, with a CDP trace attributing every slow frame. It does not use rAF-interval p95 alone,
headless numbers, or Babylon's `frameTimeCounter`. One invocation can run a whole **scaling series** and fit slope
(marginal cost) and intercept (fixed overhead).

```bash
cd demo/MMORPG/tools/perf-trace && npm ci          # once; uses playwright-core's Chromium
node perf-trace.mjs --url <page> [flags]
```

**Before a run:** close your own viewer tabs and dev pages that render (an open Babylon page renders continuously and
costs GPU). Runs from every session on the machine are serialised by a lock (below); the pre-flight records whether the
machine was idle.

## Examples

**AVATR, near-path scaling series** (1/10/50/100 mixed characters, full pose path):

```bash
node perf-trace.mjs --url "http://127.0.0.1:5331/?char=kk.adv.knight&clip=Walking_A" \
  --ready "window.__avatr?.ready === true" \
  --probe "window.__avatr.probe()" \
  --setup "window.__avatr.setOptions({merge:true}).then(() => window.__avatr.setCount(\$v))" --series 1,10,50,100 \
  --gpu-pass --heap --label mmo-avatr --duration 10 --warmup 3 --out ../../AVATR/generated/near-series.json
```

**One step, vsync off** (isolates page cost from presentation pacing):

```bash
node perf-trace.mjs --url "http://127.0.0.1:5311/" --ready "window.terra?.idle" --probe "window.terra.frameStats()" --vsync off
```

## Flags

| Flag | Default | Meaning |
|---|---|---|
| `--url` | required | Page to open |
| `--ready <expr>` | `true` | JS expression polled (every 100 ms, 180 s timeout) until truthy: before each `--setup` (so a setup never runs while the page boots) and again after it, before warm-up |
| `--probe <expr>` | none | JS expression evaluated **once per rAF** during the measured window; must return an object of numbers. Reserved keys: `cpu` (page CPU ms this frame), `gpu` (GPU execution ms of the frame). Every other numeric key (draw calls, triangles, counts…) is summarised as an extra |
| `--setup <expr>` | none | JS expression run before each step; every `$v` is replaced by the step value (numbers stay numbers, other values are JSON-quoted). A returned promise is awaited |
| `--series a,b,c` | one step | Values for `$v`; one browser session, one JSON |
| `--fresh-check <param>` | off | With `--gpu-pass`: reload each step fresh at `url&<param>=<value>` and warn when the setup path's GPU differs by more than 2× |
| `--fast` | off | Preset for D22 windows: `--duration 4 --warmup 2` (later flags override) |
| `--duration <s>` | 10 | Measured window per step |
| `--warmup <s>` | 3 | Wait after `ready` before measuring (shader compiles, first GCs) |
| `--vsync on\|off` | on | `off` adds `--disable-gpu-vsync --disable-frame-rate-limit` |
| `--heap [bytes]` | off | Sampling heap profiler (CDP `HeapProfiler.startSampling`, interval default 32768 B, objects collected by major and minor GC **included**, so it measures allocation volume, not survivors) during each step's measured window. Adds `heap: {sampledBytes, bytesPerSecond, bytesPerFrame, top: [{function, url, line, column, bytes, share}]}`. Gate on `bytesPerFrame`: it does not depend on machine load at a capped frame rate (bytes per second falls with every missed frame) |
| `--heap-top <n>` | 20 | Call sites kept in `heap.top` and `cpuProfile.top` |
| `--cpu-profile [µs]` | off | Sampling CPU profiler (CDP `Profiler`, interval default 200 µs) during each measured window. Adds `cpuProfile: {samples, busyShare, top: [{function, url, line, samples, selfMs, share}]}` (self time, idle excluded). The profiler itself costs CPU: do not mix its steps with gated ones |
| `--gpu-pass` | off | After the gating pass, re-run the same series in a **second browser with vsync off and `perfGpu=1`** in the URL; each step gets `gpuPass: {reliable, p50…, cpuWithTimer}` and `fit.gpuPassP50/P95`. This is the only GPU time D17 accepts |
| `--state-pass` | off | After the other passes, re-run the series (requested vsync mode, `perfState=1` in the URL) with the page's [`browser/state-probe.ts`](browser/state-probe.ts) on; each step gets `statePass: {glDraws, glDrawsInstanced, glDrawsNonInstanced, glInstances, glProgramSwitches, glTextureBinds, glBufferBinds, glVaoBinds, glUboBinds, glUboUpdates, glFramebufferBinds, glUniformUploads}` (p50…) and `fit` gets `state.<key>P50` (slope per unit of `$v` = per character, per chunk…). D21: draw calls flat or sub-linear in N |
| `--size WxH` | 1920x1080 | Viewport at DPR 1 (`--force-device-scale-factor=1`); the run **fails** unless the `--canvas` element's drawing buffer is exactly W×H at DPR 1. Recorded as `size` in the JSON. **Results are comparable only at equal size**: LOD / impostor / tier switches are in pixels (ASSET: 3 493 vs 7 362 mesh trees at 10 k for two window heights) |
| `--canvas <selector>` | `canvas` | The canvas whose drawing buffer `--size` verifies |
| `--visible-key <k>` | none | Probe key counting the subjects actually drawn (inside the frustum). Each step records `visible: {min, expected, ok}`; a step whose minimum over its frames is below the step value **fails**, and the process exits 1 after writing the JSON. D-rule (Loïc): every scaling series keeps all N in view; culling is measured as its own labelled series |
| `--visible-expect <n>` | step value | Fixed expected count for `--visible-key` when `$v` is not the subject count (e.g. a variety ladder at N = 100 over `models = $v`) |
| `--record <expr>` | none | JS expression evaluated after each step's window; its JSON value is stored as `step.record` (e.g. the camera) |
| `--label <name>` | `pid N` | Session name written into the lock and the report |
| `--idle-gpu <%>` / `--idle-cpu <%>` | 10 / 15 | Pre-flight thresholds: above them the run warns and records `preflight.idle: false` |
| `--angle <backend\|default>` | per platform | ANGLE backend: win32 `d3d11`, darwin `metal`, others `default` (no flag). Recorded as `angle` with `platform` |
| `--refresh-hz <n>` | 60 | Display refresh rate: the vsync period used by the GPU reliability rule (never the frame interval, which equals the frame cost with vsync off) |
| `--allow-software` | off | Without it, a run whose WebGL renderer is software (SwiftShader, llvmpipe, "Software") **fails** right after load: a wrong backend silently falls back to software (macOS with `d3d11`) |
| `--headless` | off | Smoke runs only: D17 forbids headless numbers as evidence |
| `--out <file>` | none | Also write the JSON there (always printed on stdout; per-step one-liners on stderr) |

## Page contract

The tool knows nothing about the page. The page exposes what it wants measured through `--probe`:

- **`cpu`**: wall time of the page's own render call, measured **around** it (e.g. `t = performance.now();
  scene.render(); cpu = performance.now() - t`). That is page CPU per frame: JS plus GL command submission.
- **`gpu`**: GPU execution time of the frame from `EXT_disjoint_timer_query_webgl2` (exposed by the playwright-core
  Chromium on Windows/D3D11; `gl.timerQuery` in the report records it per run). Use the browser module
  [`browser/gpu-timer.ts`](browser/gpu-timer.ts) (engine-agnostic `new GpuTimer(gl)`, `begin()`, `end()`, `last`;
  Babylon wiring in its header; import it by relative path and add the folder to Vite's `server.fs.allow`, which then
  replaces Vite's default list: AVATR allows `['..', '../../tools/perf-trace/browser', '../../ASSET/reader-ts']`).
  **Start the timer only when the URL has `perfGpu=1`**: perf-trace sets `perfGpu=0` in the gating pass and
  `perfGpu=1` in the `--gpu-pass`. Measured facts behind this rule (ANGLE/D3D11, 2026-11-06):
  - **With vsync on, GPU timer queries are unusable**, whatever their placement: samples are bimodal, a cluster at one
    vsync period beside the real cost. Babylon's `EngineInstrumentation.captureGPUFrameTime`: p50 16.6 / 15.3 / 15.1 ms at
    10 / 50 / 100 AVATR characters; AVATR's own timer, even beginning after a forced swap-chain acquire: UNRELIABLE at
    50 and 100. (An earlier "fixed" result came from two timers interfering: WebGL allows one active `TIME_ELAPSED`
    query, so never enable Babylon's instrumentation next to `GpuTimer`.)
  - **With vsync off, the series is unimodal and monotonic**: AVATR 1 / 10 / 50 / 100 characters: 0.06 / 0.15 / 0.68 /
    1.96 ms.
  - **The timer costs page CPU**: TERRA's CPU p95 went from 1.0 to 17.5 ms with it running. Hence the separate pass.
- **Power states**: absolute CPU and GPU numbers move with clocks. With vsync on, a lightly loaded GPU/CPU downclocks
  (AVATR 50 characters: GPU 1.74 ms vsync on vs 0.80 ms off; page CPU 3.16 vs 1.45 ms). Compare steps and series
  measured in the same mode only. D17: **page CPU and missed vsyncs are gated in the vsync-on pass** (what players get);
  **GPU time comes only from the vsync-off `--gpu-pass`** and reads as GPU cost at unthrottled clocks (a lower bound of
  what a downclocked GPU takes; the gate's margin must allow for it).
- When the page gives no `gpu`, the report falls back to **GPU-process main-thread busy time per frame** from the
  trace, and says so in `gpu.source`. That is CPU time of Chrome's GPU process (command decoding, ANGLE, `Present`
  waits), **not GPU execution time**: use it as a hint, never as a gate.

## State-change probe (D21)

[`browser/state-probe.ts`](browser/state-probe.ts) wraps one WebGL2 context's methods (any engine) and counts per frame:
draws by kind with instance totals, `useProgram` switches (only when the program changes), texture binds, buffer and VAO
binds, uniform-buffer binds and `bufferSubData` on `UNIFORM_BUFFER`, framebuffer binds, `uniform*` uploads. It adds a
call per GL call, so it runs **only** when the URL has `perfState=1` (the `--state-pass`). Wiring in its header; spread
`probe.last` into your `--probe` object (keys start with `gl`).

## Machine lock and pre-flight

- **Lock:** every run takes an exclusive machine-wide lock, `%TEMP%/mmorpg-perf.lock` (JSON: `pid`, `label`,
  `started`), for the whole invocation (both passes). A second run prints `waiting for the machine lock held by '<label>'`
  and polls every 5 s. A lock whose PID is dead or older than 2 h is stale and removed. Released on exit, Ctrl+C or
  Ctrl+Break. `PERF_TRACE_LOCK` overrides the path (tests only).
- **Pre-flight:** first waits (≤ 15 s) for any playwright browser still exiting (ours after a pass, or an orphan of a
  previous run), then samples ~2 s of CPU (OS counters) and GPU **per process** (Windows `\GPU Engine(*)\Utilization
  Percentage`, max over a process's engine types, averaged over the samples). The tool's own process tree is excluded;
  `gpuPct` and the idle decision use the **external** sum; `gpuTopExternal` names the top 5 consumers (name, pid, %);
  `gpuTotalNvidiaSmi` keeps the raw total. Above `--idle-gpu` / `--idle-cpu` the run prints a WARNING naming the
  culprits and records `idle: false`. It does not abort: a contaminated run stays visible in its own data. Every pass
  also waits for its browser to exit after closing it.

## Output

```jsonc
{ "tool": "perf-trace 0.1.0 (D17)", "url": "…", "vsync": "on", "gl": { "renderer": "…", "timerQuery": true },
  "steps": [ { "value": 10, "frames": 600,
      "cpu": { "p50", "p95", "p99", "max" },            // from probe.cpu
      "gpu": { "source": "…", "reliable": true, "UNRELIABLE": "reason, only when not reliable", "p50", "p95", "p99", "max" },
      "gpuProcessMsPerFrame": { … },                     // always, from the trace
      "interval": { … }, "missedVsync": 3, "framesOver20ms": 9,
      "extras": { "drawCalls": { … }, "triangles": { … } },
      "gc": { "events", "perSecond", "totalMs", "maxMs" },
      "heap": { "samplingIntervalBytes", "sampledBytes", "bytesPerSecond", "bytesPerFrame", "top": [ { "function", "url", "line", "bytes", "share" } ] }, // --heap
      "slowFrames": [ { "interval", "cpu", "gcMs", "main": ["…"], "gpuProcess": ["DXGISwapChainImageBacking::Present 16.4"] } ] } ],
  "fit": { "cpuP50": { "slope", "intercept", "r2", "points" }, "cpuP95": …, "gpuP50": …, "drawCallsP50": … } }
```

`gpu.reliable` is false (with an `UNRELIABLE` reason) when ≥ 5 % of the samples sit within ±15 % of the vsync period
while the median is below half of it, when the median itself is ≈ one period, or when p95 > 4 × p50 and p95 > half a
period: never gate on such a series; `fit.gpuP50` is not computed when any step is unreliable.

`missedVsync` = frames whose rAF interval exceeded 25 ms. `slowFrames` lists frames over 20 ms with the GC that
overlapped them and the longest renderer-main and GPU-process tasks: a slow frame with an idle main thread and a long
`Present` is presentation pacing, not page cost.

## Remote kit: measuring another machine's browser over the LAN

Runs a measurement plan in a browser on **another machine** (Loïc's MacBook Air M5, a phone, a weak laptop) with nothing installed
there. This PC serves the built apps, `asset serve`, TERRA's host and a runner page on one origin. The remote browser opens one URL,
the runner loads each app in a same-origin iframe, drives it through its page contract (ready predicate, probe), samples frames per
step and POSTs the results back here.

**On this PC (one command, from `tools/perf-trace`):**

```bash
# prerequisites, already running for daily work: asset serve on 5300; TERRA's host for the TERRA views:
#   (demo/MMORPG/TERRA) dotnet run --project src/Mmorpg.Terra.Host -c Release      → 5310
node remote/kit.mjs --plan remote/plans/weak-gpu.json   # builds the plan's apps with their base paths into remote/.build/, serves on :5399
```

It prints the plan's label and step count first: check it. Call `node` directly, not `npm run kit -- --plan …`: under
PowerShell npm drops `--plan` (the 2026-11-07 split run collected the default plan that way). The kit now takes the plan as
`--plan <file>` or as its one positional argument, and exits on any other argument. `npm run kit` (no arguments) is the
default plan.

It prints the LAN URLs, e.g. `http://192.168.1.65:5399/`. The Windows Firewall rule "MMORPG dev (LAN)" already allows inbound TCP 5399 (mmo-main, 2026-11-07). Options: `--plan <file>`, `--port`,
`--host 127.0.0.1` (local dry run, nothing exposed), `--no-build` (reuse `remote/.build/`).

**On the Mac:** open the URL in **Safari** (the browser players will use; no GPU timer, so it reports CPU and frame interval) and then
in **Chrome** (GPU timer available: the plan's `-gpu` runs report GPU ms). Press **Start**. `quick` runs one step per run (a check
that everything loads, ~1 min). The full plan takes about 5 minutes. Keep the window in front: a background tab is throttled.
Plug in the charger, close other apps, and use the same window size for both browsers (the viewport is recorded).

**Plan** `remote/plans/weak-gpu.json` (TERRA's views agreed with mmo-terra 2026-11-07):

| Run | Steps | What it answers |
|---|---|---|
| `avatr-crowd-far` | N = 500 / 1 000 / 2 048 | the VAT crowd on a weak GPU (SWG baseline: 2 048 ≤ 4 ms CPU and GPU) |
| `avatr-street-t6`, `avatr-street-t16` | N = 500 / 1 000 / 2 048 | the street at the default (C + shadow LOD 40 m + tier reception + PCF low) at LOD t = 6 vs 16: **the weak-GPU t decision** |
| `terra-vista`, `terra-town`, `terra-forest` | view distance 2 000 / 1 500 / 1 000 m (forest 1 500 / 1 000) | TERRA's window #6/#7 cameras: the weak class's view distance |
| `avatr-street-t6-gpu`, `terra-vista-gpu` | 2 048 / vd 2 000 | GPU ms (Chrome only, timer query on: its CPU numbers are not comparable) |

Reading TERRA's results: until TERRA renders its props through RENDR's multi-draw (after its grass item), its draw counts are a
worst case for props, not the target (mmo-terra).

Each step loads the app fresh with the step in the URL (`{n}`), waits for ready, warms up (3 s, TERRA 4.5 s after its streaming is
idle), then samples 240 frames: p50 / p95 / max of every probe field plus the rAF frame interval and missed frames (> 1.5 display
periods).

**Results** come back to `tools/perf-trace/remote-results/<time>-<label>.json`:
- client: user agent, refresh rate, viewport and DPR, cores, cross-origin isolation, WebGL renderer and vendor, timer-query and
  multi-draw availability;
- per run and step: the summary, or the error.

If the POST fails, the runner's log on screen is the fallback (copy it).

Each step also records the app's **canvas as measured**: drawing-buffer size, CSS size and MSAA samples (`canvas`, and the first
one in `client.canvas`), so the resolution is read from the run, not from the app's code. If the canvas's CSS size changes between steps (window
resized or moved to another display), the runner logs a warning, turns its bar red, marks the step `resizedFrom` and lists it in
the results' `warnings`: steps on either side are not comparable. A `scale=` step changes the buffer only, never the CSS size.

**Attribution plan** `remote/plans/weak-gpu-attrib.json` (AVATR only, 16 steps): the street at N = 750 and 2 048 for each
skinning mode (`vskin=full|skip|one|off|nolerp`) and `multidraw=0`, the far crowd full vs skip; the slope between the two N is
the GPU µs per character. **Local runs** (this PC, in a D22 window): serve with `--host 127.0.0.1 --port <free port>`, then
`node remote/local-run.mjs --port <port>` drives the same runner in Playwright Chromium and the result file lands in
`remote-results/` as for a remote run.

**Split plan** `remote/plans/weak-gpu-split.json` (`node remote/kit.mjs --plan remote/plans/weak-gpu-split.json`, AVATR only, ~4 min):
the street and the far crowd at N = 2 048, each step changing one thing against the default: `scale=0.5` (a quarter of the
pixels, same LOD and framing), `msaa=0`, `sh=0` (no shadow pass), `lodt=16`: fill vs geometry on the weak GPU. Plus the street
at N = 750 / 1 000, t = 6 and 16: the weak class's N in view. A step's
value can be any query fragment, not only a number (`{n}` is replaced by it).

**Dry run on this box** (2026-11-07, `--host 127.0.0.1`, quick, Playwright Chromium): all 8 runs loaded, sampled and posted. GPU
timer reported in the `-gpu` runs, CPU-only elsewhere, page cross-origin isolated. The numbers are not evidence (not a perf window).

## Tests

`npm test`: the pure helpers in `lib.mjs` (percentiles, least-squares fit, `$v` substitution, GPU reliability rule,
heap aggregation).

## Changelog

- **0.6.11** (2026-11-07): the pre-flight warning names the browser profile (`--user-data-dir` folder) of the top GPU consumers, so a session's forgotten automation browser has an obvious owner.
- **0.6.10** (2026-11-07): the Windows GPU pre-flight keeps the valid counter samples when a GPU engine instance vanishes mid-sample, where it used to fail with "data in one of the performance counter samples is not valid" (AVATR window #5).
- **0.6.9** (2026-11-07): `--fresh-check <param>` (with `--gpu-pass`): each step is reloaded fresh at `url&<param>=<value>` without the setup expression, and its GPU p50 is compared with the setup path's; a gap above 2× warns and lands in `step.freshCheck` (AVATR window #4: a setup path diverged 5× from a fresh load).
- **0.6.8** (2026-11-06): the report's `tool` field reads the version from package.json (it said 0.6.5 since 0.6.6).
- **0.6.16** (2026-11-07): `remote/local-run.mjs` (a plan in local Chromium against a local kit); attribution plan `remote/plans/weak-gpu-attrib.json`.
- **0.6.15** (2026-11-07): kit fails fast on unknown or extra arguments, takes the plan positionally, prints the plan label at start-up; runner warns when the canvas's CSS size changes between steps. README calls `node remote/kit.mjs --plan …`.
- **0.6.14** (2026-11-07): runner records the canvas drawing buffer, CSS size and MSAA samples per step; split plan `remote/plans/weak-gpu-split.json`.
- **0.6.13** (2026-11-07): remote kit (`remote/kit.mjs`, `remote/runner.html`, `remote/plans/weak-gpu.json`, `npm run kit`): run a plan in another machine's browser over the LAN, results posted back.
- **0.6.12** (2026-11-07): `heap.bytesPerFrame` (sampled bytes / frames in the measured window): the load-independent allocation metric (AVATR's AC).
- **0.6.7** (2026-11-06): the GPU and state passes no longer record the CDP trace (nor heap / CPU profiles); only the gating pass reads it. A traced vsync-off step cost 45–60 s (DUNGN); untraced it costs about warm-up + duration.
- **0.6.6** (2026-11-06): `--fast` = `--duration 4 --warmup 2` (D22 windows are capped at 10 min). Browsers are already launched once per pass; they cannot be shared across passes because vsync and the timers are launch flags.
- **0.6.5** (2026-11-06): darwin CPU pre-flight via `top -l 2`; `gpuPass.vsyncEffective` (and UNRELIABLE when the vsync-off flags were ignored, e.g. macOS) with the flags recorded.
- **0.6.4** (2026-11-06): GPU reliability rule uses the display period (`--refresh-hz`), not the frame interval: vsync-off GPU-bound steps were flagged UNRELIABLE by mistake.
- **0.6.3** (2026-11-06): ANGLE backend per platform (`--angle`), software-renderer guard (`--allow-software`), `platform` / `angle` recorded.
- **0.6.2** (2026-11-06): `--visible-expect`.
- **0.6.1** (2026-11-06): pre-flight GPU attributed per process (own tree excluded, top 5 recorded, idle on the
  external sum); waits for exiting browsers before the pre-flight and after each pass. Fixes "not idle" verdicts caused
  by the measuring Chrome itself.
- **0.6.0** (2026-11-06): `--size` (default 1920x1080, DPR 1, verified on the canvas buffer, recorded), `--canvas`,
  `--visible-key` (all-N-in-view check, failing steps exit 1), `--record`.
- **0.5.0** (2026-11-06): `--state-pass` + `browser/state-probe.ts` (D21: draws and GL state changes per frame, fitted).
- **0.4.0** (2026-11-06): machine lock (`--label`), pre-flight idle check (`--idle-gpu`, `--idle-cpu`), `--gpu-pass`
  (vsync-off second browser, `perfGpu` URL contract); GPU guidance corrected (vsync-on GPU timing unusable in any
  placement; the earlier "acquire first" fix was an artefact of two timers interfering); `GpuTimer` no longer queries
  GL state and polls one query per frame.
- **0.3.0** (2026-11-06): `--cpu-profile` (top self time per function per step).
- **0.2.0** (2026-11-06): `--ready` also gates `--setup` (TERRA); `gpu.reliable` / `UNRELIABLE` + no fit on unreliable
  series; GPU-timer guidance (Babylon's query spans the swap-chain wait); `--heap`, `--heap-top`; `gc.perSecond`.
- **0.1.0** (2026-11-06): first shared version.
