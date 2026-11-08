// POI markers (M3): one thin-instanced pole mesh PER TYPE for the whole world (D21: draws stay flat, 4 draws whatever the
// POI count). Placeholders until M4 dresses towns, lairs and ruins with KayKit assets. Instances are world positions in
// float32 relative to the mesh at the origin: ≤ 0.5 mm error within ±8 km, plenty for markers.

import { Color3, type Mesh, MeshBuilder, type Scene, StandardMaterial } from '@babylonjs/core';
import type { WorldManifest } from '../bundle/manifest';
import { POI_COLORS } from '../editor/map2d';

type PoiType = keyof typeof POI_COLORS;

export class PoiMarkers {
  private readonly meshes = new Map<PoiType, Mesh>();
  private shown = true;

  /** Debug pillars on/off (key M, URL `markers=1`): off by default (mmo-main look notes, 2026-11-07). */
  get visible(): boolean {
    return this.shown;
  }

  set visible(on: boolean) {
    this.shown = on;
    for (const m of this.meshes.values()) m.isVisible = on;
  }

  constructor(scene: Scene) {
    for (const type of Object.keys(POI_COLORS) as PoiType[]) {
      const m = MeshBuilder.CreateBox(`poi_${type}`, { width: 1, height: 1, depth: 1 }, scene);
      const mat = new StandardMaterial(`poi_${type}`, scene);
      mat.diffuseColor = Color3.FromHexString(POI_COLORS[type]);
      mat.emissiveColor = mat.diffuseColor.scale(0.35);
      mat.specularColor = Color3.Black();
      m.material = mat;
      m.isPickable = false;
      this.meshes.set(type, m);
    }
  }

  setWorld(world: WorldManifest): void {
    for (const [type, mesh] of this.meshes) {
      const pois = world.pois.filter((q) => q.type === type);
      const buf = new Float32Array(Math.max(1, pois.length) * 16);
      const tall = type === 'town' ? 40 : 24;
      pois.forEach((q, k) => {
        // Scale (4, tall, 4) then translate; Babylon matrices are row-major arrays with the translation in 12..14.
        const o = k * 16;
        buf[o] = 4;
        buf[o + 5] = tall;
        buf[o + 10] = 4;
        buf[o + 12] = q.x;
        buf[o + 13] = q.pad_height + tall / 2;
        buf[o + 14] = q.z;
        buf[o + 15] = 1;
      });
      mesh.thinInstanceSetBuffer('matrix', buf, 16, true);
      mesh.thinInstanceCount = pois.length;
      // One bounding box covers every instance: without this the mesh keeps its template box at the origin and Babylon
      // culls (and fits shadows to) all markers by that box (AVATR pitfall, relayed by mmo-main).
      mesh.thinInstanceRefreshBoundingInfo(false);
      mesh.setEnabled(pois.length > 0);
    }
  }
}
