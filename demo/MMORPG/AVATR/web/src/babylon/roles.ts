/**
 * Role clips for the mixer, per rig (shared by the lab and the character layer): the first ROLE_CLIPS name the rig has;
 * Rig_Large falls back to the Medium clip through the translation-delta retarget (cross-rig, README §4.5).
 */
import type { Scene } from '@babylonjs/core';
import { bindClip, type Clip } from '../core/clip';
import { Mixer, ROLE_CLIPS, type ClipRef } from '../core/mixer';
import type { JointSet, Pose } from '../core/pose';
import { retargetClip, rigRatio, type RestMap } from '../core/retarget';
import type { Topology } from '../core/skeleton';
import { loadCharacter } from './character';
import type { AssetLibrary, RigName } from './library';

/** What the pose core needs from a character model: shared by skinned instances and instancing templates. */
export interface ActorModel {
  readonly id: string;
  readonly rig: RigName;
  readonly joints: JointSet;
  readonly topology: Topology;
  readonly rest: Pose;
  readonly restMap: RestMap;
  readonly height: number;
}

interface RoleSource {
  readonly clip: Clip;
  readonly rest: RestMap;
  readonly crossRig: boolean;
  readonly speed: number;
  readonly mannequin: RestMap | null;
  readonly displacement: readonly (readonly [number, number, number])[] | null;
  readonly cancel: number | undefined;
}

/** ASSET publishes clip speeds at mannequin size (scaled to a character by the hips ratio). */
const MANNEQUIN: Readonly<Record<RigName, string>> = { medium: 'kk.anim.mannequin_medium', large: 'kk.anim.mannequin_large' };
const LOCO_ROLES: ReadonlySet<string> = new Set(['walk', 'run', 'walk_back', 'strafe_l', 'strafe_r']);

export class RoleClips {
  private readonly roles = new Map<RigName, Map<string, RoleSource>>();
  private readonly mannequinRest = new Map<RigName, RestMap>();
  private readonly resolvers = new Map<string, Map<string, ClipRef | null>>();
  private loading: Promise<void> | null = null;
  /**
   * Roles no clip serves, as `rig:role` (after `preload`). Known gaps of the published set (e.g. `medium:emote.flex`: Flexing is
   * Large-only), so data, not a console warning: the request is refused at runtime (`Mixer.event` → false). The lab prints it.
   */
  readonly missing: string[] = [];

  constructor(private readonly lib: AssetLibrary) {}

  /** Loads every role clip of both rigs once (concurrent callers share the load). */
  preload(scene: Scene): Promise<void> {
    this.loading ??= this.load(scene);
    return this.loading;
  }

  private async load(scene: Scene): Promise<void> {
    const l = this.lib;
    for (const r of ['medium', 'large'] as const) {
      if (!this.mannequinRest.has(r) && l.catalogue.has(MANNEQUIN[r])) {
        const m = await loadCharacter(scene, l, MANNEQUIN[r], { shadows: null, merge: false });
        this.mannequinRest.set(r, m.restMap);
        m.dispose();
      }
    }
    for (const rig of ['medium', 'large'] as const) {
      const map = new Map<string, RoleSource>();
      for (const [role, names] of Object.entries(ROLE_CLIPS)) {
        let found = false;
        for (const r of rig === 'large' ? (['large', 'medium'] as const) : (['medium'] as const)) {
          const name = names.find((n) => l.clips.get(r)?.has(n));
          if (name) {
            const { clip, rest } = await l.clip(scene, r, name);
            const ref = l.clips.get(r)?.get(name);
            map.set(role, { clip, rest, crossRig: r !== rig, speed: ref?.naturalSpeed ?? 0, mannequin: this.mannequinRest.get(r) ?? null, displacement: ref?.displacement ?? null, cancel: ref?.cancel });
            found = true;
            break;
          }
        }
        if (!found) {
          this.missing.push(`${rig}:${role}`);
        }
      }
      this.roles.set(rig, map);
    }
  }

  /** The role → clip resolver of a model: retargeted to its rest, cached per model id. */
  resolver(model: ActorModel): (role: string) => ClipRef | null {
    let cache = this.resolvers.get(model.id);
    if (!cache) {
      cache = new Map();
      this.resolvers.set(model.id, cache);
    }
    const c = cache;
    return (role: string): ClipRef | null => {
      if (c.has(role)) {
        return c.get(role) ?? null;
      }
      const src = this.roles.get(model.rig)?.get(role);
      let ref: ClipRef | null = null;
      if (src) {
        const bound = bindClip(retargetClip(src.clip, src.rest, model.restMap), model.joints);
        // Cycle roles carry ASSET's published speed (revision 26, AVATR's clip analysis), measured on the source rig's
        // mannequin: scaled to this character by the hips ratio, like the clip's translations (README §4.5).
        const naturalSpeed = LOCO_ROLES.has(role) && src.speed > 0 && src.mannequin ? src.speed * rigRatio(src.mannequin, model.restMap) : 0;
        // moving one-shots: the published hips travel, scaled to this character like the speeds (flat [phase, dx, dz]…)
        let displacement: Float32Array | undefined;
        if (src.displacement && src.mannequin) {
          const k = rigRatio(src.mannequin, model.restMap);
          displacement = new Float32Array(src.displacement.length * 3);
          src.displacement.forEach(([ph, dx, dz], i) => {
            displacement?.set([ph, dx * k, dz * k], i * 3);
          });
        }
        ref = { bound, duration: src.clip.duration, naturalSpeed, ...(displacement ? { displacement } : {}), ...(src.cancel !== undefined ? { cancel: src.cancel } : {}) };
      }
      c.set(role, ref);
      return ref;
    };
  }

  /** A mixer for one character. Fallback speeds only for a rig whose cycle clip has no measurable gait. */
  mixer(model: ActorModel): Mixer {
    const k = model.height / 2.3;
    const m = new Mixer(model.joints, model.rest, this.resolver(model), { walkSpeed: 1.5 * k, runSpeed: 4.0 * k });
    m.topology = model.topology; // orientation warp
    return m;
  }
}
