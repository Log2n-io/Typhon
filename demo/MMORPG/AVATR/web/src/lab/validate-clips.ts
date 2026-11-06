/**
 * M1 clip validation (README §10): every character × every clip of its rig, sampled at 30 Hz.
 *
 * Per sample, from the pure core: finite matrices, no degenerate joint, bone lengths = rest ± 1 %, head–chest distance
 * vs the character's rest (the head pop). Every `skinnedEvery`-th sample, through Babylon: the skinned vertices' AABB vs
 * the bind AABB (catches exploded vertices the joint checks cannot see). Also: core FK vs Babylon's world matrices at
 * rest (the core's frame assumption), facing (+Z), and the §4.5 translation audit per animset.
 */
import { type AbstractMesh, TransformNode } from '@babylonjs/core';
import type { Scene } from '@babylonjs/core';
import { Path, bindClip, sampleClip, type BoundClip } from '../core/clip';
import { Pose } from '../core/pose';
import { retargetClip, translationAudit } from '../core/retarget';
import { jointDistance, worldMatrices, type Topology } from '../core/skeleton';
import { facingCheck, validatePose, type PoseIssue } from '../core/validate';
import { loadCharacter, writePose, type CharacterInstance } from '../babylon/character';
import type { AssetLibrary, RigName } from '../babylon/library';

export interface ValidateOptions {
  readonly retarget: boolean;
  readonly hz?: number;
  readonly skinnedEvery?: number;
  readonly characters?: readonly string[];
}

interface ClipResult {
  clip: string;
  samples: number;
  issues: number;
  firstIssues: string[];
  headChestErrMm: number;
  aabbRatio: number;
  missingJoints: string[];
  /** The clip animates scale (spawn / transform): degenerate joints and bounds growth are expected, reported only. */
  scaleAnimated: boolean;
  /** The clip animates `head` translation itself: the head–chest metric is not a pop measure there. */
  headAnimated: boolean;
}

export interface CharacterResult {
  id: string;
  rig: RigName;
  clips: number;
  samples: number;
  failedClips: number;
  issueCounts: Record<string, number>;
  headChestMaxErrMm: number;
  aabbMaxRatio: number;
  scaleAnimatedClips: string[];
  fkVsBabylonMm: number;
  facing: { leftAtPlusX: boolean; toesForward: boolean };
  worst: ClipResult[];
  error?: string;
}

/** Joints whose bone length / determinant may legitimately change under this clip (see validatePose). */
function exemptions(topo: Topology, bound: BoundClip): { length: Set<number>; degenerate: Set<number>; scaled: boolean } {
  const length = new Set<number>();
  const scaledRoots = new Set<number>();
  for (const ch of bound.channels) {
    if (ch.path === Path.Translation) {
      length.add(ch.joint);
    } else if (ch.path === Path.Scale) {
      scaledRoots.add(ch.joint);
    }
  }
  const degenerate = new Set<number>();
  for (const j of topo.order) {
    const p = topo.parents[j] ?? -1;
    if (scaledRoots.has(j) || (p >= 0 && degenerate.has(p))) {
      degenerate.add(j);
      length.add(j);
    }
  }
  return { length, degenerate, scaled: scaledRoots.size > 0 };
}

function aabbExtent(meshes: readonly AbstractMesh[]): number {
  let min = [Infinity, Infinity, Infinity];
  let max = [-Infinity, -Infinity, -Infinity];
  for (const m of meshes) {
    const b = m.getBoundingInfo().boundingBox;
    min = [Math.min(min[0] ?? 0, b.minimumWorld.x), Math.min(min[1] ?? 0, b.minimumWorld.y), Math.min(min[2] ?? 0, b.minimumWorld.z)];
    max = [Math.max(max[0] ?? 0, b.maximumWorld.x), Math.max(max[1] ?? 0, b.maximumWorld.y), Math.max(max[2] ?? 0, b.maximumWorld.z)];
  }
  return Math.hypot((max[0] ?? 0) - (min[0] ?? 0), (max[1] ?? 0) - (min[1] ?? 0), (max[2] ?? 0) - (min[2] ?? 0));
}

