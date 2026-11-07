// D1 stamp tool (rnd-dynamic-terrain.md §2, §5.1): place / move / remove flatten stamps; the host re-bakes the dirty chunks
// (TERRA's overlay entry, ask A) and answers with the chunks whose revision changed; the streamer refetches exactly those under
// their new immutable names (chunkUrlFor + reload, ask B1). The client never applies a stamp itself (no twin, R4).

import { Color3, MeshBuilder, type LinesMesh, type Scene, Vector3 } from '@babylonjs/core';
import type { WorldManifest } from '@terra/api';
import type { ChunkStreamer } from '@terra/stream/streamer';

export interface Stamp {
  id: number;
  order: number;
  kind: number; // 0 flatten
  shape: number; // 0 circle, 1 rounded rect
  x: number;
  z: number;
  half_xm: number;
  half_zm: number;
  corner_m: number;
  dir_x: number;
  dir_z: number;
  target_y: number;
  falloff_m: number;
  surface_id: number;
}

export interface StampRules {
  max_delta_m: number;
  max_slope_deg: number;
  max_stamps: number;
  water: number; // 0 clamp, 1 forbidden
  water_margin_m: number;
  roads: number; // 0 roads win, 1 absorb
}

interface EditResult {
  accepted: boolean;
  rules: StampRules;
  reasons: string[];
  bake_ms: number;
  dirty: number;
  changed: [number, number, number][];
  max_water_level: number | null;
  stamps: Stamp[];
}

/** Revisioned chunk URL (§2.2): chunks/<cx>_<cz>@<rev>.bin, the base URL for revision 0. */
export function revisionedChunkUrl(bundleId: string, cx: number, cz: number, build: string, rev: number): string {
  return rev > 0
    ? `/api/bundles/${bundleId}/chunks/${cx}_${cz}@${rev}.bin?b=${build}`
    : `/api/bundles/${bundleId}/chunks/${cx}_${cz}.bin?b=${build}`;
}

export class StampTool {
  armed = false;
  radiusM = 24;
  falloffM = 24;
  /** Target height relative to the ground under the click. */
  liftM = 1;
  surfaceId = 0;
  rules: StampRules = { max_delta_m: 6, max_slope_deg: 35, max_stamps: 64, water: 0, water_margin_m: 0.5, roads: 0 };
  stamps: Stamp[] = [];
  /** Id of the stamp the next click moves (0 = the next click places a new one). */
  moving = 0;
  onChange: (status: string) => void = () => {};
  /** Called after an accepted edit changed chunks (the wear overlay re-drapes on the new heights). */
  onChunksChanged: () => void = () => {};

  private readonly revs = new Map<number, number>();
  private gizmos: LinesMesh[] = [];
  private gizmosShown = true;

  constructor(private readonly scene: Scene, private readonly streamer: ChunkStreamer, private readonly world: () => WorldManifest) {
    streamer.chunkUrlFor = (id, cx, cz, build) => revisionedChunkUrl(id, cx, cz, build, this.revs.get(cz * this.world().chunks_per_side + cx) ?? 0);
  }

  /** Drops the revision map: call BEFORE the streamer switches world, so no request goes out with another world's revisions. */
  reset(): void {
    this.revs.clear();
    this.stamps = [];
    this.drawGizmos();
  }

  /** Loads the bundle's stamps, rules and revision map (on start, after a world switch, after the host lost the bundle). */
  async load(): Promise<void> {
    const w = this.world();
    const r = await fetch(`/api/dyntr/stamps/${w.bundle_id}`);
    if (!r.ok) throw new Error(`stamps: HTTP ${r.status}`);
    const s = (await r.json()) as { stamps: Stamp[]; rules: StampRules; revisions: [number, number, number][] };
    if (this.world().bundle_id !== w.bundle_id) return; // the world switched while waiting: this answer is stale
    this.stamps = s.stamps;
    this.rules = s.rules;
    const before = new Map(this.revs);
    this.revs.clear();
    for (const [cx, cz, rev] of s.revisions) this.revs.set(cz * w.chunks_per_side + cx, rev);
    // Any chunk whose revision differs from what may already be loaded is reloaded.
    for (const key of new Set([...before.keys(), ...this.revs.keys()])) {
      if ((before.get(key) ?? 0) !== (this.revs.get(key) ?? 0)) this.streamer.reload(key % w.chunks_per_side, Math.floor(key / w.chunks_per_side));
    }
    this.drawGizmos();
  }

