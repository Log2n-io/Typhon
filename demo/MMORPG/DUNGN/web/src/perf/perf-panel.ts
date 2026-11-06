// On-screen evidence (prototypes.md §1.4, README §6.2): fps, frame-time percentiles, draw calls, active meshes,
// triangles, instances, GPU memory (own buffer accounting), JS heap.

import { type Engine, type Scene, SceneInstrumentation } from '@babylonjs/core';
import type { RenderStats } from '../render/placeholders';

const FRAME_WINDOW = 300;

export interface PerfSnapshot {
  fps: number;
  frameMs: { p50: number; p95: number; p99: number };
  cpuMs: { p50: number; p95: number; p99: number };
  drawCalls: number;
  activeMeshes: number;
  triangles: number;
  instances: number;
  gpuMiB: number;
  heapMiB: number | null;
  view: string;
}

export class PerfPanel {
  private readonly frames: number[] = [];
  private readonly cpu: number[] = [];
  private last = performance.now();
  private elapsed = 0;
  private readonly instr: SceneInstrumentation;
  private readonly el: HTMLElement;
  private readonly engine: Engine;
  private readonly scene: Scene;
  private readonly stats: () => RenderStats;
  private readonly view: () => string;

  constructor(el: HTMLElement, engine: Engine, scene: Scene, stats: () => RenderStats, view: () => string) {
    this.el = el;
    this.engine = engine;
    this.scene = scene;
    this.stats = stats;
    this.view = view;
    this.instr = new SceneInstrumentation(scene);
    scene.onAfterRenderObservable.add(() => this.tick(true));
  }

  /** Page CPU of one frame: wall time around scene.render() (D17: the gate, not the frame interval). */
  recordCpu(ms: number): void {
    this.cpu.push(ms);
    if (this.cpu.length > FRAME_WINDOW) this.cpu.shift();
  }

  /**
   * Called after each scene render (rendered = true) and by the 2D views' own loop (rendered = false), so the panel stays
   * live when the 3D scene is not rendering; then old orbit CPU samples are dropped: they are not this view's page CPU.
   */
  tick(rendered: boolean): void {
    if (!rendered) this.cpu.length = 0;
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

  snapshot(): PerfSnapshot {
    const s = this.stats();
    const fr = percentiles(this.frames);
    const mem = (performance as unknown as { memory?: { usedJSHeapSize: number } }).memory;
    return {
      fps: this.engine.getFps(),
      frameMs: fr,
      cpuMs: percentiles(this.cpu),
      drawCalls: this.instr.drawCallsCounter.current,
      activeMeshes: this.scene.getActiveMeshes().length,
      triangles: s.triangles,
      instances: s.instances,
      gpuMiB: s.gpuBytes / 1048576,
      heapMiB: mem ? mem.usedJSHeapSize / 1048576 : null,
      view: this.view(),
    };
  }

  private render(): void {
    const p = this.snapshot();
    const f = (v: number, d = 1) => (Number.isFinite(v) ? v.toFixed(d) : 'n/a');
    this.el.textContent = [
      `view         ${p.view}`,
      `fps          ${f(p.fps, 0)}`,
      `page CPU ms  p50 ${f(p.cpuMs.p50, 2)}  p95 ${f(p.cpuMs.p95, 2)}  p99 ${f(p.cpuMs.p99, 2)}`,
      `interval ms  p50 ${f(p.frameMs.p50)}  p95 ${f(p.frameMs.p95)}  p99 ${f(p.frameMs.p99)}  (compositor, not evidence)`,
      `draw calls   ${p.drawCalls}`,
      `meshes       ${p.activeMeshes} active`,
      `triangles    ${p.triangles.toLocaleString()}`,
      `instances    ${p.instances}`,
      `GPU (dungn)  ${f(p.gpuMiB, 2)} MiB`,
      `JS heap      ${p.heapMiB === null ? 'n/a' : f(p.heapMiB) + ' MiB'}`,
    ].join('\n');
  }
}

function percentiles(values: number[]): { p50: number; p95: number; p99: number } {
  if (values.length === 0) return { p50: NaN, p95: NaN, p99: NaN };
  const a = [...values].sort((x, y) => x - y);
  const at = (q: number) => a[Math.min(a.length - 1, Math.max(0, Math.ceil(q * a.length) - 1))]!; // nearest rank
  return { p50: at(0.5), p95: at(0.95), p99: at(0.99) };
}
