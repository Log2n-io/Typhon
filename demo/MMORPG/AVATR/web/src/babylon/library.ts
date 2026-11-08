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
import type { RegionCell } from './instanced';

export type RigName = 'medium' | 'large';

export interface ClipRef {
  readonly name: string;
  readonly animset: string;
  readonly duration: number;
  /** Published travel speed (ASSET `clips[]`, revision 26) at the rig's mannequin size, m/s; absent when unknown. */
  readonly naturalSpeed?: number;
  /** Moving one-shots (ASSET catalogue 48): [[phase, dx, dz]] of the hips from the first frame, x left, z forward, mannequin size. */
  readonly displacement?: readonly (readonly [number, number, number])[];
  /** ASSET catalogue 46: the combo window's start (clip event `cancel`, phase in [0, 1)). */
  readonly cancel?: number;
}

export class AssetLibrary {
  private readonly animsets = new Map<string, Promise<Animset>>();
  private readonly containers = new Map<string, Promise<AssetContainer>>();
  private readonly regionCells = new Map<string, Promise<readonly RegionCell[] | null>>();
  /** Labelling aid (`?regions=proposal`): cells for characters ASSET publishes no `regions` for yet. Published win. */
  regionProposals: Readonly<Record<string, { readonly cells: readonly RegionCell[] }>> | null = null;

  private constructor(
    readonly catalogue: AssetCatalogue,
    /** The curated characters (D19: `processed`, with LODs and regions): every crowd, series and lab default draws from these. */
    readonly characters: readonly string[],
    /** Every published character, curated or not (clip validation, galleries). */
    readonly allCharacters: readonly string[],
    /** Per rig, every clip by name (first animset wins on duplicates, e.g. `T-Pose`). */
    readonly clips: ReadonlyMap<RigName, ReadonlyMap<string, ClipRef>>,
    private readonly animsetJoints: ReadonlyMap<string, readonly string[]>,
  ) {}

  /** `version`: a pinned catalogue (before/after evidence on immutable published files); undefined = the current one. */
  static async open(baseUrl: string, version?: number): Promise<AssetLibrary> {
    return AssetLibrary.of(await AssetCatalogue.load(baseUrl, version === undefined ? {} : { version }));
  }

  /** Over a catalogue the host already loaded (CLINT's AssetStore, D26): every read goes through it, none of our own. */
  static async of(catalogue: AssetCatalogue): Promise<AssetLibrary> {
    const allCharacters = catalogue.query({ kind: 'character' }).map(([id]) => id);
    const curated = await Promise.all(allCharacters.map(async (id) => ((await catalogue.descriptor(id)).processed ? id : null)));
    const characters = curated.filter((id): id is string => id !== null);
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
          byName.set(c.name, {
            name: c.name,
            animset: d.id,
            duration: c.duration_s,
            ...(c.locomotion && c.natural_speed_mps !== undefined ? { naturalSpeed: c.natural_speed_mps } : {}),
            ...(c.displacement && c.displacement.length > 1 ? { displacement: c.displacement } : {}),
            ...(c.events?.some((e) => e.type === 'cancel') ? { cancel: c.events.find((e) => e.type === 'cancel')?.phase } : {}),
          });
        }
      }
    }
    return new AssetLibrary(catalogue, characters, allCharacters, clips, joints);
  }

  descriptor(id: string): Promise<Descriptor> {
    return this.catalogue.descriptor(id);
  }

  /**
   * The character's published region cells (ASSET `regions`, format revision 15+: each cell carries its `base_lum`, the
   * mean linear luminance the remap divides by). Cells without `base_lum` are left out (never guessed, rule 3); null when
   * the character publishes no regions.
   */
  regions(id: string): Promise<readonly RegionCell[] | null> {
    let p = this.regionCells.get(id);
    if (!p) {
      p = this.descriptor(id).then((d) => {
        const cells: RegionCell[] = [];
        for (const c of d.regions?.cells ?? []) {
          if (c.base_lum !== undefined) {
            cells.push({ rect: c.rect, region: c.region, base: Math.max(1e-3, c.base_lum) });
          }
        }
        return cells.length > 0 ? cells : (this.regionProposals?.[id]?.cells ?? null);
      });
      p.catch(() => this.regionCells.delete(id));
      this.regionCells.set(id, p);
    }
    return p;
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