  /** A click at a ground point: places a new stamp, or moves the one selected with <see cref="moving"/>. */
  async click(x: number, z: number, groundY: number): Promise<void> {
    const old = this.stamps.find((s) => s.id === this.moving);
    const stamp: Stamp = old
      ? { ...old, x, z, target_y: groundY + this.liftM }
      : {
          id: 0, order: 0, kind: 0, shape: 0, x, z, half_xm: this.radiusM, half_zm: 0, corner_m: 0, dir_x: 1, dir_z: 0,
          target_y: groundY + this.liftM, falloff_m: this.falloffM, surface_id: this.surfaceId,
        };
    this.moving = 0;
    await this.edit(this.world().bundle_id, fetch(`/api/dyntr/stamps/${this.world().bundle_id}`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(stamp),
    }));
  }

  async remove(id: number): Promise<void> {
    await this.edit(this.world().bundle_id, fetch(`/api/dyntr/stamps/${this.world().bundle_id}/${id}`, { method: 'DELETE' }));
  }

  async setRules(rules: StampRules): Promise<void> {
    await this.edit(this.world().bundle_id, fetch(`/api/dyntr/stamps/${this.world().bundle_id}/rules`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(rules),
    }));
  }

  private async edit(bundleId: string, req: Promise<Response>): Promise<void> {
    const t0 = performance.now();
    let e: EditResult;
    try {
      const r = await req;
      if (!r.ok) {
        this.onChange(`edit failed: HTTP ${r.status} ${await r.text()}`);
        return;
      }
      e = (await r.json()) as EditResult;
    } catch (err) {
      this.onChange(`edit failed: ${String(err)}`);
      return;
    }
    const w = this.world();
    if (w.bundle_id !== bundleId) return; // answer for a world we left
    for (const [cx, cz, rev] of e.changed) {
      const key = cz * w.chunks_per_side + cx;
      if (rev === 0) this.revs.delete(key);
      else this.revs.set(key, rev);
      this.streamer.reload(cx, cz);
    }
    if (e.changed.length > 0) {
      // reload() is a no-op for a chunk whose first fetch is still in flight (it would arrive with its old bytes): ask again
      // once those fetches have landed, which refetches it under the new revision.
      const again = e.changed.map(([cx, cz]) => [cx, cz] as const);
      for (const delay of [1500, 4000]) {
        setTimeout(() => {
          if (this.world().bundle_id !== bundleId) return;
          for (const [cx, cz] of again) this.streamer.reload(cx, cz);
          this.onChunksChanged();
        }, delay);
      }
    }
    this.stamps = e.stamps;
    this.rules = e.rules;
    this.drawGizmos();
    const rt = performance.now() - t0;
    this.onChange(e.accepted
      ? `accepted · ${e.dirty} dirty, ${e.changed.length} changed chunks · bake ${e.bake_ms.toFixed(0)} ms · round trip ${rt.toFixed(0)} ms`
      : `REJECTED · ${e.reasons.join(' · ')}`);
  }

  /** Inner and outer outlines of every stamp, draped on the ground (re-drawn after each edit). */
  drawGizmos(): void {
    for (const g of this.gizmos) g.dispose();
    this.gizmos = [];
    for (const s of this.stamps) {
      for (const [r, color] of [[s.half_xm, new Color3(1, 0.85, 0.2)], [s.half_xm + s.falloff_m, new Color3(1, 0.5, 0.1)]] as const) {
        const pts: Vector3[] = [];
        for (let k = 0; k <= 64; k++) {
          const a = (k / 64) * Math.PI * 2;
          const x = s.x + Math.cos(a) * r, z = s.z + Math.sin(a) * r;
          const y = this.streamer.groundAt(x, z);
          pts.push(new Vector3(x, (Number.isNaN(y) ? s.target_y : y) + 0.3, z));
        }
        const line = MeshBuilder.CreateLines(`stamp${s.id}_${r}`, { points: pts }, this.scene);
        line.color = color;
        line.isPickable = false;
        line.setEnabled(this.gizmosShown);
        this.gizmos.push(line);
      }
    }
  }

  set gizmosVisible(v: boolean) {
    this.gizmosShown = v;
    for (const g of this.gizmos) g.setEnabled(v);
  }
}

/** Ground hit along a camera ray by marching the walk sampler (the terrain is a shader patch, not a pickable mesh). */
export function pickGround(groundAt: (x: number, z: number) => number, origin: Vector3, dir: Vector3, maxM = 3000): Vector3 | null {
  let prev = 0;
  for (let t = 0, step = 1; t < maxM; t += step, step = Math.min(8, step * 1.05)) {
    const x = origin.x + dir.x * t, y = origin.y + dir.y * t, z = origin.z + dir.z * t;
    const g = groundAt(x, z);
    if (!Number.isNaN(g) && y <= g) {
      // Refine between the previous and this sample.
      let lo = prev, hi = t;
      for (let k = 0; k < 20; k++) {
        const m = (lo + hi) / 2;
        const gm = groundAt(origin.x + dir.x * m, origin.z + dir.z * m);
        if (origin.y + dir.y * m <= gm) hi = m;
        else lo = m;
      }
      return new Vector3(origin.x + dir.x * hi, groundAt(origin.x + dir.x * hi, origin.z + dir.z * hi), origin.z + dir.z * hi);
    }
    prev = t;
  }
  return null;
}
