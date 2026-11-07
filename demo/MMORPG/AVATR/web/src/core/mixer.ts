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
import { AdditiveAccumulator, blendInto, critSpring, fade, maskFrom, type Mask } from './blend';
import { Pose, type JointSet } from './pose';
import { worldMatrices, type Topology } from './skeleton';
import { applyWorldRotation } from './aim';
import { newQ, qaxis, type V } from './qmath';

const WARP_UP: V = [0, 1, 0];
/** Layer evaluation order (base, hold, action, react). */
const ALL_LAYERS: readonly LayerName[] = ['base', 'hold', 'action', 'react'];

/** Smoothstep of x over [e0, e1]. */
function smoothBand(x: number, e0: number, e1: number): number {
  const t = Math.min(1, Math.max(0, (x - e0) / (e1 - e0)));
  return t * t * (3 - 2 * t);
}

/** Playback rate (cycles/s) of a cycle clip at speed `a`, clamped like the mixer always did. */
function cycleRate(c: ClipRef | null, a: number, fallback: number): number {
  return c ? Math.min(1.4, Math.max(0.7, a / (c.naturalSpeed || fallback))) / (c.duration || 1) : 0;
}

export interface ClipRef {
  readonly bound: BoundClip;
  readonly duration: number;
  /** Measured natural speed (m/s, clip analysis); absent or 0 = unknown, the tuning value is used. */
  readonly naturalSpeed?: number;
}

/** Resolves a role (`walk`, `attack.1h`, `hit`…) to a clip bound for this character; null when the rig has none. */
export type ClipResolver = (role: string) => ClipRef | null;

