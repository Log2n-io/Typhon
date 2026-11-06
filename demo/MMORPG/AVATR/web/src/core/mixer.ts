/**
 * The animation mixer (README §4.3): gameplay emits EVENTS; the mixer resolves each into a REQUEST from a data table and
 * plays it on a layer. Pure: no Babylon. One mixer per character; `update(dt)` returns the local pose.
 *
 * Layers, bottom-up: `base` (locomotion, or a full-body state: death…), `hold` (persistent upper pose), `action`
 * (attack, cast… one slot, cross-faded), `react` (additive clips + the procedural hit impulse, summed and capped),
 * then procedural post (look-at; IK later). Override layers compose as per-joint nlerp with weight × mask, so any
 * combination is a valid pose with no global renormalisation.
 */
import { clipTime, sampleClip, type BoundClip } from './clip';
import { AdditiveAccumulator, blendInto, fade, maskFrom, type Mask } from './blend';
import { Pose, type JointSet } from './pose';

export interface ClipRef {
  readonly bound: BoundClip;
  readonly duration: number;
}

/** Resolves a role (`walk`, `attack.1h`, `hit`…) to a clip bound for this character; null when the rig has none. */
export type ClipResolver = (role: string) => ClipRef | null;

export type LayerName = 'base' | 'hold' | 'action' | 'react';
export type MaskName = 'full' | 'upper' | 'lower' | 'torso' | 'head' | 'arm.l' | 'arm.r';

export interface RequestDef {
  readonly layer: LayerName;
  /** Candidate roles, first resolvable wins. */
  readonly roles: readonly string[];
  readonly mask: MaskName;
  /** Mask used instead when the character moves (attack still = full body, moving = upper). */
  readonly maskWhenMoving?: MaskName;
  readonly mode: 'override' | 'additive';
  readonly priority: number;
  readonly fadeIn: number;
  readonly fadeOut: number;
  /** `clip` ends with the clip; `loop` and `hold` run until stopped (`hold` freezes on the last frame: death). */
  readonly length: 'clip' | 'loop' | 'hold';
  /** On entry: `action` fades the action layer out, `all` fades every layer out (death). */
  readonly interrupts?: readonly ('action' | 'all')[];
  /** Additive stacking: `restart` keeps one instance whose envelope continues from its current weight. */
  readonly stack?: 'restart' | 'stack';
  /** Hit impulse strength (rad/s kick on the spine chain), when the request reacts to a direction. */
  readonly impulse?: number;
  /** While active, every event but those listed is ignored (death: only `revive`). */
  readonly locks?: readonly string[];
}

