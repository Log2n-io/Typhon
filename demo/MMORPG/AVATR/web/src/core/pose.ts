/**
 * A skeleton's local pose as structure-of-arrays: translation (3), rotation quaternion `[x, y, z, w]` (4) and scale (3)
 * per joint, in the joint's parent frame (glTF frame, right-handed, metres). Pure: no Babylon.
 *
 * Joints are addressed by index into a {@link JointSet}; indices are local to that set. Clips bind to a set by joint
 * NAME (ASSET_FORMAT §5.2: joint order differs between files).
 */
export interface JointSet {
  readonly names: readonly string[];
  readonly index: ReadonlyMap<string, number>;
}

export function jointSet(names: readonly string[]): JointSet {
  const index = new Map<string, number>();
  names.forEach((n, i) => {
    if (index.has(n)) {
      throw new Error(`duplicate joint name '${n}'`);
    }
    index.set(n, i);
  });
  return { names, index };
}

export class Pose {
  readonly t: Float32Array;
  readonly r: Float32Array;
  readonly s: Float32Array;

  constructor(readonly count: number) {
    this.t = new Float32Array(count * 3);
    this.r = new Float32Array(count * 4);
    this.s = new Float32Array(count * 3);
    for (let i = 0; i < count; i++) {
      this.r[i * 4 + 3] = 1;
      this.s[i * 3] = 1;
      this.s[i * 3 + 1] = 1;
      this.s[i * 3 + 2] = 1;
    }
  }

  copyFrom(other: Pose): void {
    if (other.count !== this.count) {
      throw new Error(`pose size ${String(other.count)} != ${String(this.count)}`);
    }
    this.t.set(other.t);
    this.r.set(other.r);
    this.s.set(other.s);
  }
}
