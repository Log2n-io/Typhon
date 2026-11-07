/**
 * THROWAWAY: Babylon meshes of the bench terrain (bench/throwaway-terrain.ts), built from the same data the mover clamps
 * to. TERRA owns real terrain; nothing outside `src/bench/` may import this.
 */
import { Color3, Mesh, MeshBuilder, StandardMaterial, VertexData, type Scene, type ShadowGenerator } from '@babylonjs/core';
import { featureHeight, featureLength, type Feature } from './throwaway-terrain';

export function buildTerrainMeshes(scene: Scene, layout: readonly Feature[], shadows: ShadowGenerator | null): Mesh[] {
  const mat = new StandardMaterial('bench:terrain', scene);
  mat.diffuseColor = new Color3(0.36, 0.34, 0.31);
  mat.specularColor = new Color3(0.05, 0.05, 0.05);
  mat.emissiveColor = new Color3(0.12, 0.115, 0.105); // faces away from the sun read as shape, not black
  const out: Mesh[] = [];
  const add = (m: Mesh): void => {
    m.material = mat;
    m.receiveShadows = true;
    shadows?.addShadowCaster(m, false);
    out.push(m);
  };
  for (const f of layout) {
    if (f.kind === 'bumps') {
      const n = 80;
      const g = MeshBuilder.CreateGround(`bench:bumps`, { width: f.size, height: f.size, subdivisions: n, updatable: true }, scene);
      g.position.set(f.x0 + f.size / 2, 0, f.z0 + f.size / 2);
      const pos = g.getVerticesData('position') as Float32Array;
      for (let i = 0; i < pos.length; i += 3) {
        pos[i + 1] = featureHeight(f, (pos[i] ?? 0) + g.position.x, (pos[i + 2] ?? 0) + g.position.z) ?? 0;
      }
      g.updateVerticesData('position', pos);
      const normals: number[] = [];
      VertexData.ComputeNormals(pos, g.getIndices() ?? [], normals);
      g.updateVerticesData('normal', new Float32Array(normals));
      add(g);
      continue;
    }
    const len = featureLength(f);
    const z0 = f.z0;
    const z1 = f.z0 + f.width;
    if (f.kind === 'ramp') {
      // wedge: slope from (x0, 0) up to (x0 + run, top), then the plateau box
      const run = f.top / Math.tan((f.angleDeg * Math.PI) / 180);
      const x0 = f.x0;
      const x1 = f.x0 + run;
      const t = f.top;
      // two side triangles, the slope quad and the bottom are enough (the back face hides in the plateau box)
      const p = [
        x0, 0, z0, x1, 0, z0, x1, t, z0, // side z0
        x0, 0, z1, x1, t, z1, x1, 0, z1, // side z1
        x0, 0, z0, x1, t, z0, x1, t, z1, x0, 0, z1, // slope
      ];
      const idx = [0, 2, 1, 3, 5, 4, 6, 9, 8, 6, 8, 7];
      const m = new Mesh(`bench:ramp${String(f.angleDeg)}`, scene);
      const vd = new VertexData();
      vd.positions = p;
      vd.indices = idx;
      const normals: number[] = [];
      VertexData.ComputeNormals(p, idx, normals);
      // the winding convention differs between handedness modes: orient the slope's normals UP whatever it computed
      // (vertices 6-9 are the slope's; their shared normal must have y > 0)
      if ((normals[6 * 3 + 1] ?? 0) < 0) {
        for (let i = 0; i < normals.length; i++) {
          normals[i] = -(normals[i] ?? 0);
        }
      }
      vd.normals = normals;
      vd.applyToMesh(m);
      m.sideOrientation = Mesh.DOUBLESIDE;
      add(m);
      const top = MeshBuilder.CreateBox(`bench:ramp${String(f.angleDeg)}:top`, { width: len - run, height: t, depth: f.width }, scene);
      top.position.set(x1 + (len - run) / 2, t / 2, (z0 + z1) / 2);
      add(top);
    } else {
      for (let i = 1; i <= f.steps; i++) {
        const h = i * f.rise;
        const w = i === f.steps ? f.tread + f.plateau : f.tread;
        const b = MeshBuilder.CreateBox(`bench:stairs${String(f.rise)}:${String(i)}`, { width: w, height: h, depth: f.width }, scene);
        b.position.set(f.x0 + (i - 1) * f.tread + w / 2, h / 2, (z0 + z1) / 2);
        add(b);
      }
    }
  }
  return out;
}