function skinnedExtent(inst: CharacterInstance): number {
  inst.root.computeWorldMatrix(true);
  for (const n of inst.nodes) {
    n.computeWorldMatrix(true);
  }
  for (const s of inst.skeletons) {
    s.prepare(true);
  }
  for (const m of inst.meshes) {
    m.computeWorldMatrix(true);
    m.refreshBoundingInfo({ applySkeleton: true });
  }
  return aabbExtent(inst.meshes);
}

/** Max distance (mm) between core FK joint positions and Babylon's, both relative to the hips' parent frame at rest. */
function fkVsBabylon(inst: CharacterInstance, coreRest: Float32Array): number {
  inst.root.computeWorldMatrix(true);
  const hips = inst.joints.index.get('hips') ?? 0;
  const base = inst.nodes[inst.topology.parents[hips] ?? -1] ?? inst.nodes[hips]?.parent;
  const baseInv = base instanceof TransformNode ? base.computeWorldMatrix(true).clone().invert() : null;
  let worst = 0;
  inst.nodes.forEach((n, j) => {
    const w = n.computeWorldMatrix(true).multiply(baseInv ?? n.computeWorldMatrix(true).clone().invert());
    const t = w.getTranslation();
    const d = Math.hypot(t.x - (coreRest[j * 16 + 12] ?? 0), t.y - (coreRest[j * 16 + 13] ?? 0), t.z - (coreRest[j * 16 + 14] ?? 0));
    worst = Math.max(worst, d);
  });
  return worst * 1000;
}

