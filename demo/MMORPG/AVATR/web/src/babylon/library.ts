/**
 * The lab's view of the ASSET catalogue: characters, their rigs, and which animset publishes which clip. Animsets are
 * extracted once and cached (shared by every character of the rig); character containers are loaded once per id and
 * instantiated as many times as needed.
 */
import type { AssetContainer, Scene } from '@babylonjs/core';
import { AssetCatalogue, type Descriptor } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';
import type { Clip } from '../core/clip';
import type { RestMap } from '../core/retarget';
import { extractAnimset, type Animset } from './tracks';

export type RigName = 'medium' | 'large';

export interface ClipRef {
  readonly name: string;
  readonly animset: string;
  readonly duration: number;
}

export class AssetLibrary {
  private readonly animsets = new Map<string, Promise<Animset>>();
  private readonly containers = new Map<string, Promise<AssetContainer>>();

  private constructor(
    readonly catalogue: AssetCatalogue,
    readonly characters: readonly string[],
    /** Per rig, every clip by name (first animset wins on duplicates, e.g. `T-Pose`). */
    readonly clips: ReadonlyMap<RigName, ReadonlyMap<string, ClipRef>>,
    private readonly animsetJoints: ReadonlyMap<string, readonly string[]>,
  ) {}

  static async open(baseUrl: string): Promise<AssetLibrary> {
    const catalogue = await AssetCatalogue.load(baseUrl);
    const characters = catalogue.query({ kind: 'character' }).map(([id]) => id);
    const clips = new Map<RigName, Map<string, ClipRef>>([
      ['medium', new Map()],
      ['large', new Map()],
    ]);
    const joints = new Map<string, readonly string[]>();
    const animsets = catalogue.query({ kind: 'animset' });
    const descriptors = await Promise.all(animsets.map(([id]) => catalogue.descriptor(id)));
    for (const d of descriptors) {
      const rig = d.rig?.name;
      if (rig !== 'medium' && rig !== 'large') {
        continue;
      }
      joints.set(d.id, d.rig?.joints ?? []);
      const byName = clips.get(rig);
      for (const c of d.clips ?? []) {
        if (byName && !byName.has(c.name)) {
          byName.set(c.name, { name: c.name, animset: d.id, duration: c.duration_s });
        }
      }
    }
    return new AssetLibrary(catalogue, characters, clips, joints);
  }

  descriptor(id: string): Promise<Descriptor> {
    return this.catalogue.descriptor(id);
  }

  /** The character's container, loaded once (instantiate it, never add it to the scene). */
  container(scene: Scene, id: string): Promise<AssetContainer> {
    let p = this.containers.get(id);
    if (!p) {
      p = loadAssetContainer(scene, this.catalogue, id);
      p.catch(() => this.containers.delete(id));
      this.containers.set(id, p);
    }
    return p;
  }

  /** Every clip of an animset + its rest pose, extracted once. The container (KayKit's mannequin mesh) is disposed. */
  animset(scene: Scene, id: string): Promise<Animset> {
    let p = this.animsets.get(id);
    if (!p) {
      p = loadAssetContainer(scene, this.catalogue, id).then((container) => {
        const a = extractAnimset(container, this.animsetJoints.get(id) ?? []);
        container.dispose();
        return a;
      });
      p.catch(() => this.animsets.delete(id));
      this.animsets.set(id, p);
    }
    return p;
  }

  async clip(scene: Scene, rig: RigName, name: string): Promise<{ clip: Clip; rest: RestMap }> {
    const ref = this.clips.get(rig)?.get(name);
    if (!ref) {
      throw new Error(`rig ${rig} has no clip '${name}'`);
    }
    const a = await this.animset(scene, ref.animset);
    const clip = a.clips.get(name);
    if (!clip) {
      throw new Error(`animset ${ref.animset} lists '${name}' but its GLB has no such animation`);
    }
    return { clip, rest: a.rest };
  }
}
