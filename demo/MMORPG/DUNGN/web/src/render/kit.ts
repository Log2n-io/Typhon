// Kit pieces (M3): GLBs through ASSET's reader (prototypes.md §1: no other path to an asset). Each asset becomes ONE
// template mesh (its meshes merged, transforms baked) that the renderer thin-instances. Templates share a material per
// look: atlas texture plus its KHR_texture_transform (D21: the Dungeon Pack is one atlas, so one material for all its
// pieces; the cave walls come from the forest atlas, and each colour variant is its base with a UV offset, ASSET_FORMAT
// revision 24, so each gets its own).

import { type BaseTexture, type Material, Matrix, Mesh, type Scene, Texture } from '@babylonjs/core';
import { AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';

export const ASSET_SERVER = 'http://127.0.0.1:5300/';
const OPEN_DOORS = new URLSearchParams(location.search).get('doors') !== 'closed';

export class KitLibrary {
  private readonly scene: Scene;
  private catalogue: AssetCatalogue | null = null;
  private version = -1;
  private readonly templates = new Map<string, Promise<Mesh | null>>();
  private readonly shared = new Map<string, Material>();

  constructor(scene: Scene) {
    this.scene = scene;
  }

  private switching: Promise<void> = Promise.resolve();

  /**
   * The catalogue version the bundle was generated against (manifest.catalogue_version): pinned, never "latest".
   * Calls are serialised: a version switch disposes the old templates and material before the new catalogue is set, so
   * overlapping loads with different versions can neither mix GLBs of two versions nor receive a template being disposed.
   */
  use(version: number): Promise<void> {
    const next = this.switching.then(async () => {
      if (this.catalogue && this.version === version) return;
      const old = [...this.templates.values()];
      this.templates.clear();
      this.catalogue = null;
      this.version = -1;
      for (const t of old) (await t.catch(() => null))?.dispose();
      for (const m of this.shared.values()) m.dispose(false, false); // the next version may bring other atlases
      this.shared.clear();
      this.catalogue = await AssetCatalogue.load(ASSET_SERVER, { version });
      this.version = version;
    });
    this.switching = next.catch(() => undefined); // a failed switch does not wedge the next one
    return next;
  }

  /** The asset's light (descriptor `light`: flame point in the asset frame, colour), or null; for flame sprites. */
  async light(id: string): Promise<{ pos: readonly number[]; color: readonly number[] } | null> {
    if (!this.catalogue) return null;
    const l = (await this.catalogue.descriptor(id)).light;
    return l ? { pos: l.pos, color: l.color } : null;
  }

  /** A disabled, merged template mesh for `id` (null if the asset has no geometry); one load per id. */
  template(id: string): Promise<Mesh | null> {
    let p = this.templates.get(id);
    if (!p) {
      p = this.load(id);
      this.templates.set(id, p);
      // A failed GLB is forgotten, so a later bundle retries it instead of failing forever.
      p.catch(() => {
        if (this.templates.get(id) === p) this.templates.delete(id);
      });
    }
    return p;
  }

  private async load(id: string): Promise<Mesh | null> {
    if (!this.catalogue) throw new Error('KitLibrary.use(version) first');
    const container = await loadAssetContainer(this.scene, this.catalogue, id);
    container.addAllToScene();
    const parts = container.meshes.filter((m): m is Mesh => m instanceof Mesh && m.getTotalVertices() > 0);
    if (parts.length === 0) {
      container.dispose();
      return null;
    }
    for (const m of parts) m.computeWorldMatrix(true);
    // A doorway's leaf is its own node (`wall_doorway_door`), closed in the GLB. DUNGN doors are passable: swing the leaf
    // open 90° about its hinge (the leaf's −x edge) before merging. `?doors=closed` keeps the GLB as authored.
    if (OPEN_DOORS) {
      for (const m of parts) {
        if (!m.name.endsWith('_door')) continue;
        const bb = m.getBoundingInfo().boundingBox;
        const hx = bb.minimumWorld.x;
        const hz = (bb.minimumWorld.z + bb.maximumWorld.z) / 2;
        const swing = Matrix.Translation(-hx, 0, -hz).multiply(Matrix.RotationY(Math.PI / 2)).multiply(Matrix.Translation(hx, 0, hz));
        m.freezeWorldMatrix(m.getWorldMatrix().multiply(swing)); // MergeMeshes reads the (frozen) world matrix
      }
    }
    // Merge with world transforms baked (the glTF root holds the asset frame), one material: the pack's shared one.
    const merged = Mesh.MergeMeshes(parts, true, true, undefined, false, false);
    for (const m of container.meshes) if (!m.isDisposed() && m !== merged) m.dispose();
    if (!merged) return null;
    const own = merged.material;
    if (own) {
      const key = lookKey(own);
      const shared = this.shared.get(key);
      if (!shared) {
        this.shared.set(key, own);
      } else if (own !== shared) {
        merged.material = shared;
        own.dispose(false, false); // keep the atlas texture: Babylon caches it per URL, the shared material uses it
      }
    }
    merged.name = `kit:${id}`;
    merged.isPickable = false;
    merged.setEnabled(false);
    return merged;
  }
}

/** A material's look: every texture's URL and UV transform (a colour variant differs from its base by the offset only). */
function lookKey(m: Material): string {
  const parts = m.getActiveTextures().map((t: BaseTexture) =>
    t instanceof Texture ? `${t.url}@${t.uOffset},${t.vOffset},${t.uScale},${t.vScale},${t.wAng}` : (t.name ?? ''));
  return `${m.getClassName()}|${parts.join('|')}`;
}
