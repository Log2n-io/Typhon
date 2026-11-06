/**
 * GPU frame time from EXT_disjoint_timer_query_webgl2 (perf-trace, D17). Engine-agnostic: call `begin()` just before
 * the frame's draws and `end()` just after; read `last` (ms, NaN until a result resolves, a few frames late).
 *
 * RULES (measured on ANGLE/D3D11, AVATR + TERRA, 2026-11-06):
 * - Read GPU time ONLY in a vsync-OFF pass (perf-trace `--gpu-pass`). With vsync on, the query's GPU timeline includes
 *   waits (swap-chain / present): samples are bimodal, a cluster at one vsync period beside the real cost, whatever the
 *   placement. Touching the default framebuffer before `beginQuery` did NOT remove it once measured alone.
 * - Never run the timer in the pass that gates page CPU: it inflated TERRA's CPU p95 from 1.0 to 17.5 ms. This version
 *   makes no state query and checks only the oldest pending query, twice per frame, but the gating pass still runs without
 *   it (perf-trace adds `perfGpu=0` to the URL of the CPU pass and `perfGpu=1` to the GPU pass: start the timer only
 *   when `perfGpu=1`).
 *
 * Babylon wiring:
 *   if (new URLSearchParams(location.search).get('perfGpu') === '1') {
 *     const timer = new GpuTimer((engine as unknown as { _gl: WebGL2RenderingContext })._gl);
 *     scene.onBeforeRenderObservable.add(() => timer.begin());
 *     scene.onAfterRenderObservable.add(() => timer.end());
 *     // probe: { gpu: timer.last }
 *   }
 * Do not also enable Babylon's EngineInstrumentation.captureGPUFrameTime: WebGL allows one active TIME_ELAPSED query.
 */

interface TimerExt {
  readonly TIME_ELAPSED_EXT: number;
  readonly GPU_DISJOINT_EXT: number;
}

export class GpuTimer {
  /** Latest resolved GPU time of a frame, ms; NaN until one resolves. Disjoint results are dropped. */
  last = Number.NaN;
  private readonly ext: TimerExt | null;
  private readonly pending: WebGLQuery[] = [];
  private active: WebGLQuery | null = null;

  constructor(private readonly gl: WebGL2RenderingContext | null) {
    this.ext = (gl?.getExtension('EXT_disjoint_timer_query_webgl2') as TimerExt | null) ?? null;
  }

  get available(): boolean {
    return this.ext !== null;
  }

  begin(): void {
    const gl = this.gl;
    const ext = this.ext;
    if (!gl || !ext || this.active) {
      return;
    }
    this.poll(); // also here: with vsync off results lag many frames, and a full backlog must keep draining
    if (this.pending.length >= 8) {
      return; // results are not coming back fast enough: skip this frame rather than pile up queries
    }
    const q = gl.createQuery();
    if (!q) {
      return;
    }
    gl.beginQuery(ext.TIME_ELAPSED_EXT, q);
    this.active = q;
  }

  end(): void {
    const gl = this.gl;
    const ext = this.ext;
    if (!gl || !ext || !this.active) {
      return;
    }
    gl.endQuery(ext.TIME_ELAPSED_EXT);
    this.pending.push(this.active);
    this.active = null;
    this.poll();
  }

  /** Resolves the oldest pending query if its result is available (one availability check per call). */
  private poll(): void {
    const gl = this.gl;
    const ext = this.ext;
    const q = this.pending[0];
    if (!gl || !ext || !q || !(gl.getQueryParameter(q, gl.QUERY_RESULT_AVAILABLE) as boolean)) {
      return;
    }
    this.pending.shift();
    const ns = gl.getQueryParameter(q, gl.QUERY_RESULT) as number;
    const disjoint = gl.getParameter(ext.GPU_DISJOINT_EXT) as boolean;
    gl.deleteQuery(q);
    if (!disjoint) {
      this.last = ns / 1e6;
    }
  }
}
