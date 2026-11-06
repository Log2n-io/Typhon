/**
 * On-screen perf panel (README §7, prototypes §1.4): evidence, not impressions.
 */
import { type Engine, type Scene, SceneInstrumentation } from '@babylonjs/core';

/** Rolling window of samples with percentiles. */
export class Window {
  private readonly buf: Float64Array;
  private n = 0;
  private head = 0;

  constructor(size: number) {
    this.buf = new Float64Array(size);
  }

  push(v: number): void {
    this.buf[this.head] = v;
    this.head = (this.head + 1) % this.buf.length;
    this.n = Math.min(this.n + 1, this.buf.length);
  }

  /** p in [0, 1]; NaN when empty. */
  percentile(p: number): number {
    if (this.n === 0) {
      return Number.NaN;
    }
    const s = Array.from(this.buf.subarray(0, this.n)).sort((a, b) => a - b);
    return s[Math.min(this.n - 1, Math.floor(p * this.n))] ?? Number.NaN;
  }
}

export interface PerfSource {
  /** Pose-core µs this frame per tier (sampling + blending + IK + node writes). */
  poseMicros: Readonly<Record<string, number>>;
  /** Characters per tier. */
  counts: Readonly<Record<string, number>>;
  /** Wall time of the last scene.render() call, ms, measured around it by the render loop (JS + GL command submission). */
  renderMs: number;
}

export class PerfPanel {
  readonly instr: SceneInstrumentation;
  private readonly frame = new Window(240);
  /** CPU time of scene.render() measured around the call: what the page costs, independent of vsync pacing. (Babylon's
   * frameTimeCounter was rejected: it reported 15-29 ms in frames whose rAF interval was 21 ms.) */
  private readonly cpu = new Window(240);
  /** Of which shadow maps and other render targets. */
  private readonly rtt = new Window(240);
  /** Frames whose interval exceeded 1.5 × 16.67 ms, i.e. a vsync actually missed, since load. */
  private missed = 0;
  private frames = 0;
  private readonly pose = new Map<string, Window>();
  private last = 0;
  private mem = { textures: 0, buffers: 0 };
  private memAt = -1e9;

  constructor(
    private readonly engine: Engine,
    private readonly scene: Scene,
    private readonly el: HTMLElement,
    private readonly source: PerfSource,
  ) {
    this.instr = new SceneInstrumentation(scene);
    this.instr.captureFrameTime = true;
    this.instr.captureRenderTargetsRenderTime = true;
    scene.onAfterRenderObservable.add(() => this.tick());
  }

  private tick(): void {
    const dt = this.engine.getDeltaTime();
    this.frame.push(dt);
    this.cpu.push(this.source.renderMs);
    this.rtt.push(this.instr.renderTargetsRenderTimeCounter.current);
    this.frames++;
    if (this.frames > 60 && dt > 25) {
      this.missed++;
    }
    for (const [tier, us] of Object.entries(this.source.poseMicros)) {
      let w = this.pose.get(tier);
      if (!w) {
        w = new Window(240);
        this.pose.set(tier, w);
      }
      w.push(us);
    }
    const now = performance.now();
    if (now - this.last < 250) {
      return;
    }
    this.last = now;
    this.el.textContent = this.render();
  }

  private render(): string {
    const f = (v: number, d = 2): string => (Number.isFinite(v) ? v.toFixed(d) : 'n/a');
    const tris = this.scene.getActiveIndices() / 3;
    if (performance.now() - this.memAt > 2000) {
      this.mem = gpuMemoryEstimate(this.scene); // walks every buffer: refreshed every 2 s, not at the panel's 4 Hz
      this.memAt = performance.now();
    }
    const mem = this.mem;
    const heap = (performance as Performance & { memory?: { usedJSHeapSize: number } }).memory?.usedJSHeapSize;
    const playing = this.scene.animationGroups.filter((g) => g.isPlaying).length;
    const lines = [
      `fps          ${f(this.engine.getFps(), 1)}`,
      `interval ms  p50 ${f(this.frame.percentile(0.5))}  p95 ${f(this.frame.percentile(0.95))}  p99 ${f(this.frame.percentile(0.99))}`,
      `CPU frame ms p50 ${f(this.cpu.percentile(0.5))}  p95 ${f(this.cpu.percentile(0.95))}  (shadows/RTT p95 ${f(this.rtt.percentile(0.95))})`,
      `missed vsync ${String(this.missed)} of ${String(this.frames)}`,
      `draw calls   ${String(this.instr.drawCallsCounter.current)}`,
      `active mesh  ${String(this.scene.getActiveMeshes().length)}`,
      `triangles    ${tris.toLocaleString('en-US')}`,
      `GPU mem est  ${f(mem.textures / 2 ** 20, 1)} MB tex + ${f(mem.buffers / 2 ** 20, 1)} MB buf`,
      `JS heap      ${heap === undefined ? 'n/a' : `${f(heap / 2 ** 20, 1)} MB`}`,
      `BJS groups   ${String(playing)} playing${playing > 0 ? '  ← ONE-WRITER VIOLATION' : ''}`,
    ];
    for (const [tier, w] of this.pose) {
      const n = this.source.counts[tier] ?? 0;
      lines.push(`pose ${tier.padEnd(7)} ${String(n)} chars  p50 ${f(w.percentile(0.5), 1)} µs  p95 ${f(w.percentile(0.95), 1)} µs`);
    }
    lines.push(`timer        ${crossOriginIsolated ? 'isolated (fine)' : 'NOT isolated (coarse µs)'}`);
    return lines.join('\n');
  }
}

/**
 * Own accounting of GPU memory: textures (w × h × 4 B, × 4/3 with mips; compressed formats are over-estimated until
 * KTX2 lands) plus vertex and index buffers. An estimate, labelled as such.
 */
export function gpuMemoryEstimate(scene: Scene): { textures: number; buffers: number } {
  let textures = 0;
  const seen = new Set<unknown>();
  for (const t of scene.textures) {
    const it = t.getInternalTexture();
    if (!it || seen.has(it)) {
      continue;
    }
    seen.add(it);
    const bytes = it.width * it.height * 4 * Math.max(1, it.depth || 1);
    textures += it.generateMipMaps ? (bytes * 4) / 3 : bytes;
  }
  let buffers = 0;
  for (const g of scene.geometries) {
    for (const kind of g.getVerticesDataKinds()) {
      // Raw size from the buffer itself: decoding (getVerticesData) throws on instanced buffers like the thin-instance
      // matrices, and an exception here aborted the frame (seen on the instanced path).
      const vb = g.getVertexBuffer(kind);
      const data = vb?.getData();
      buffers += data ? (Array.isArray(data) ? data.length * 4 : data.byteLength) : 0;
    }
    buffers += (g.getIndices(false, false)?.length ?? 0) * 4;
  }
  return { textures, buffers };
}
