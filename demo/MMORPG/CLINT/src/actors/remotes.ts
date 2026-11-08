// Remote players and bots (design §4.1, §4.3): interest enter/leave → AVATR crowd add/remove; each frame every remote is
// evaluated at the render tick (server tick − interpolation delay) and handed to the layer. No per-frame allocation.

import type { CharacterLayer } from '@mmorpg/avatr';
import { SampleRing } from '../hud/hud';
import { RemoteBlend } from '../sim/remote-blend';
import type { HeightAt, NetClient, RemoteSample } from '../net/net-client';

export interface RemoteStats {
  alive: number;
  /** Remotes with no segment covering the render tick this frame. */
  missing: number;
  delayTicks: number;
  /** Remote correction jumps (cm) for remotes nearer / farther than NEAR_M from the hero (#1615 visual check). */
  nearCm: SampleRing;
  farCm: SampleRing;
}

/** AVATR near tier edge: where a correction is most visible. */
export const NEAR_M = 15;

export class RemoteDriver {
  readonly stats: RemoteStats = { alive: 0, missing: 0, delayTicks: 2, nearCm: new SampleRing(512), farCm: new SampleRing(512) };
  private readonly s: RemoteSample = { x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, heading: 0, mode: 0, mounted: false };
  /** Segment-break blending (no micro-teleports), per dense index. */
  readonly blend = new RemoteBlend();
  private lastNowMs = NaN;
  /** id → dense index into the typed columns below (assigned on enter, freed on leave); live ids iterate as `ids[0..n)`. */
  private readonly index = new Map<number, number>();
  private ids = new Float64Array(256);
  /** Last rendered position per remote (near/far split of corrections): typed columns, no per-frame allocation. */
  private lastX = new Float64Array(256);
  private lastZ = new Float64Array(256);
  private n = 0;
  private readonly sink = (id: number, jumpM: number): void => {
    const k = this.index.get(id);
    const dx = k === undefined ? Infinity : this.lastX[k]! - this.heroX;
    const dz = k === undefined ? Infinity : this.lastZ[k]! - this.heroZ;
    (dx * dx + dz * dz < NEAR_M * NEAR_M ? this.stats.nearCm : this.stats.farCm).push(jumpM * 100);
  };
  /** Hero position, set by the app each frame. */
  heroX = 0;
  heroZ = 0;
  /** Render tick of the last frame (diagnostics: displayed pose vs server truth on one time base). */
  lastTick = NaN;

  /**
   * @param delayTicks interpolation delay: 2 ticks + jitter margin (§4.3); fixed until the real client reports jitter
   */
  constructor(private net: NetClient, private readonly layer: CharacterLayer, private readonly heightAt: HeightAt, delayTicks = 2) {
    this.stats.delayTicks = delayTicks;
    net.onCorrection = this.sink;
  }

  /** Session lost: every remote leaves (the new session re-sends enters). Switches to the new client. */
  rebind(net: NetClient): void {
    for (let k = 0; k < this.n; k++) {
      this.layer.remove(this.ids[k]!);
      this.blend.reset(k);
    }
    this.index.clear();
    this.n = 0;
    this.net = net;
    net.onCorrection = this.sink;
    this.stats.alive = 0;
  }

  /** Applies enter/leave since the last pump. Call after the hero loop has pumped the net this frame. */
  sync(): void {
    const r = this.net.remotes;
    for (const id of r.left) {
      const k = this.index.get(id);
      if (k === undefined) continue;
      this.layer.remove(id);
      this.index.delete(id);
      // Swap-remove: the last remote takes the freed index (columns stay dense).
      const last = --this.n;
      if (k !== last) {
        const moved = this.ids[last]!;
        this.ids[k] = moved;
        this.lastX[k] = this.lastX[last]!;
        this.lastZ[k] = this.lastZ[last]!;
        this.blend.move(last, k);
        this.index.set(moved, k);
      }
    }
    for (const id of r.entered) {
      const info = r.info(id);
      if (!info || this.index.has(id)) continue;
      const look = this.layer.appearance(info.appearanceSeed);
      this.layer.add(id, look.model, look.colours);
      if (this.n === this.ids.length) this.grow();
      this.ids[this.n] = id;
      this.lastX[this.n] = Infinity;
      this.lastZ[this.n] = Infinity;
      this.blend.reset(this.n);
      this.index.set(id, this.n++);
    }
    this.net.ackChanges();
    this.stats.alive = this.n;
  }

  /** Per frame: evaluate every remote at the render tick and drive the layer. */
  frame(nowMs: number): void {
    const dtS = Number.isNaN(this.lastNowMs) ? 0 : Math.min(0.25, (nowMs - this.lastNowMs) / 1000);
    this.lastNowMs = nowMs;
    const tick = this.net.renderTickAt(nowMs);
    this.lastTick = tick;
    this.stats.delayTicks = Math.round((this.net.serverTickAt(nowMs) - tick) * 10) / 10;
    const s = this.s;
    let missing = 0;
    for (let k = 0; k < this.n; k++) {
      const id = this.ids[k]!;
      if (!this.net.remotes.sample(id, tick, this.heightAt, s)) {
        missing++;
        continue;
      }
      // Segment breaks glide instead of snapping (RemoteBlend); AVATR gets the m/s velocity for its walk blend.
      const d = this.blend.apply(k, s.x, s.y, s.z, s.vx, s.vy, s.vz, dtS);
      this.lastX[k] = d.x;
      this.lastZ[k] = d.z;
      this.layer.set(id, d.x, d.y, d.z, -Math.sin(s.heading), -Math.cos(s.heading), s.vx, s.vz, s.mode);
    }
    this.stats.missing = missing;
  }

  private grow(): void {
    const cap = this.ids.length * 2;
    const ids = new Float64Array(cap);
    ids.set(this.ids);
    this.ids = ids;
    const x = new Float64Array(cap);
    x.set(this.lastX);
    this.lastX = x;
    const z = new Float64Array(cap);
    z.set(this.lastZ);
    this.lastZ = z;
  }
}
