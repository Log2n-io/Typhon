// Kit pieces (M3): GLBs through ASSET's reader (prototypes.md §1: no other path to an asset). Each asset becomes ONE
// template mesh (its meshes merged, transforms baked) that the renderer thin-instances; every template shares ONE
// material (D21: the whole Dungeon Pack uses one atlas, so one program and one texture for all pieces).

import { type Material, Mesh, type Scene } from '@babylonjs/core';
import { AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';

export const ASSET_SERVER = 'http://127.0.0.1:5300/';

export class KitLibrary {
  private readonly scene: Scene;
  private catalogue: AssetCatalogue | null = null;
  private version = -1;
  private readonly templates = new Map<string, Promise<Mesh | null>>();
  private shared: Material | null = null;

  constructor(scene: Scene) {
    this.scene = scene;
  }

  /** The catalogue version the bundle was generated against (manifest.catalogue_version): pinned, never "latest". */
  async use(version: number): Promise<void> {
    if (this.catalogue && this.version === version) return;
    this.catalogue = await AssetCatalogue.load(ASSET_SERVER, { version });
    this.version = version;
    for (const t of this.templates.values()) (await t)?.dispose();
    this.templates.clear();
  }

  /** A disabled, merged template mesh for `id` (null if the asset has no geometry); one load per id. */
  template(id: string): Promise<Mesh | null> {
    let p = this.templates.get(id);
    if (!p) {
      p = this.load(id);
      this.templates.set(id, p);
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
    // Merge with world transforms baked (the glTF root holds the asset frame), one material: the pack's shared one.
    const merged = Mesh.MergeMeshes(parts, true, true, undefined, false, false);
    for (const m of container.meshes) if (!m.isDisposed() && m !== merged) m.dispose();
    if (!merged) return null;
    const own = merged.material;
    if (!this.shared) {
      this.shared = own;
    } else if (own && own !== this.shared) {
      merged.material = this.shared;
      own.dispose(false, false); // keep the atlas texture: Babylon caches it per URL, the shared material uses it
    }
    merged.name = `kit:${id}`;
    merged.isPickable = false;
    merged.setEnabled(false);
    return merged;
  }
}