export async function validateClips(scene: Scene, lib: AssetLibrary, options: ValidateOptions): Promise<{
  characters: CharacterResult[];
  audit: Record<string, { varying: { clip: string; joint: string; metres: number }[]; offRestJoints: Record<string, number> }>;
}> {
  const hz = options.hz ?? 30;
  const skinnedEvery = options.skinnedEvery ?? 6;
  const ids = options.characters ?? lib.allCharacters; // the M1 evidence covered every published character
  const results: CharacterResult[] = [];

  for (const id of ids) {
    let inst: CharacterInstance | null = null;
    try {
      inst = await loadCharacter(scene, lib, id, { shadows: null, merge: false });
      const n = inst.joints.names.length;
      const restWorld = new Float32Array(n * 16);
      worldMatrices(inst.topology, inst.rest, restWorld);
      const head = inst.joints.index.get('head') ?? -1;
      const chest = inst.joints.index.get('chest') ?? -1;
      const restHeadChest = head >= 0 && chest >= 0 ? jointDistance(restWorld, head, chest) : 0;
      writePose(inst.rest, inst.nodes);
      const bindExtent = skinnedExtent(inst);
      const posed = new Float32Array(n * 16);
      const pose = new Pose(n);
      const r: CharacterResult = {
        id,
        rig: inst.rig,
        clips: 0,
        samples: 0,
        failedClips: 0,
        issueCounts: {},
        headChestMaxErrMm: 0,
        aabbMaxRatio: 0,
        scaleAnimatedClips: [],
        fkVsBabylonMm: fkVsBabylon(inst, restWorld),
        facing: facingCheck(inst.topology, restWorld),
        worst: [],
      };
      const perClip: ClipResult[] = [];
      for (const name of lib.clips.get(inst.rig)?.keys() ?? []) {
        const { clip, rest } = await lib.clip(scene, inst.rig, name);
        const played = options.retarget ? retargetClip(clip, rest, inst.restMap) : clip;
        const bound = bindClip(played, inst.joints);
        const count = clip.duration > 0 ? Math.max(1, Math.floor(clip.duration * hz) + 1) : 1;
        const ex = exemptions(inst.topology, bound);
        // Head translation that VARIES in time (a nod, a bob): there head–chest is not a pop measure. A constant head key (the
        // Large clips' rest) is exactly the pop, so it stays measured, retargeted or not.
        const headAnimated = bound.channels.some((ch) => {
          if (ch.joint !== head || ch.path !== Path.Translation) {
            return false;
          }
          for (let k = 3; k < ch.values.length; k++) {
            if (Math.abs((ch.values[k] ?? 0) - (ch.values[k % 3] ?? 0)) > 1e-4) {
              return true;
            }
          }
          return false;
        });
        const c: ClipResult = {
          clip: name,
          samples: count,
          issues: 0,
          firstIssues: [],
          headChestErrMm: 0,
          aabbRatio: 0,
          missingJoints: [...bound.missing],
          scaleAnimated: ex.scaled,
          headAnimated,
        };
        for (let k = 0; k < count; k++) {
          const t = Math.min(clip.duration, k / hz);
          pose.copyFrom(inst.rest);
          sampleClip(bound, t, pose);
          worldMatrices(inst.topology, pose, posed);
          const issues: PoseIssue[] = validatePose(inst.topology, restWorld, posed, { skipBoneLength: ex.length, skipDegenerate: ex.degenerate });
          for (const i of issues) {
            r.issueCounts[i.kind] = (r.issueCounts[i.kind] ?? 0) + 1;
            if (c.firstIssues.length < 3) {
              c.firstIssues.push(`${i.kind}:${i.joint}@${t.toFixed(2)}s=${i.value.toPrecision(3)}`);
            }
          }
          c.issues += issues.length;
          if (restHeadChest > 0 && !headAnimated && !ex.degenerate.has(head)) {
            c.headChestErrMm = Math.max(c.headChestErrMm, Math.abs(jointDistance(posed, head, chest) - restHeadChest) * 1000);
          }
          if (k % skinnedEvery === 0) {
            writePose(pose, inst.nodes);
            c.aabbRatio = Math.max(c.aabbRatio, bindExtent > 0 ? skinnedExtent(inst) / bindExtent : 0);
          }
        }
        r.clips++;
        r.samples += count;
        r.headChestMaxErrMm = Math.max(r.headChestMaxErrMm, c.headChestErrMm);
        if (ex.scaled) {
          r.scaleAnimatedClips.push(name);
        } else {
          r.aabbMaxRatio = Math.max(r.aabbMaxRatio, c.aabbRatio);
        }
        if (c.issues > 0 || (!ex.scaled && c.aabbRatio > 2)) {
          r.failedClips++;
        }
        perClip.push(c);
      }
      r.worst = perClip
        .filter((c) => c.issues > 0 || c.aabbRatio > 2 || c.headChestErrMm > 1)
        .sort((a, b) => b.issues - a.issues || b.headChestErrMm - a.headChestErrMm)
        .slice(0, 5);
      results.push(r);
    } catch (e) {
      results.push({
        id,
        rig: 'medium',
        clips: 0,
        samples: 0,
        failedClips: 0,
        issueCounts: {},
        headChestMaxErrMm: 0,
        aabbMaxRatio: 0,
        scaleAnimatedClips: [],
        fkVsBabylonMm: Number.NaN,
        facing: { leftAtPlusX: false, toesForward: false },
        worst: [],
        error: String(e instanceof Error ? e.message : e),
      });
    } finally {
      inst?.dispose();
    }
    await new Promise((res) => setTimeout(res, 0)); // let the page breathe between characters
  }

  // §4.5 precondition: which non-root joints carry a time-varying translation, and how far clips sit off the animset rest.
  const audit: Record<string, { varying: { clip: string; joint: string; metres: number }[]; offRestJoints: Record<string, number> }> = {};
  const animsets = new Set<string>();
  for (const rig of ['medium', 'large'] as const) {
    for (const ref of lib.clips.get(rig)?.values() ?? []) {
      animsets.add(ref.animset);
    }
  }
  for (const id of animsets) {
    const a = await lib.animset(scene, id);
    const findings = translationAudit([...a.clips.values()], a.rest);
    const offRestJoints: Record<string, number> = {};
    for (const f of findings) {
      offRestJoints[f.joint] = Math.max(offRestJoints[f.joint] ?? 0, f.offRest);
    }
    audit[id] = {
      varying: findings.filter((f) => f.varies > 1e-4).map((f) => ({ clip: f.clip, joint: f.joint, metres: +f.varies.toFixed(4) })),
      offRestJoints,
    };
  }
  return { characters: results, audit };
}
