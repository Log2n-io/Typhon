// On-screen evidence (prototypes.md §1.4, README §5.2): fps, frame-time percentiles, draw calls, meshes, triangles,
// instances, chunks, GPU memory (own buffer accounting), JS heap, chunk load latency.

import { type Engine, type Scene, SceneInstrumentation } from '@babylonjs/core';
import type { ChunkStreamer } from '../stream/streamer';

const FRAME_WINDOW = 300;

export interface PerfSnapshot {
  fps: number;
  frameMs: { p50: number; p95: number; p99: number };
  /** Page CPU per frame: wall time around streamer.update + scene.render (D17's gate, not the frame interval). */
  cpuMs: { p50: number; p95: number; p99: number };
  drawCalls: number;
  activeMeshes: number;
  triangles: number;
  instances: number;
  chunksLoaded: number;
  chunksInFlight: number;
  gpuMiB: number;
  heapMiB: number | null;
  chunkLatencyMs: { p50: number; p95: number; n: number };
  camera: { x: number; y: number; z: number };
  viewDistanceM: number;
}

/** What the prop layer drew last rebuild: thin instances per class, and its batches (one draw each) by kind. */
export interface PropStats {
  readonly drawn: readonly number[];
  readonly kitDraws: number;
  readonly impostorDraws: number;
  readonly placeholderDraws: number;
}

export class PerfPanel {
  /** Set by main once the prop layer exists. */
  props: PropStats | null = null;
  private readonly frames: number[] = [];
  private readonly cpu: number[] = [];
  /** Page CPU of the last frame (for scripted probes, D17). */
  lastCpuMs = 0;

  /** Draw calls of the last frame (cheap, for the per-frame probe). */
  get drawCalls(): number {
    return this.instr.drawCallsCounter.current;
  }
  private last = performance.now();
  private readonly instr: SceneInstrumentation;
  private elapsed = 0;

  private readonly el: HTMLElement;
  private readonly engine: Engine;
  private readonly scene: Scene;
  private readonly streamer: ChunkStreamer;
  private readonly cameraPos: () => { x: number; y: number; z: number };

  constructor(
    el: HTMLElement,
    engine: Engine,
    scene: Scene,
    streamer: ChunkStreamer,
    cameraPos: () => { x: number; y: number; z: number },
  ) {
    this.el = el;
    this.engine = engine;
    this.scene = scene;
    this.streamer = streamer;
    this.cameraPos = cameraPos;
    this.instr = new SceneInstrumentation(scene);
  }

  /**
   * Called by the render loop after the timed window: frame-interval bookkeeping, and the text refresh every 250 ms.
   * Kept out of scene.render() so it never lands in the measured page CPU (review).
   */
  tick(): void {
    const now = performance.now();
    const dt = now - this.last;
    this.last = now;
    this.frames.push(dt);
    if (this.frames.length > FRAME_WINDOW) this.frames.shift();
    this.elapsed += dt;
    if (this.elapsed >= 250) {
      this.elapsed = 0;
      this.render();
    }
  }

  /** Called by the render loop with the page's own CPU time for the frame. */
  recordCpu(ms: number): void {
    this.lastCpuMs = ms;
    this.cpu.push(ms);
    if (this.cpu.length > FRAME_WINDOW) this.cpu.shift();
  }

  snapshot(): PerfSnapshot {
    const s = this.streamer.stats;
    const mem = (performance as unknown as { memory?: { usedJSHeapSize: number } }).memory;
    const lat = percentiles(s.latenciesMs);
    const fr = percentiles(this.frames);
    return {
      fps: this.engine.getFps(),
      frameMs: { p50: fr.p50, p95: fr.p95, p99: fr.p99 },
      cpuMs: percentiles(this.cpu),
      drawCalls: this.instr.drawCallsCounter.current,
      activeMeshes: this.scene.getActiveMeshes().length,
      triangles: this.streamer.triangles,
      instances: this.props ? this.props.drawn.reduce((a, b) => a + b, 0) : 0, // thin instances (props + dressing)
      chunksLoaded: s.loaded,
      chunksInFlight: s.inFlight,
      gpuMiB: s.gpuBytes / 1048576,
      heapMiB: mem ? mem.usedJSHeapSize / 1048576 : null,
      chunkLatencyMs: { p50: lat.p50, p95: lat.p95, n: s.latenciesMs.length },
      camera: this.cameraPos(),
      viewDistanceM: this.streamer.viewDistanceM,
    };
  }

  private render(): void {
    const p = this.snapshot();
    const s = this.streamer.stats;
    const f = (v: number, d = 1) => v.toFixed(d);
    this.el.textContent = [
      `fps          ${f(p.fps, 0)}`,
      `frame ms     p50 ${f(p.frameMs.p50)}  p95 ${f(p.frameMs.p95)}  p99 ${f(p.frameMs.p99)}  (interval)`,
      `page CPU ms  p50 ${f(p.cpuMs.p50, 2)}  p95 ${f(p.cpuMs.p95, 2)}  p99 ${f(p.cpuMs.p99, 2)}`,
      `draw calls   ${p.drawCalls}`,
      `meshes       ${p.activeMeshes} active`,
      `triangles    ${(p.triangles / 1e6).toFixed(2)} M (loaded)`,
      `instances    ${p.instances} thin` + (this.props
        ? `  (batches: ${this.props.kitDraws} mesh, ${this.props.impostorDraws} impostor, ${this.props.placeholderDraws} placeholder)`
        : ''),
      `chunks       ${p.chunksLoaded} loaded, ${p.chunksInFlight} in flight, ${s.queued} queued`,
      `chunk load   p50 ${f(p.chunkLatencyMs.p50)} ms  p95 ${f(p.chunkLatencyMs.p95)} ms  (n=${p.chunkLatencyMs.n})`,
      `GPU (terra)  ${f(p.gpuMiB)} MiB`,
      // D24: GPU memory is the fixed texture arrays (line above); per LOD only chunks and drawn-patch triangles.
      ...s.perLod.map((l, k) => (l.chunks ? `  LOD${k}       ${String(l.chunks).padStart(4)} ch  ${(l.triangles / 1e6).toFixed(2)} Mtri` : "")).filter(Boolean),
      `JS heap      ${p.heapMiB === null ? 'n/a' : f(p.heapMiB) + ' MiB'}`,
      `view dist    ${p.viewDistanceM} m`,
      `camera       ${f(p.camera.x, 0)}, ${f(p.camera.y, 0)}, ${f(p.camera.z, 0)}`,
      s.lastError ? `ERROR        ${s.lastError}` : '',
    ].join('\n');
  }
}

function percentiles(values: number[]): { p50: number; p95: number; p99: number } {
  if (values.length === 0) return { p50: NaN, p95: NaN, p99: NaN };
  const a = [...values].sort((x, y) => x - y);
  const at = (q: number) => a[Math.min(a.length - 1, Math.floor(q * a.length))]!;
  return { p50: at(0.5), p95: at(0.95), p99: at(0.99) };
}
