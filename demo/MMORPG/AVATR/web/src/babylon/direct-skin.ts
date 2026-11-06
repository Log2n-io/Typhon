/**
 * Skinning matrices written straight from the pose core (README §6, near-path cost fix 1).
 *
 * Babylon's glTF path: every frame the pose core writes 23 joint TransformNodes, Babylon recomputes their world matrices,
 * and `Skeleton.prepare()` copies each node's TRS into its bone, recomposes the bone chain and multiplies by the inverse
 * bind matrices. Here the core's own FK result (`worldMatrices`) is multiplied by the IBMs into the skeleton's matrix
 * buffer and the bone texture is updated: no node writes, no node world matrices, no bone recomposition.
 *
 * Babylon internals used (prototype; pinned to 9.26.2): `Skeleton._transformMatrices`, `_transformMatrixTexture`,
 * `isUsingTextureForMatrices`, `Bone._index`, and `prepare` replaced by a no-op once the buffers exist. Babylon's matrix
 * is `IBM × final` in its row-vector convention; with the core's column-major column-vector arrays that is
 * `mul(world, IBM)` on the same arrays (row-major of M_rv = column-major of M_cv). Checked at construction against
 * Babylon's own result for the rest pose (`restCheckError`).
 */
import type { Skeleton } from '@babylonjs/core';
import { mul } from '../core/skeleton';
import type { JointSet } from '../core/pose';

interface SkeletonInternals {
  _transformMatrices: Float32Array | null;
  _transformMatrixTexture: { update(data: Float32Array): void } | null;
  readonly isUsingTextureForMatrices: boolean;
  prepare(dontCheckFrameId?: boolean): void;
}

interface BoneInternals {
  _index: number | null;
}

export class DirectSkin {
  /** Max abs difference with Babylon's own matrices for the rest pose, at construction. */
  readonly restCheckError: number;
  private readonly targets: { readonly skel: SkeletonInternals; readonly joint: Int16Array; readonly slot: Int16Array; readonly ibm: Float32Array }[] = [];

  /**
   * @param skeletons The instance's skeletons (KayKit: one).
   * @param joints The core's joint set (bones are matched by NAME).
   * @param restWorld The core FK of the rest pose, to self-check against Babylon.
   */
  constructor(skeletons: readonly Skeleton[], joints: JointSet, restWorld: Float32Array) {
    let err = 0;
    for (const s of skeletons) {
      const skel = s as unknown as SkeletonInternals;
      skel.prepare(true); // Babylon builds its buffers (and the bone texture) from the nodes, at rest
      const reference = skel._transformMatrices ? Float32Array.from(skel._transformMatrices) : null;
      const n = s.bones.length;
      const joint = new Int16Array(n);
      const slot = new Int16Array(n);
      const ibm = new Float32Array(n * 16);
      s.bones.forEach((b, i) => {
        const j = joints.index.get(b.name);
        joint[i] = j ?? -1;
        const idx = (b as unknown as BoneInternals)._index;
        slot[i] = idx === -1 ? -1 : (idx ?? i);
        b.getAbsoluteInverseBindMatrix().copyToArray(ibm, i * 16);
      });
      const t = { skel, joint, slot, ibm };
      this.targets.push(t);
      skel.prepare = () => {}; // from now on the core is the only writer of the skin matrices (README §4.1)
      this.write(t, restWorld);
      if (reference && skel._transformMatrices) {
        for (let k = 0; k < reference.length; k++) {
          err = Math.max(err, Math.abs((reference[k] ?? 0) - (skel._transformMatrices[k] ?? 0)));
        }
      }
    }
    this.restCheckError = err;
  }

  /** Writes the skin matrices for a pose whose core FK is `world` (16 floats per joint). */
  update(world: Float32Array): void {
    for (const t of this.targets) {
      this.write(t, world);
    }
  }

  private write(t: DirectSkin['targets'][number], world: Float32Array): void {
    const out = t.skel._transformMatrices;
    if (!out) {
      return;
    }
    for (let i = 0; i < t.joint.length; i++) {
      const j = t.joint[i] ?? -1;
      const s = t.slot[i] ?? -1;
      if (j < 0 || s < 0) {
        continue;
      }
      mul(world, j * 16, t.ibm, i * 16, out, s * 16);
    }
    if (t.skel.isUsingTextureForMatrices) {
      t.skel._transformMatrixTexture?.update(out);
    }
  }
}
