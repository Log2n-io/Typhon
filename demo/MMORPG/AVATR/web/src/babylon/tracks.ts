/**
 * Extracts the clips of an `animset` container into core {@link Clip}s (keyed by joint name), plus the animset
 * skeleton's rest pose (what the clips were authored against; needed by the rotation-only retarget). The container's
 * animation groups are never played: the pose core is the only writer of joint nodes (README §4.1).
 */
import { type AssetContainer, Quaternion, TransformNode } from '@babylonjs/core';
import { Path, type Channel, type Clip } from '../core/clip';
import type { RestMap, RestTrs } from '../core/retarget';

const PATHS: Readonly<Record<string, Path>> = {
  position: Path.Translation,
  rotationQuaternion: Path.Rotation,
  scaling: Path.Scale,
};

interface Vec { x: number; y: number; z: number; w?: number }

export interface Animset {
  readonly clips: ReadonlyMap<string, Clip>;
  readonly rest: RestMap;
}

export function restOf(node: TransformNode): RestTrs {
  const q = node.rotationQuaternion ?? Quaternion.FromEulerVector(node.rotation);
  return {
    t: [node.position.x, node.position.y, node.position.z],
    r: [q.x, q.y, q.z, q.w],
    s: [node.scaling.x, node.scaling.y, node.scaling.z],
  };
}

export function extractAnimset(container: AssetContainer, joints: readonly string[]): Animset {
  const wanted = new Set(joints);
  const rest = new Map<string, RestTrs>();
  for (const n of container.transformNodes) {
    if (n instanceof TransformNode && wanted.has(n.name) && !rest.has(n.name)) {
      rest.set(n.name, restOf(n)); // read before anything plays: loaded with animationStartMode NONE
    }
  }
  const clips = new Map<string, Clip>();
  for (const group of container.animationGroups) {
    group.stop();
    const channels: Channel[] = [];
    let fps = 60;
    for (const ta of group.targetedAnimations) {
      const path = PATHS[ta.animation.targetProperty];
      const joint = (ta.target as { name?: string } | null)?.name;
      if (path === undefined || joint === undefined) {
        continue; // not a joint TRS channel (morphs, weights): ignored, KayKit has none
      }
      fps = ta.animation.framePerSecond;
      const keys = ta.animation.getKeys();
      const width = path === Path.Rotation ? 4 : 3;
      const times = new Float32Array(keys.length);
      const values = new Float32Array(keys.length * width);
      keys.forEach((k, i) => {
        times[i] = (k.frame - group.from) / fps;
        const v = k.value as Vec;
        values[i * width] = v.x;
        values[i * width + 1] = v.y;
        values[i * width + 2] = v.z;
        if (width === 4) {
          values[i * width + 3] = v.w ?? 1;
        }
      });
      channels.push({ joint, path, times, values });
    }
    clips.set(group.name, { name: group.name, duration: Math.max(0, (group.to - group.from) / fps), channels });
  }
  return { clips, rest };
}
