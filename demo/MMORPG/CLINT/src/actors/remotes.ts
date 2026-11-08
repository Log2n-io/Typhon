// Remote players and bots (design §4.1, §4.3): interest enter/leave → AVATR crowd add/remove; each frame every remote is
// evaluated at the render tick (server tick − interpolation delay) and handed to the layer. No per-frame allocation.

import type { CharacterLayer } from '@mmorpg/avatr';
import { SampleRing } from '../hud/hud';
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
  private readonly s: RemoteSample = { x: 0, y: 0, z: 0, vx: 0, vz: 0, heading: 0, mode: 0, mounted: false };
  private readonly live = new Set<number>();
  /** Last rendered position per remote, for the near/far split of corrections. */
  private readonly lastX = new Map<number, number>();
  private readonly lastZ = new Map<number, number>();
  private readonly sink = (id: number, jumpM: number): void => {
    const dx = (this.lastX.get(id) ?? Infinity) - this.heroX;
    const dz = (this.lastZ.get(id) ?? Infinity) - this.heroZ;
    (dx * dx + dz * dz < NEAR_M * NEAR_M ? this.stats.nearCm : this.stats.farCm).push(jumpM * 100);
  };
  /** Hero position, set by the app each frame. */
  heroX = 0;
  heroZ = 0;

  /**
   * @param delayTicks interpolation delay: 2 ticks + jitter margin (§4.3); fixed until the real client reports jitter
   */
  constructor(private net: NetClient, private readonly layer: CharacterLayer, private readonly heightAt: HeightAt, delayTicks = 2) {
    this.stats.delayTicks = delayTicks;
    net.onCorrection = this.sink;
  }

  /** Session lost: every remote leaves (the new session re-sends enters). Switches to the new client. */
  rebind(net: NetClient): void {
    for (const id of this.live) this.layer.remove(id);
    this.live.clear();
    this.lastX.clear();
    this.lastZ.clear();
    this.net = net;
    net.onCorrection = this.sink;
    this.stats.alive = 0;
  }

  /** Applies enter/leave since the last pump. Call after the hero loop has pumped the net this frame. */
  sync(): void {
    const r = this.net.remotes;
    for (const id of r.left) {
      if (this.live.delete(id)) {
        this.layer.remove(id);
        this.lastX.delete(id);
        this.lastZ.delete(id);
      }
    }
    for (const id of r.entered) {
      const info = r.info(id);
      if (!info || this.live.has(id)) continue;
      const look = this.layer.appearance(info.appearanceSeed);
      this.layer.add(id, look.model, look.colours);
      this.live.add(id);
    }
    this.net.ackChanges();
    this.stats.alive = this.live.size;
  }

  /** Per frame: evaluate every remote at the render tick and drive the layer. */
  frame(nowMs: number): void {
    const tick = this.net.serverTickAt(nowMs) - this.stats.delayTicks;
    const s = this.s;
    let missing = 0;
    for (const id of this.live) {
      if (!this.net.remotes.sample(id, tick, this.heightAt, s)) {
        missing++;
        continue;
      }
      this.lastX.set(id, s.x);
      this.lastZ.set(id, s.z);
      this.layer.set(id, s.x, s.y, s.z, -Math.sin(s.heading), -Math.cos(s.heading), s.vx, s.vz, s.mode);
    }
    this.stats.missing = missing;
  }
}