/** The event → request table (README §4.3 vocabulary). Data: gameplay never picks clips or weights. */
export const REQUESTS: Readonly<Record<string, RequestDef>> = {
  attack: { layer: 'action', roles: ['attack'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 2, fadeIn: 0.12, fadeOut: 0.2, length: 'clip' },
  cast: { layer: 'action', roles: ['cast.shoot'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.25, length: 'clip' },
  channel: { layer: 'action', roles: ['cast.channel'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.25, length: 'loop' },
  hit_light: { layer: 'react', roles: ['hit'], mask: 'upper', mode: 'additive', priority: 1, fadeIn: 0.05, fadeOut: 0.2, length: 'clip', stack: 'restart', impulse: 2.2 },
  hit_heavy: { layer: 'action', roles: ['hit.heavy', 'hit'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 3, fadeIn: 0.06, fadeOut: 0.2, length: 'clip', interrupts: ['action'], impulse: 4.5 },
  block: { layer: 'hold', roles: ['block'], mask: 'upper', mode: 'override', priority: 1, fadeIn: 0.15, fadeOut: 0.2, length: 'loop' },
  die: { layer: 'base', roles: ['death'], mask: 'full', mode: 'override', priority: 9, fadeIn: 0.1, fadeOut: 0.3, length: 'hold', interrupts: ['all'], locks: ['revive'] },
  emote: { layer: 'action', roles: ['emote'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 1, fadeIn: 0.2, fadeOut: 0.3, length: 'clip' },
};

/** Default role → clip names, per rig (first present wins). Large falls back to Medium clips via cross-rig retarget. */
export const ROLE_CLIPS: Readonly<Record<string, readonly string[]>> = {
  idle: ['Idle_A'],
  walk: ['Walking_A'],
  run: ['Running_A'],
  walk_back: ['Walking_Backwards'],
  attack: ['Melee_1H_Attack_Chop', 'Melee_1H_Slash'],
  'attack.2h': ['Melee_2H_Attack_Chop', 'Melee_2H_Attack'],
  'cast.shoot': ['Ranged_Magic_Shoot'],
  'cast.channel': ['Ranged_Magic_Spellcasting'],
  hit: ['Hit_A'],
  'hit.heavy': ['Hit_B', 'Hit_A'],
  block: ['Melee_Blocking'],
  death: ['Death_A'],
  emote: ['Waving', 'Flexing'],
};

const MASK_WEIGHTS: Readonly<Record<MaskName, Readonly<Record<string, number>>>> = {
  full: {},
  upper: {
    spine: 0.5,
    chest: 1,
    head: 1,
    'upperarm.l': 1, 'lowerarm.l': 1, 'wrist.l': 1, 'hand.l': 1, 'handslot.l': 1,
    'upperarm.r': 1, 'lowerarm.r': 1, 'wrist.r': 1, 'hand.r': 1, 'handslot.r': 1,
  },
  lower: { root: 1, hips: 1, 'upperleg.l': 1, 'lowerleg.l': 1, 'foot.l': 1, 'toes.l': 1, 'upperleg.r': 1, 'lowerleg.r': 1, 'foot.r': 1, 'toes.r': 1 },
  torso: { spine: 1, chest: 1 },
  head: { head: 1 },
  'arm.l': { 'upperarm.l': 1, 'lowerarm.l': 1, 'wrist.l': 1, 'hand.l': 1, 'handslot.l': 1 },
  'arm.r': { 'upperarm.r': 1, 'lowerarm.r': 1, 'wrist.r': 1, 'hand.r': 1, 'handslot.r': 1 },
};

interface Entry {
  readonly name: string;
  readonly def: RequestDef;
  readonly clip: ClipRef;
  readonly mask: Mask;
  time: number;
  start: number;
  weight0: number;
  outStart: number;
  outWeight: number;
  /** Fade-out duration actually used (an interrupt fades faster than the request's own fadeOut). */
  outDur: number;
}

export interface LocomotionTuning {
  /** Clip natural speeds (m/s) at which walk/run play at rate 1 (stopgap until clip analysis, README §4.7). */
  readonly walkSpeed: number;
  readonly runSpeed: number;
}

/** Hit impulse: a critically damped rotation spring per spine-chain joint. */
const IMPULSE_JOINTS: Readonly<Record<string, number>> = { hips: 0.3, spine: 0.6, chest: 0.8, head: 0.5 };
const IMPULSE_OMEGA = 2 * Math.PI * 2.2;

export class Mixer {
  /** Seconds since the mixer started (the envelopes' clock: time is a parameter, R9). */
  now = 0;
  readonly pose: Pose;
  /** Largest additive angle applied at the last update (capped), radians. */
  lastAdditiveAngle = 0;
  private readonly masks = new Map<MaskName, Mask>();
  private readonly layers: Record<LayerName, Entry[]> = { base: [], hold: [], action: [], react: [] };
  private readonly scratch: Pose;
  private readonly scratch2: Pose;
  private readonly refPoses = new Map<BoundClip, Pose>();
  private readonly acc: AdditiveAccumulator;
  private speed = 0;
  private locoPhase = 0;
  private idleTime = 0;
  private readonly loco: { idle: ClipRef | null; walk: ClipRef | null; run: ClipRef | null; back: ClipRef | null };
  private readonly impulseJoint: Int16Array;
  private readonly impulseGain: Float32Array;
  private readonly impulseX: Float32Array;
  private readonly impulseV: Float32Array;

  constructor(
    joints: JointSet,
    private readonly rest: Pose,
    private readonly resolve: ClipResolver,
    private readonly tuning: LocomotionTuning,
    private readonly capRad = (35 * Math.PI) / 180,
  ) {
    const n = joints.names.length;
    this.pose = new Pose(n);
    this.scratch = new Pose(n);
    this.scratch2 = new Pose(n);
    this.acc = new AdditiveAccumulator(n);
    for (const m of Object.keys(MASK_WEIGHTS) as MaskName[]) {
      this.masks.set(m, m === 'full' ? null : maskFrom(joints.names, MASK_WEIGHTS[m]));
    }
    this.loco = { idle: resolve('idle'), walk: resolve('walk'), run: resolve('run'), back: resolve('walk_back') };
    const imp = Object.entries(IMPULSE_JOINTS).filter(([j]) => joints.index.has(j));
    this.impulseJoint = Int16Array.from(imp.map(([j]) => joints.index.get(j) ?? 0));
    this.impulseGain = Float32Array.from(imp.map(([, g]) => g));
    this.impulseX = new Float32Array(imp.length * 3);
    this.impulseV = new Float32Array(imp.length * 3);
  }

  /** Continuous locomotion input: signed forward speed (m/s, negative = backwards). */
  setLocomotion(forwardSpeed: number): void {
    this.speed = forwardSpeed;
  }

  get moving(): boolean {
    return Math.abs(this.speed) > 0.2;
  }

  /** Requests currently held, per layer (for tests and the lab's timeline). */
  active(layer: LayerName): readonly string[] {
    return this.layers[layer].map((e) => e.name);
  }

  /**
   * Emits a gameplay event. `hit` takes `{ strength: 'light' | 'heavy', push: [x, z] }` (push = the direction the blow
   * pushes the body, character-local). Returns false when the event was ignored (locked, no clip for this rig).
   */
  event(name: string, params: { strength?: 'light' | 'heavy'; push?: readonly [number, number] } = {}): boolean {
    const key = name === 'hit' ? (params.strength === 'heavy' ? 'hit_heavy' : 'hit_light') : name;
    for (const layer of Object.values(this.layers)) {
      for (const e of layer) {
        if (e.def.locks && e.outStart < 0 && !e.def.locks.includes(name)) {
          return false;
        }
      }
    }
    if (name === 'revive') {
      for (const e of this.layers.base) {
        this.fadeOut(e, 0.3);
      }
      return true;
    }
    if (name === 'cast_end' || name === 'block_end') {
      const layer = name === 'cast_end' ? this.layers.action : this.layers.hold;
      for (const e of layer) {
        this.fadeOut(e, e.def.fadeOut);
      }
      return true;
    }
    const def = REQUESTS[key];
    if (!def) {
      return false;
    }
    let clip: ClipRef | null = null;
    for (const r of def.roles) {
      clip = this.resolve(r);
      if (clip) {
        break;
      }
    }
    if (def.impulse && params.push) {
      this.kick(params.push, def.impulse);
    }
    if (!clip) {
      return def.impulse !== undefined; // a hit with no clip still shows as an impulse
    }
    for (const i of def.interrupts ?? []) {
      const targets = i === 'all' ? Object.values(this.layers) : [this.layers.action];
      for (const layer of targets) {
        for (const e of layer) {
          this.fadeOut(e, 0.1);
        }
      }
    }
    const layer = this.layers[def.layer];
    const mask = this.masks.get(this.moving && def.maskWhenMoving ? def.maskWhenMoving : def.mask) ?? null;
    if (def.mode === 'additive' && def.stack === 'restart') {
      const same = layer.find((e) => e.name === key && e.outStart < 0);
      if (same) {
        same.weight0 = this.weightOf(same); // the envelope continues from where it is: no pop, no accumulation
        same.start = this.now;
        same.time = 0;
        return true;
      }
    }
    if (def.mode === 'override') {
      const current = layer.find((e) => e.outStart < 0);
      if (current && current.def.priority > def.priority) {
        return false; // a stronger request owns the slot
      }
      for (const e of layer) {
        this.fadeOut(e, def.fadeIn); // cross-fade: the outgoing one leaves while the new one enters
      }
    }
    layer.push({ name: key, def, clip, mask, time: 0, start: this.now, weight0: 0, outStart: -1, outWeight: 0, outDur: def.fadeOut });
    return true;
  }

  /** Advances by `dt` seconds and returns the pose (the same Pose object every call). */
  update(dt: number): Pose {
    this.now += dt;
    for (const layer of Object.values(this.layers)) {
      for (const e of layer) {
        e.time += dt;
        if (e.def.length === 'clip' && e.outStart < 0 && e.time >= e.clip.duration - e.def.fadeOut) {
          this.fadeOut(e, e.def.fadeOut);
        }
      }
    }
    this.prune();
    this.locomotion(dt);
    for (const layer of ['base', 'hold', 'action'] as const) {
      for (const e of this.layers[layer]) {
        const w = this.weightOf(e);
        if (w <= 0) {
          continue;
        }
        this.sample(e, this.scratch);
        blendInto(this.pose, this.pose, this.scratch, w, e.mask);
      }
    }
    this.acc.clear();
    for (const e of this.layers.react) {
      const w = this.weightOf(e);
      if (w <= 0) {
        continue;
      }
      this.sample(e, this.scratch);
      this.acc.addDelta(this.scratch, this.refPose(e.clip), w, e.mask);
    }
    this.impulse(dt);
    this.lastAdditiveAngle = this.acc.applyTo(this.pose, this.capRad);
    return this.pose;
  }

  private locomotion(dt: number): void {
    const { idle, walk, run, back } = this.loco;
    const s = this.speed;
    const a = Math.abs(s);
    this.idleTime += dt;
    // 1D blend by |speed|: idle (0) → walk (walkSpeed) → run (runSpeed); backwards uses walk_back.
    let wIdle = 0;
    let wWalk = 0;
    let wRun = 0;
    if (a <= this.tuning.walkSpeed) {
      wWalk = a / this.tuning.walkSpeed;
      wIdle = 1 - wWalk;
    } else {
      wRun = Math.min(1, (a - this.tuning.walkSpeed) / (this.tuning.runSpeed - this.tuning.walkSpeed));
      wWalk = 1 - wRun;
    }
    const walkClip = s < -0.05 && back ? back : walk;
    // Phase sync (README §4.2): walk and run share one normalised phase, advanced at the weighted cycle rate, so their
    // feet stay in step while the weights move.
    const rateW = walk ? Math.min(1.4, Math.max(0.7, a / this.tuning.walkSpeed)) / (walkClip?.duration || 1) : 0;
    const rateR = run ? Math.min(1.4, Math.max(0.7, a / this.tuning.runSpeed)) / (run.duration || 1) : 0;
    const moving = wWalk + wRun;
    if (moving > 0) {
      this.locoPhase = (this.locoPhase + (dt * (wWalk * rateW + wRun * rateR)) / moving) % 1;
    }
    this.pose.copyFrom(this.rest);
    if (idle) {
      sampleClip(idle.bound, clipTime(this.idleTime, idle.duration, true), this.pose);
    }
    if (walkClip && wWalk > 0) {
      this.scratch2.copyFrom(this.rest);
      sampleClip(walkClip.bound, this.locoPhase * walkClip.duration, this.scratch2);
      blendInto(this.pose, this.pose, this.scratch2, wIdle > 0 ? wWalk : 1, null);
    }
    if (run && wRun > 0) {
      this.scratch2.copyFrom(this.rest);
      sampleClip(run.bound, this.locoPhase * run.duration, this.scratch2);
      blendInto(this.pose, this.pose, this.scratch2, wRun, null);
    }
  }

  /** Normalised locomotion phase in [0, 1) (contact timing checks). */
  get phase(): number {
    return this.locoPhase;
  }

  private sample(e: Entry, out: Pose): void {
    out.copyFrom(this.rest);
    const t = e.def.length === 'loop' ? clipTime(e.time, e.clip.duration, true) : Math.min(e.time, e.clip.duration);
    sampleClip(e.clip.bound, t, out);
  }

  private refPose(c: ClipRef): Pose {
    let p = this.refPoses.get(c.bound);
    if (!p) {
      p = new Pose(this.rest.count);
      p.copyFrom(this.rest);
      sampleClip(c.bound, 0, p);
      this.refPoses.set(c.bound, p);
    }
    return p;
  }

  private weightOf(e: Entry): number {
    if (e.outStart >= 0) {
      return e.outWeight * (1 - fade(this.now, e.outStart, e.outDur || 0.1));
    }
    return e.weight0 + (1 - e.weight0) * fade(this.now, e.start, e.def.fadeIn);
  }

  private fadeOut(e: Entry, duration: number): void {
    if (e.outStart >= 0) {
      return;
    }
    e.outWeight = this.weightOf(e);
    e.outStart = this.now;
    e.outDur = duration;
  }

  private prune(): void {
    for (const layer of Object.values(this.layers)) {
      for (let i = layer.length - 1; i >= 0; i--) {
        const e = layer[i];
        if (e && e.outStart >= 0 && this.now - e.outStart >= (e.outDur || 0.1)) {
          layer.splice(i, 1);
        }
      }
    }
  }

  private kick(push: readonly [number, number], strength: number): void {
    const len = Math.hypot(push[0], push[1]) || 1;
    // Lean away from the blow: rotation axis = up × push (character-local, joints near upright).
    const ax = push[1] / len;
    const az = -push[0] / len;
    for (let i = 0; i < this.impulseJoint.length; i++) {
      const g = (this.impulseGain[i] ?? 0) * strength;
      this.impulseV[i * 3] = (this.impulseV[i * 3] ?? 0) + ax * g;
      this.impulseV[i * 3 + 2] = (this.impulseV[i * 3 + 2] ?? 0) + az * g;
    }
  }

  private impulse(dt: number): void {
    const w = IMPULSE_OMEGA;
    for (let i = 0; i < this.impulseJoint.length; i++) {
      for (let c = 0; c < 3; c++) {
        const k = i * 3 + c;
        const x = this.impulseX[k] ?? 0;
        const v = this.impulseV[k] ?? 0;
        // critically damped spring, semi-implicit Euler
        const nv = v + (-w * w * x - 2 * w * v) * dt;
        this.impulseV[k] = nv;
        this.impulseX[k] = x + nv * dt;
      }
      this.acc.addRotation(this.impulseJoint[i] ?? 0, this.impulseX[i * 3] ?? 0, this.impulseX[i * 3 + 1] ?? 0, this.impulseX[i * 3 + 2] ?? 0);
    }
  }
}
