// Dev check for the colour-variant collapse (ASSET revision 24): renders a variant from its OWN GLB (its material's
// texture transform), then its BASE mesh drawn through PropLayer's path (thin instance + per-instance UV offset + plugin),
// at the same place in an empty scene, and compares the two frames pixel by pixel. Loaded on demand via terra.dev().
// Run it in a fresh tab: a second Engine shares Babylon's global floating-origin overrides with the editor's.

import { Color4, Engine, FreeCamera, HemisphericLight, type Mesh, Scene, Vector3 } from '@babylonjs/core';
import type { AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';
import { applyVariantUv } from '../render/prop-layer';

async function ownMesh(scene: Scene, cat: AssetCatalogue, id: string): Promise<Mesh> {
  const c = await loadAssetContainer(scene, cat, id);
  c.addAllToScene();
  const lod0 = c.meshes.find((m) => m.getTotalVertices() > 0 && m.isVisible) as Mesh;
  return lod0;
}

/** Max and mean per-channel difference (0–255) between the variant drawn as itself and as base + offset. */
export async function variantCheck(cat: AssetCatalogue, variantId: string, size = 256, offset?: [number, number]): Promise<{ max: number; mean: number; pixels: number }> {
  const e = cat.get(variantId);
  if (!e.variant_of || !e.variant_uv_offset) throw new Error(`${variantId} is not a collapsed variant`);
  const canvas = document.createElement('canvas');
  canvas.width = size * 2;
  canvas.height = size;
  // Same large-world mode as the editor's engine: Babylon's floating-origin matrix overrides are global (prototype-level),
  // and a second engine without it resets them under the editor (TypeError in updateMatrix, seen 2026-11-06).
  const engine = new Engine(canvas, false, { preserveDrawingBuffer: true, useLargeWorldRendering: true });
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true;
  scene.clearColor = new Color4(0, 0, 0, 1);
  new HemisphericLight('h', new Vector3(0.3, 1, 0.2), scene);
  try {
    const own = await ownMesh(scene, cat, variantId);
    const base = await ownMesh(scene, cat, e.variant_of);
    own.computeWorldMatrix(true);
    const sphere = own.getBoundingInfo().boundingSphere;
    const r = Math.max(0.05, sphere.radiusWorld), c = sphere.centerWorld;
    // Base: one thin instance with the offset, exactly the layer's path.
    const off = offset ?? e.variant_uv_offset; // `offset` overrides it for the sensitivity check (a wrong offset must differ)
    applyVariantUv(base, off[0], off[1]);
    // Framed on the bounding sphere's CENTRE, with a near plane scaled to the prop (a 0.3 m bush at 3 r was near-clipped by
    // the default 1 m near plane: 0 pixels, which read as a pass).
    const cam = new FreeCamera('c', new Vector3(c.x, c.y + r * 0.6, c.z + r * 3), scene);
    cam.minZ = r * 0.01;
    cam.setTarget(c.clone());
    const shot = (show: Mesh, hide: Mesh) => {
      show.setEnabled(true);
      hide.setEnabled(false);
      scene.render();
      const gl = (engine as unknown as { _gl: WebGL2RenderingContext })._gl;
      const px = new Uint8Array(size * 2 * size * 4);
      gl.readPixels(0, 0, size * 2, size, gl.RGBA, gl.UNSIGNED_BYTE, px);
      return px;
    };
    await scene.whenReadyAsync();
    const a = shot(own, base);
    const b = shot(base, own);
    let max = 0, sum = 0, n = 0;
    for (let p = 0; p < a.length; p += 4) {
      if (a[p]! + a[p + 1]! + a[p + 2]! === 0 && b[p]! + b[p + 1]! + b[p + 2]! === 0) continue; // background
      for (let q = 0; q < 3; q++) {
        const d = Math.abs(a[p + q]! - b[p + q]!);
        max = Math.max(max, d);
        sum += d;
      }
      n++;
    }
    if (n < 100) throw new Error(`${variantId}: only ${n} pixels rendered, the comparison would prove nothing`);
    return { max, mean: sum / (n * 3), pixels: n };
  } finally {
    engine.dispose();
  }
}
