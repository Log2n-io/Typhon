/**
 * One character instance: its skeleton's joint nodes (the pose core writes them), its part meshes, its rest pose.
 * Containers are cached per id in the {@link AssetLibrary}; each instance is an instantiation (own nodes, own skeleton).
 */
import { type AbstractMesh, Mesh, type Scene, TransformNode, Quaternion, type ShadowGenerator, type Skeleton } from '@babylonjs/core';
import { applyFlagsShading, lodLevels } from '@mmorpg/asset/babylon';
import { Pose, jointSet, type JointSet } from '../core/pose';
import type { RestMap, RestTrs } from '../core/retarget';
import { topology, type Topology } from '../core/skeleton';
import type { AssetLibrary, RigName } from './library';
import { restOf } from './tracks';

export interface CharacterInstance {
  readonly id: string;
  readonly rig: RigName;
  readonly joints: JointSet;
  readonly topology: Topology;
  /** Joint nodes, by joint index. */
  readonly nodes: readonly TransformNode[];
  readonly rest: Pose;
  readonly restMap: RestMap;
  readonly meshes: readonly AbstractMesh[];
  readonly skeletons: readonly Skeleton[];
  readonly root: TransformNode;
  /** Render bounds height (bind pose), metres. */
  readonly height: number;
  dispose(): void;
}

export interface LoadOptions {
  /** Shadow generator the parts cast into; none = no shadow casting. */
  readonly shadows?: ShadowGenerator | null;
  /** Merge the parts into one skinned mesh (one draw call per material) — measured against separate parts. */
  readonly merge?: boolean;
  /** LOD level to keep (ASSET rev 11: 0 = authored parts, 1 / 2 = merged, one primitive). Others are disposed. */
  readonly lod?: number;
}

export async function loadCharacter(scene: Scene, lib: AssetLibrary, id: string, options: LoadOptions = {}): Promise<CharacterInstance> {
  const shadows = options.shadows ?? null;
  const desc = await lib.descriptor(id);
  const rig = desc.rig?.name;
  if (desc.kind !== 'character' || (rig !== 'medium' && rig !== 'large')) {
    throw new Error(`${id} is not a rigged character (kind ${desc.kind}, rig ${String(rig)})`);
  }
  const container = await lib.container(scene, id);
  const entries = container.instantiateModelsToScene((n) => n, false, { doNotInstantiate: true });
  // One writer (README §4.1): whatever the character GLB carries as animation never plays.
  for (const g of entries.animationGroups) {
    g.stop();
    g.dispose();
  }
  const root = entries.rootNodes[0];
  if (!(root instanceof TransformNode)) {
    throw new Error(`${id}: no root transform node`);
  }
  const joints = jointSet(desc.rig?.joints ?? []);
  const byName = new Map<string, TransformNode>();
  for (const n of root.getDescendants(false)) {
    if (n instanceof TransformNode && !byName.has(n.name)) {
      byName.set(n.name, n);
    }
  }
  const nodes = joints.names.map((name) => {
    const n = byName.get(name);
    if (!n) {
      throw new Error(`${id}: descriptor joint '${name}' has no node`);
    }
    n.rotationQuaternion ??= Quaternion.FromEulerVector(n.rotation);
    return n;
  });
  const topo = topology(joints, (name) => {
    const p = byName.get(name)?.parent;
    return p && joints.index.has(p.name) ? p.name : null;
  });
  const rest = new Pose(nodes.length);
  const restMap = new Map<string, RestTrs>();
  nodes.forEach((n, i) => {
    const trs = restOf(n);
    restMap.set(n.name, trs);
    rest.t.set(trs.t, i * 3);
    rest.r.set(trs.r, i * 4);
    rest.s.set(trs.s, i * 3);
  });
  let meshes: AbstractMesh[] = root.getChildMeshes(false).filter((m) => m.getTotalVertices() > 0);
  // Curated characters carry their LOD levels in the same GLB: keep the requested one, drop the rest (the reader resolves
  // skinned levels, which Babylon moves out of their lodN group).
  const levels = lodLevels(root, desc);
  if (levels.length > 0) {
    const keep = levels[Math.min(options.lod ?? 0, levels.length - 1)]?.meshes ?? [];
    for (const lv of levels) {
      for (const m of lv.meshes) {
        if (!keep.includes(m)) {
          m.dispose(false, false);
        }
      }
    }
    for (const m of keep) {
      m.isVisible = true;
    }
    meshes = keep.filter((m) => m.getTotalVertices() > 0);
  }
  if (options.merge && meshes.length > 1 && meshes.every((m) => m instanceof Mesh)) {
    meshes = mergeParts(meshes as Mesh[], root, id);
  }
  for (const m of meshes) {
    m.receiveShadows = true;
    shadows?.addShadowCaster(m, false);
  }
  // Merged lod1/lod2 carry per-vertex `_FLAGS` (G metallic, R emissive, A dithered opacity): ASSET's reference shading,
  // a no-op on meshes without the buffer (lod0).
  applyFlagsShading(meshes);
  const b = lib.catalogue.get(id).bounds;
  const height = b ? b[1][1] - b[0][1] : 2;
  return {
    id,
    rig,
    joints,
    topology: topo,
    nodes,
    rest,
    restMap,
    meshes,
    skeletons: entries.skeletons,
    root,
    height,
    dispose() {
      for (const m of meshes) {
        shadows?.removeShadowCaster(m, false);
      }
      for (const s of entries.skeletons) {
        s.dispose();
      }
      root.dispose(false, false); // materials/textures belong to the cached container
    },
  };
}