export type LayerName = 'base' | 'hold' | 'action' | 'react';
export type MaskName = 'full' | 'upper' | 'lower' | 'torso' | 'head' | 'arm.l' | 'arm.r' | 'react';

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
  hit_light: { layer: 'react', roles: ['hit'], mask: 'react', mode: 'additive', priority: 1, fadeIn: 0.08, fadeOut: 0.2, length: 'clip', stack: 'restart', impulse: 2.2 },
  hit_heavy: { layer: 'action', roles: ['hit.heavy', 'hit'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 3, fadeIn: 0.15, fadeOut: 0.2, length: 'clip', interrupts: ['action'], impulse: 4.5 },
  block: { layer: 'hold', roles: ['block'], mask: 'upper', mode: 'override', priority: 1, fadeIn: 0.15, fadeOut: 0.2, length: 'loop' },
  die: { layer: 'base', roles: ['death'], mask: 'full', mode: 'override', priority: 9, fadeIn: 0.1, fadeOut: 0.3, length: 'hold', interrupts: ['all'], locks: ['revive'] },
  emote: { layer: 'action', roles: ['emote'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 1, fadeIn: 0.2, fadeOut: 0.3, length: 'clip' },
};

/** Request-table keys reached through an event's parameters only (`hit` + strength, `cast` + kind). */
const INTERNAL_KEYS = new Set(['hit_light', 'hit_heavy', 'channel']);

/** Default role → clip names, per rig (first present wins). Large falls back to Medium clips via cross-rig retarget. */
export const ROLE_CLIPS: Readonly<Record<string, readonly string[]>> = {
  idle: ['Idle_A'],
  walk: ['Walking_A'],
  run: ['Running_A'],
  walk_back: ['Walking_Backwards'],
  strafe_l: ['Running_Strafe_Left'],
  strafe_r: ['Running_Strafe_Right'],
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

/** The hit-reaction mask (exported: the VAT additive hit slot bakes the same weights). */
export const REACT_MASK: Readonly<Record<string, number>> = { hips: 0.3, spine: 1, chest: 1, head: 1, 'upperarm.l': 0.5, 'upperarm.r': 0.5 };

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
  // Hit reactions: torso and head, shoulders at half weight, never the hands. An additive hit on the hands stacked its
  // wrist motion on the run cycle's fast hands (M2: walk + hits, 1.7x the clips' velocity on hand.r).
  react: REACT_MASK,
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
  /** Fallback natural speeds (m/s) for walk/run when a clip carries no measured `naturalSpeed`. */
  readonly walkSpeed: number;
  readonly runSpeed: number;
}

/** Fade-out of what an interrupt cancels (0.1 s measured too abrupt: attack → heavy hit pop ratio 1.93). */
const INTERRUPT_FADE = 0.2;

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
  /** Filtered speed (what the blend space uses) and the raw input it chases. */
  private speed = 0;
  private speedTarget = 0;
  private speedVel = 0;
  private lat = 0;
  /** Reused spring output (no tuple per step: allocation profile, M3). */
  private readonly springOut = new Float64Array(2);
  private latTarget = 0;
  private latVel = 0;
  private locoPhase = 0;
  private idleTime = 0;
  private readonly loco: {
    idle: ClipRef | null;
    walk: ClipRef | null;
    run: ClipRef | null;
    back: ClipRef | null;
    strafeL: ClipRef | null;
    strafeR: ClipRef | null;
  };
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
    this.loco = {
      idle: resolve('idle'),
      walk: resolve('walk'),
      run: resolve('run'),
      back: resolve('walk_back'),
      strafeL: resolve('strafe_l'),
      strafeR: resolve('strafe_r'),
    };
    const imp = Object.entries(IMPULSE_JOINTS).filter(([j]) => joints.index.has(j));
    this.impulseJoint = Int16Array.from(imp.map(([j]) => joints.index.get(j) ?? 0));
    this.impulseGain = Float32Array.from(imp.map(([, g]) => g));
    this.impulseX = new Float32Array(imp.length * 3);
    this.impulseV = new Float32Array(imp.length * 3);
  }

  /** Continuous locomotion input, character frame (m/s): forward (negative = backwards), lateral (+ = left / +X). */
  setLocomotion(forwardSpeed: number, lateralSpeed = 0): void {
    this.speedTarget = forwardSpeed;
    this.latTarget = lateralSpeed;
  }

  get moving(): boolean {
    return Math.sqrt(this.speedTarget * this.speedTarget + this.latTarget * this.latTarget) > 0.2;
  }

  /** Requests currently held, per layer (for tests and the lab's timeline). */
  active(layer: LayerName): readonly string[] {
    return this.layers[layer].map((e) => e.name);
  }

  /**
   * Emits a gameplay event (README §4.3 vocabulary). `hit` takes `{ strength: 'light' | 'heavy', push: [x, z] }` (push = the
   * direction the blow pushes the body, character-local); `cast` takes `{ kind }` (`channel` loops until `cast_end`).
   * Returns false when the event was ignored (locked, unknown, no clip for this rig).
   */
  event(name: string, params: { strength?: 'light' | 'heavy'; push?: readonly [number, number]; kind?: string } = {}): boolean {
    if (INTERNAL_KEYS.has(name)) {
      return false; // request-table keys are not events: the contract names only `hit` and `cast`
    }
    const key = name === 'hit' ? (params.strength === 'heavy' ? 'hit_heavy' : 'hit_light') : name === 'cast' && params.kind === 'channel' ? 'channel' : name;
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
          this.fadeOut(e, INTERRUPT_FADE);
        }
      }
    }
    const layer = this.layers[def.layer];
    const mask = this.masks.get(this.moving && def.maskWhenMoving ? def.maskWhenMoving : def.mask) ?? null;
    if (def.mode === 'additive' && def.stack === 'restart') {
      // Restart = cross-fade into a FRESH instance; the running one fades out. Resetting the running instance's clip time
      // made its delta jump back to frame 0: the M2 pop metric caught it (hit spam 4x the clips' own velocity). The summed
      // delta is capped, so spam cannot accumulate.
      for (const e of layer) {
        if (e.name === key) {
          this.fadeOut(e, def.fadeIn + 0.1);
        }
      }
      // Bound the instances (spam): evict the WEAKEST alive one, never one still carrying weight if avoidable (removing a
      // weighted instance is a pop). Four covers 10 hits/s with the fades above.
      const same = layer.filter((e) => e.name === key);
      while (same.length > 3) {
        same.sort((x, y) => this.weightOf(x) - this.weightOf(y));
        const weakest = same.shift();
        layer.splice(layer.indexOf(weakest as Entry), 1);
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
    // indexed loops over a constant layer list: Object.values() and for-of iterators allocated per update
    for (let li = 0; li < ALL_LAYERS.length; li++) {
      const layer = this.layers[ALL_LAYERS[li] as LayerName];
      for (let ei = 0; ei < layer.length; ei++) {
        const e = layer[ei] as Entry;
        e.time += dt;
        if (e.def.length === 'clip' && e.outStart < 0 && e.time >= e.clip.duration - e.def.fadeOut) {
          this.fadeOut(e, e.def.fadeOut);
        }
      }
    }
    this.prune();
    this.locomotion(dt);
    for (let li = 0; li < 3; li++) {
      const layer = this.layers[ALL_LAYERS[li] as LayerName]; // base, hold, action
      for (let ei = 0; ei < layer.length; ei++) {
        const e = layer[ei] as Entry;
        const w = this.weightOf(e);
        if (w <= 0) {
          continue;
        }
        this.sample(e, this.scratch);
        blendInto(this.pose, this.pose, this.scratch, w, e.mask);
      }
    }
    this.acc.clear();
    const react = this.layers.react;
    for (let ei = 0; ei < react.length; ei++) {
      const e = react[ei] as Entry;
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
    // Speed input filtered by a critically damped spring (~0.25 s settle): a step in the input (a mover that stops or
    // sprints at once, or a scenario loop) must not jump the blend weights in one frame (M2: walk/run step = 1.65x pop).
    const om = 2 * Math.PI * 1.6;
    const sp = critSpring(this.speed, this.speedVel, this.speedTarget, om, dt, this.springOut);
    this.speed = sp[0] as number;
    this.speedVel = sp[1] as number;
    const la = critSpring(this.lat, this.latVel, this.latTarget, om, dt, this.springOut);
    this.lat = la[0] as number;
    this.latVel = la[1] as number;
    const { idle, walk, run, back, strafeL, strafeR } = this.loco;
    const f = this.speed;
    const l = this.lat;
    const a = Math.sqrt(f * f + l * l);
    this.idleTime += dt;
    // Direction sectors (README §4.2), angle θ from forward (+ = left / +X): forward set |θ| <= 50 deg, strafe clips
    // around 90 deg, walk-backwards |θ| >= 130 deg, smoothstep bands of 20 deg between them. KayKit has run strafes only
    // and no run-back: walk-speed sideways movement is covered by the orientation warp (hips toward the velocity, up to
    // 60 deg, torso counter-rotated) on top of the forward / backward clips.
    const th = a > 0.05 ? Math.atan2(l, f) : 0;
    const ath = Math.abs(th);
    const deg = Math.PI / 180;
    const hasStrafe = (th >= 0 ? strafeL : strafeR) !== null;
    let wFwd = 1 - smoothBand(ath, 50 * deg, 70 * deg);
    let wBack = back ? smoothBand(ath, 110 * deg, 130 * deg) : 0;
    let wSide = hasStrafe ? Math.max(0, 1 - wFwd - wBack) : 0;
    if (!hasStrafe) {
      // no strafe clip on this rig: forward or backward set carries the whole circle, warp does the rest
      wFwd = ath <= 90 * deg ? 1 : 0;
      wBack = 1 - wFwd;
    }
    const sum = wFwd + wBack + wSide || 1;
    wFwd /= sum;
    wBack /= sum;
    wSide /= sum;
    // 1D blend by speed for the forward set: idle (0) → walk (walkSpeed) → run (runSpeed).
    let wIdle = 0;
    let wWalk = 0;
    let wRun = 0;
    const walkV = walk?.naturalSpeed || this.tuning.walkSpeed;
    const runV = run?.naturalSpeed || this.tuning.runSpeed;
    if (a <= walkV) {
      wWalk = a / walkV;
      wIdle = 1 - wWalk;
    } else {
      wRun = Math.min(1, (a - walkV) / Math.max(1e-3, runV - walkV));
      wWalk = 1 - wRun;
    }
    const side = th >= 0 ? strafeL : strafeR;
    // Phase sync (README §4.2): every cycle clip shares one normalised phase, advanced at the weighted cycle rate, so feet
    // stay in step while the weights move.
    const moving = 1 - wIdle;
    if (moving > 0) {
      const r =
        wFwd * (wWalk * cycleRate(walk, a, this.tuning.walkSpeed) + wRun * cycleRate(run, a, this.tuning.runSpeed)) / Math.max(1e-6, wWalk + wRun) +
        wBack * cycleRate(back, a, this.tuning.walkSpeed) +
        wSide * cycleRate(side, a, this.tuning.runSpeed);
      this.locoPhase = (this.locoPhase + dt * r) % 1;
    }
    this.pose.copyFrom(this.rest);
    if (idle) {
      sampleClip(idle.bound, clipTime(this.idleTime, idle.duration, true), this.pose);
    }
    // forward set, then backward and strafe on top, each weighted by sector x (1 − idle); a running normalised blend:
    // each new term takes its share of the total so far (methods, not per-call closures: no allocation per update)
    this.blendAcc = wIdle; // weight already in the pose (idle)
    this.blendCycle(walk, moving * wFwd * (wWalk / Math.max(1e-6, wWalk + wRun)));
    this.blendCycle(run, moving * wFwd * (wRun / Math.max(1e-6, wWalk + wRun)));
    this.blendCycle(back, moving * wBack);
    this.blendCycle(side, moving * wSide);
    // Orientation warp: hips toward the velocity within the forward / backward sectors, torso counter-rotated.
    const warpF = Math.max(-60 * deg, Math.min(60 * deg, th));
    const thB = th >= 0 ? th - Math.PI : th + Math.PI;
    const warpB = Math.max(-60 * deg, Math.min(60 * deg, thB));
    this.warp = moving * (wFwd * warpF + wBack * warpB);
    this.applyWarp();
  }

  private blendAcc = 0;

  private blendCycle(c: ClipRef | null, w: number): void {
    if (w <= 0 || !c) {
      return;
    }
    this.blendAcc += w;
    this.scratch2.copyFrom(this.rest);
    sampleClip(c.bound, this.locoPhase * c.duration, this.scratch2);
    blendInto(this.pose, this.pose, this.scratch2, Math.min(1, w / this.blendAcc), null);
  }

  /** Lower-body yaw toward the velocity (radians, + = left), torso counter-rotated so the character keeps facing. */
  private warp = 0;
  private readonly warpQ = newQ();
  /** Set by the host when it wants the orientation warp (needs the topology for world-space joint rotations). */
  topology: Topology | null = null;
  private warpWorld: Float32Array | null = null;

  private applyWarp(): void {
    const t = this.topology;
    if (!t || Math.abs(this.warp) < 1e-4) {
      return;
    }
    this.warpWorld ??= new Float32Array(t.joints.names.length * 16);
    const hips = t.joints.index.get('hips');
    const spine = t.joints.index.get('spine');
    const chest = t.joints.index.get('chest');
    if (hips === undefined || spine === undefined || chest === undefined) {
      return;
    }
    // hips toward the velocity, spine and chest each taking back half (unrolled: no per-update arrays)
    this.warpJoint(t, hips, this.warp);
    this.warpJoint(t, spine, -this.warp * 0.5);
    this.warpJoint(t, chest, -this.warp * 0.5);
  }

  private warpJoint(t: Topology, j: number, angle: number): void {
    const w = this.warpWorld as Float32Array;
    worldMatrices(t, this.pose, w);
    applyWorldRotation(this.pose, w, t, j, qaxis(WARP_UP, angle, this.warpQ));
  }


  /** Normalised locomotion phase in [0, 1) (contact timing checks). */
  get phase(): number {
    return this.locoPhase;
  }

  /** Seeds the locomotion phase (demotion from the VAT tier: the cycle resumes where the baked playback was). */
  syncPhase(p: number): void {
    this.locoPhase = ((p % 1) + 1) % 1;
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
    for (let li = 0; li < ALL_LAYERS.length; li++) {
      const layer = this.layers[ALL_LAYERS[li] as LayerName];
      for (let i = layer.length - 1; i >= 0; i--) {
        const e = layer[i];
        if (e && e.outStart >= 0 && this.now - e.outStart >= (e.outDur || 0.1)) {
          layer.splice(i, 1);
        }
      }
    }
  }

  private kick(push: readonly [number, number], strength: number): void {
    const len = Math.sqrt(push[0] * push[0] + push[1] * push[1]) || 1;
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
        const so = critSpring(this.impulseX[k] ?? 0, this.impulseV[k] ?? 0, 0, w, dt, this.springOut);
        const x = so[0] as number;
        const v = so[1] as number;
        this.impulseX[k] = x;
        this.impulseV[k] = v;
      }
      this.acc.addRotation(this.impulseJoint[i] ?? 0, this.impulseX[i * 3] ?? 0, this.impulseX[i * 3 + 1] ?? 0, this.impulseX[i * 3 + 2] ?? 0);
    }
  }
}