/**
 * Merges skinned parts into as few meshes as possible. Called before the instance is placed: the root is at the origin,
 * so MergeMeshes' baking of each part's world matrix bakes only the asset-local transform. Babylon refuses to merge
 * parts with different vertex attribute sets (some KayKit parts lack an attribute the others have), so parts are grouped
 * by attribute signature: one merged mesh per group (measured: most characters are one group).
 */
function mergeParts(parts: Mesh[], root: TransformNode, id: string): AbstractMesh[] {
  const groups = new Map<string, Mesh[]>();
  for (const m of parts) {
    const key = m.getVerticesDataKinds().slice().sort().join('|');
    let g = groups.get(key);
    if (!g) {
      g = [];
      groups.set(key, g);
    }
    g.push(m);
  }
  const out: AbstractMesh[] = [];
  let k = 0;
  for (const g of groups.values()) {
    if (g.length === 1) {
      out.push(...g);
      continue;
    }
    const parent = g[0]?.parent ?? root;
    const skeleton = g[0]?.skeleton ?? null;
    const materials = new Set(g.map((m) => m.material));
    const merged = Mesh.MergeMeshes(g, true, true, undefined, materials.size > 1, materials.size > 1);
    if (!merged) {
      out.push(...g);
      continue;
    }
    merged.parent = parent;
    merged.skeleton = skeleton;
    merged.name = `${id}.merged${String(k++)}`;
    out.push(merged);
  }
  return out;
}

/** Writes a local pose into the joint nodes. The only place joint nodes are written (README §4.1). */
export function writePose(pose: Pose, nodes: readonly TransformNode[]): void {
  const { t, r, s } = pose;
  for (let i = 0; i < nodes.length; i++) {
    const n = nodes[i];
    if (!n) {
      continue;
    }
    const i3 = i * 3;
    const i4 = i * 4;
    n.position.set(t[i3] ?? 0, t[i3 + 1] ?? 0, t[i3 + 2] ?? 0);
    n.rotationQuaternion?.set(r[i4] ?? 0, r[i4 + 1] ?? 0, r[i4 + 2] ?? 0, r[i4 + 3] ?? 1);
    n.scaling.set(s[i3] ?? 1, s[i3 + 1] ?? 1, s[i3 + 2] ?? 1);
  }
}

/** A prop attached to a character joint (weapon in a handslot). */
export interface Attachment {
  readonly id: string;
  readonly joint: string;
  readonly root: TransformNode;
  dispose(): void;
}

/**
 * Attaches a prop to a joint node with its published `weapon` grip (hand slot → prop; identity for props without a
 * weapon block) and its `hand_scale` (held props only: world placement keeps scale 1). Skinned path only (the joint
 * nodes must be written: not with direct skinning).
 */
export async function attachProp(
  scene: Scene,
  lib: AssetLibrary,
  inst: CharacterInstance,
  propId: string,
  joint: string,
  shadows?: ShadowGenerator | null,
): Promise<Attachment | null> {
  const w = (await lib.descriptor(propId)).weapon;
  return attachPropAt(scene, lib, inst, propId, joint, w?.grip.pos ?? [0, 0, 0], w?.grip.rot ?? [0, 0, 0, 1], heldScale(w, inst.rig), shadows);
}

/** Scale of a held or sheathed prop on a rig: `hand_scale` × `hand_scale_by_rig[rig]` (Medium props on Rig_Large: 2.41). */
export function heldScale(w: { readonly hand_scale?: number; readonly hand_scale_by_rig?: Readonly<Partial<Record<'medium' | 'large', number>>> } | undefined, rig: 'medium' | 'large'): number {
  return (w?.hand_scale ?? 1) * (w?.hand_scale_by_rig?.[rig] ?? 1);
}

/**
 * Attaches a prop to a joint node at an explicit local transform (a published socket, or a grip), uniform scale `scale`.
 * Skinned path only.
 */
export async function attachPropAt(
  scene: Scene,
  lib: AssetLibrary,
  inst: CharacterInstance,
  propId: string,
  joint: string,
  pos: readonly number[],
  rot: readonly number[],
  scale: number,
  shadows?: ShadowGenerator | null,
): Promise<Attachment | null> {
  const j = inst.joints.index.get(joint);
  const node = j === undefined ? undefined : inst.nodes[j];
  if (!node) {
    return null; // e.g. Mannequin_Medium has no handslots
  }
  const container = await lib.container(scene, propId);
  const entries = container.instantiateModelsToScene((n) => `${n}@${inst.id}`, false, { doNotInstantiate: true });
  const root = entries.rootNodes[0];
  if (!(root instanceof TransformNode)) {
    return null;
  }
  root.parent = node;
  const [px = 0, py = 0, pz = 0] = pos;
  const [rx = 0, ry = 0, rz = 0, rw = 1] = rot;
  root.position.set(px, py, pz);
  root.rotationQuaternion = new Quaternion(rx, ry, rz, rw);
  root.scaling.setAll(scale);
  const meshes = root.getChildMeshes(false);
  for (const m of meshes) {
    shadows?.addShadowCaster(m, false);
  }
  return {
    id: propId,
    joint,
    root,
    dispose() {
      for (const m of meshes) {
        shadows?.removeShadowCaster(m, false);
      }
      root.dispose(false, false);
    },
  };
}
