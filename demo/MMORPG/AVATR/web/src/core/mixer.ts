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
import { invert4, worldMatrices, type Topology } from './skeleton';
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

export interface ClipRef {
  readonly bound: BoundClip;
  readonly duration: number;
  /** Measured natural speed (m/s, clip analysis); absent or 0 = unknown, the tuning value is used. */
  readonly naturalSpeed?: number;
  /** Moving one-shots: flat [phase, dx, dz]… of the hips' travel from the first frame, character frame (x left, z forward), metres. */
  readonly displacement?: Float32Array;
  /** Attacks: the phase from which the next swing of a combo may start (ASSET clip event `cancel`); absent = COMBO_CANCEL. */
  readonly cancel?: number;
}

/** Stances (README §4.3 `locomotion` stance): per-stance roles are `role@stance`, resolved before the plain role. */
export const STANCES = ['unarmed', '1h', '2h', 'dual', 'bow', 'rifle', 'staff', 'shield'] as const;
export type Stance = (typeof STANCES)[number];
/** A stance without its own swings uses another's (a shield fights one-handed). */
const STANCE_FALLBACK: Readonly<Partial<Record<Stance, Stance>>> = { shield: '1h' };
/** Combo window when a clip publishes no `cancel` event: the next swing may start from this phase. */
export const COMBO_CANCEL = 0.6;
/** Stance changes cross-fade the whole pose over this long (the locomotion set swaps under it). */
const STANCE_FADE = 0.3;
const MAX_SWINGS = 6;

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
  /** A `clip` request that chains into this request as it ends (sit down → sit idle, jump start → air). */
  readonly next?: string;
}

/** Event parameters (README §4.3 vocabulary). */
export interface EventParams {
  readonly strength?: 'light' | 'heavy';
  /** `hit`: the direction the blow pushes the body, character-local [x, z]. */
  readonly push?: readonly [number, number];
  /** `cast` kind (shoot, raise, channel, summon), `tool` kind (chop, dig, hammer, fish, saw, pickaxe, lockpick), `sit` kind (chair, floor). */
  readonly kind?: string;
  /** `dodge`: front, back, left, right. */
  readonly direction?: string;
  /** `jump`: start, air, land. */
  readonly phase?: string;
  /** `emote`: wave, cheer, flex. */
  readonly name?: string;
  /** `attack`: swing index (1-based) to start a combo at; absent = the next swing of the current combo, else the first. */
  readonly swing?: number;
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
  emote_wave: { layer: 'action', roles: ['emote.wave'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 1, fadeIn: 0.2, fadeOut: 0.3, length: 'clip' },
  emote_cheer: { layer: 'action', roles: ['emote.cheer'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 1, fadeIn: 0.2, fadeOut: 0.3, length: 'clip' },
  emote_flex: { layer: 'action', roles: ['emote.flex'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 1, fadeIn: 0.2, fadeOut: 0.3, length: 'clip' },
  cast_raise: { layer: 'action', roles: ['cast.raise'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.25, length: 'clip' },
  cast_summon: { layer: 'action', roles: ['cast.summon'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.25, length: 'clip' },
  block_hit: { layer: 'react', roles: ['block.hit'], mask: 'upper', mode: 'additive', priority: 1, fadeIn: 0.05, fadeOut: 0.15, length: 'clip', stack: 'restart' },
  interact: { layer: 'action', roles: ['interact'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 1, fadeIn: 0.15, fadeOut: 0.2, length: 'clip' },
  use_item: { layer: 'action', roles: ['use_item', 'interact'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 1, fadeIn: 0.15, fadeOut: 0.2, length: 'clip' },
  pick_up: { layer: 'action', roles: ['pick_up'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 1, fadeIn: 0.15, fadeOut: 0.2, length: 'clip' },
  throw: { layer: 'action', roles: ['throw'], mask: 'full', maskWhenMoving: 'upper', mode: 'override', priority: 2, fadeIn: 0.1, fadeOut: 0.2, length: 'clip' },
  // full-body moves on the base layer: they own the body over locomotion while they run
  dodge_front: { layer: 'base', roles: ['dodge.front'], mask: 'full', mode: 'override', priority: 4, fadeIn: 0.08, fadeOut: 0.15, length: 'clip', interrupts: ['action'] },
  dodge_back: { layer: 'base', roles: ['dodge.back'], mask: 'full', mode: 'override', priority: 4, fadeIn: 0.08, fadeOut: 0.15, length: 'clip', interrupts: ['action'] },
  dodge_left: { layer: 'base', roles: ['dodge.left'], mask: 'full', mode: 'override', priority: 4, fadeIn: 0.08, fadeOut: 0.15, length: 'clip', interrupts: ['action'] },
  dodge_right: { layer: 'base', roles: ['dodge.right'], mask: 'full', mode: 'override', priority: 4, fadeIn: 0.08, fadeOut: 0.15, length: 'clip', interrupts: ['action'] },
  jump_start: { layer: 'base', roles: ['jump.start'], mask: 'full', mode: 'override', priority: 3, fadeIn: 0.06, fadeOut: 0.1, length: 'clip', next: 'jump_air' },
  jump_air: { layer: 'base', roles: ['jump.air'], mask: 'full', mode: 'override', priority: 3, fadeIn: 0.1, fadeOut: 0.1, length: 'loop' },
  jump_land: { layer: 'base', roles: ['jump.land'], mask: 'full', mode: 'override', priority: 3, fadeIn: 0.05, fadeOut: 0.2, length: 'clip' },
  sit_chair: { layer: 'base', roles: ['sit.chair.down'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.15, length: 'clip', next: 'sit_chair_idle', interrupts: ['action'] },
  sit_chair_idle: { layer: 'base', roles: ['sit.chair.idle'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.15, length: 'loop' },
  sit_chair_up: { layer: 'base', roles: ['sit.chair.up'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.25, length: 'clip' },
  sit_floor: { layer: 'base', roles: ['sit.floor.down'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.15, length: 'clip', next: 'sit_floor_idle', interrupts: ['action'] },
  sit_floor_idle: { layer: 'base', roles: ['sit.floor.idle'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.15, length: 'loop' },
  sit_floor_up: { layer: 'base', roles: ['sit.floor.up'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.25, length: 'clip' },
  lie: { layer: 'base', roles: ['lie.down'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.15, length: 'clip', next: 'lie_idle', interrupts: ['action'] },
  lie_idle: { layer: 'base', roles: ['lie.idle'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.15, length: 'loop' },
  lie_up: { layer: 'base', roles: ['lie.up'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.25, length: 'clip' },
  tool_chop: { layer: 'base', roles: ['tool.chop'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.25, length: 'loop', interrupts: ['action'] },
  tool_dig: { layer: 'base', roles: ['tool.dig'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.25, length: 'loop', interrupts: ['action'] },
  tool_hammer: { layer: 'base', roles: ['tool.hammer'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.25, length: 'loop', interrupts: ['action'] },
  tool_fish: { layer: 'base', roles: ['tool.fish.cast'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.15, length: 'clip', next: 'tool_fish_idle', interrupts: ['action'] },
  tool_fish_idle: { layer: 'base', roles: ['tool.fish.idle'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.15, fadeOut: 0.25, length: 'loop' },
  tool_saw: { layer: 'base', roles: ['tool.saw'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.25, length: 'loop', interrupts: ['action'] },
  tool_pickaxe: { layer: 'base', roles: ['tool.pickaxe'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.25, length: 'loop', interrupts: ['action'] },
  tool_lockpick: { layer: 'base', roles: ['tool.lockpick'], mask: 'full', mode: 'override', priority: 2, fadeIn: 0.2, fadeOut: 0.25, length: 'loop', interrupts: ['action'] },
};

/**
 * The contract's event names (README §4.3). Anything else is refused: request-table keys are reached only through an
 * event and its parameters (`hit` + strength, `cast` + kind, `jump` + phase, …).
 */
const EVENTS = new Set([
  'attack', 'cast', 'cast_end', 'hit', 'block', 'block_end', 'block_hit', 'dodge', 'jump', 'die', 'revive', 'emote',
  'interact', 'use_item', 'pick_up', 'throw', 'tool', 'tool_end', 'sit', 'lie', 'stand',
]);

/** The request an event resolves to, or null (unknown parameter value). */
export function requestKey(name: string, p: EventParams): string | null {
  switch (name) {
    case 'hit':
      return p.strength === 'heavy' ? 'hit_heavy' : 'hit_light';
    case 'cast':
      return p.kind === 'channel' ? 'channel' : p.kind === 'raise' ? 'cast_raise' : p.kind === 'summon' ? 'cast_summon' : 'cast';
    case 'emote':
      return p.name ? (REQUESTS[`emote_${p.name}`] ? `emote_${p.name}` : null) : 'emote';
    case 'dodge':
      return REQUESTS[`dodge_${p.direction ?? 'back'}`] ? `dodge_${p.direction ?? 'back'}` : null;
    case 'jump':
      return p.phase === 'air' ? 'jump_air' : p.phase === 'land' ? 'jump_land' : 'jump_start';
    case 'sit':
      return p.kind === 'floor' ? 'sit_floor' : 'sit_chair';
    case 'tool':
      return REQUESTS[`tool_${p.kind ?? ''}`] ? `tool_${p.kind ?? ''}` : null;
    default:
      return name;
  }
}

/** Request-table keys reached through an event's parameters only (`hit` + strength, `cast` + kind). */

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
  'emote.wave': ['Waving'],
  'emote.cheer': ['Cheering'],
  'emote.flex': ['Flexing'],
  'cast.raise': ['Ranged_Magic_Raise'],
  'cast.summon': ['Ranged_Magic_Summon'],
  'block.hit': ['Melee_Block_Hit'],
  interact: ['Interact'],
  use_item: ['Use_Item'],
  pick_up: ['PickUp'],
  throw: ['Throw'],
  'dodge.front': ['Dodge_Forward'],
  'dodge.back': ['Dodge_Backward', 'Dodge_Backwards'],
  'dodge.left': ['Dodge_Left'],
  'dodge.right': ['Dodge_Right'],
  'jump.start': ['Jump_Start'],
  'jump.air': ['Jump_Idle'],
  'jump.land': ['Jump_Land'],
  'sit.chair.down': ['Sit_Chair_Down'],
  'sit.chair.idle': ['Sit_Chair_Idle'],
  'sit.chair.up': ['Sit_Chair_StandUp'],
  'sit.floor.down': ['Sit_Floor_Down'],
  'sit.floor.idle': ['Sit_Floor_Idle'],
  'sit.floor.up': ['Sit_Floor_StandUp'],
  'lie.down': ['Lie_Down'],
  'lie.idle': ['Lie_Idle'],
  'lie.up': ['Lie_StandUp'],
  'tool.chop': ['Chopping', 'Chop'],
  'tool.dig': ['Digging', 'Dig'],
  'tool.hammer': ['Hammering', 'Hammer'],
  'tool.fish.cast': ['Fishing_Cast'],
  'tool.fish.idle': ['Fishing_Idle'],
  'tool.saw': ['Sawing', 'Saw'],
  'tool.pickaxe': ['Pickaxing', 'Pickaxe'],
  'tool.lockpick': ['Lockpicking', 'Lockpick'],
  // stance sets: idle / run per stance, then the swings of each stance's combo (attack.N@stance)
  'idle@unarmed': ['Melee_Unarmed_Idle'],
  'idle@2h': ['Melee_2H_Idle'],
  'idle@bow': ['Ranged_Bow_Idle'],
  'idle@rifle': ['Ranged_2H_Aiming'],
  'run@bow': ['Running_HoldingBow'],
  'run@rifle': ['Running_HoldingRifle'],
  'block@shield': ['Melee_Block'],
  'attack.1@unarmed': ['Melee_Unarmed_Attack_Punch_A', 'Melee_Unarmed_Punch'],
  'attack.2@unarmed': ['Melee_Unarmed_Attack_Kick', 'Melee_Unarmed_Kick'],
  'attack.1@1h': ['Melee_1H_Attack_Chop'],
  'attack.2@1h': ['Melee_1H_Attack_Slice_Diagonal'],
  'attack.3@1h': ['Melee_1H_Attack_Slice_Horizontal'],
  'attack.4@1h': ['Melee_1H_Attack_Stab'],
  'attack.1@2h': ['Melee_2H_Attack_Chop'],
  'attack.2@2h': ['Melee_2H_Attack_Slice'],
  'attack.3@2h': ['Melee_2H_Attack_Stab'],
  'attack.4@2h': ['Melee_2H_Attack_Spin'],
  'attack.1@dual': ['Melee_Dualwield_Attack_Chop'],
  'attack.2@dual': ['Melee_Dualwield_Attack_Slice'],
  'attack.3@dual': ['Melee_Dualwield_Attack_Stab'],
  'attack.1@bow': ['Ranged_Bow_Release'],
  'attack.1@rifle': ['Ranged_2H_Shoot'],
  'attack.1@staff': ['Ranged_Magic_Shoot'],
};

/** The hit-reaction mask (exported: the VAT additive hit slot bakes the same weights). */
const NO_PARAMS: EventParams = {};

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
  /** Root motion: the displacement already handed to the host (character frame). */
  px: number;
  pz: number;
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
    private readonly joints: JointSet,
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

  private stance: Stance | null = null;
  private stanceFrom: Pose | null = null;
  private stanceT = 0;
  /** Swing roles of the current stance (resolvable ones, in order), cached per stance. */
  private swingCache = new Map<string, readonly string[]>();
  /** Combo: the swing index (0-based) now playing, and one queued press. */
  private swing = -1;
  private queuedSwing = false;

  /** The stance's role first (`role@stance`, then the fallback stance's), else the plain role. */
  private resolveRole(role: string): ClipRef | null {
    if (this.stance) {
      const own = this.resolve(`${role}@${this.stance}`);
      if (own) {
        return own;
      }
      const fb = STANCE_FALLBACK[this.stance];
      const other = fb ? this.resolve(`${role}@${fb}`) : null;
      if (other) {
        return other;
      }
    }
    return this.resolve(role);
  }

  get currentStance(): Stance | null {
    return this.stance;
  }

  /**
   * The `locomotion` event's stance (README §4.3): swaps the locomotion set (idle / run per stance) and the attack swings.
   * The pose cross-fades from its current state over STANCE_FADE, so the swap does not pop. null = no stance (the
   * plain roles, the M2 behaviour).
   */
  setStance(stance: Stance | null): void {
    if (stance === this.stance) {
      return;
    }
    this.stance = stance;
    this.stanceFrom ??= new Pose(this.rest.count);
    this.stanceFrom.copyFrom(this.pose);
    this.stanceT = 0;
    this.loco.idle = this.resolveRole('idle');
    this.loco.walk = this.resolveRole('walk');
    this.loco.run = this.resolveRole('run');
    this.swing = -1;
    this.queuedSwing = false;
  }

  private swings(): readonly string[] {
    const key = this.stance ?? '';
    let list = this.swingCache.get(key);
    if (!list) {
      const out: string[] = [];
      for (const st of this.stance ? [this.stance, STANCE_FALLBACK[this.stance]] : []) {
        if (!st || out.length > 0) {
          continue;
        }
        for (let i = 1; i <= MAX_SWINGS; i++) {
          if (this.resolve(`attack.${String(i)}@${st}`)) {
            out.push(`attack.${String(i)}@${st}`);
          }
        }
      }
      list = out.length > 0 ? out : ['attack'];
      this.swingCache.set(key, list);
    }
    return list;
  }

  /** The attack entry now swinging (not fading), or null. */
  private currentAttack(): Entry | null {
    const a = this.layers.action;
    for (let i = 0; i < a.length; i++) {
      const e = a[i] as Entry;
      if (e.name === 'attack' && e.outStart < 0) {
        return e;
      }
    }
    return null;
  }

  private inCancelWindow(e: Entry): boolean {
    return e.time >= (e.clip.cancel ?? COMBO_CANCEL) * e.clip.duration;
  }

  /** `attack`: starts a swing, or chains the combo (next swing at the current one's cancel window, one press queued). */
  private attack(params: EventParams): boolean {
    const list = this.swings();
    const cur = this.currentAttack();
    if (cur && params.swing === undefined) {
      if (!this.inCancelWindow(cur)) {
        this.queuedSwing = true; // one deep: more presses before the window change nothing
        return true;
      }
      return this.startSwing((this.swing + 1) % list.length, params);
    }
    return this.startSwing(params.swing !== undefined ? Math.max(0, Math.min(list.length - 1, params.swing - 1)) : 0, params);
  }

  private startSwing(i: number, params: EventParams): boolean {
    const role = this.swings()[i] ?? 'attack';
    this.queuedSwing = false;
    const ok = this.start('attack', params, role);
    if (ok) {
      this.swing = i;
    }
    return ok;
  }

  /** Swing index (1-based) of the attack now playing, 0 = none. */
  get swingIndex(): number {
    return this.currentAttack() ? this.swing + 1 : 0;
  }

  /** Continuous locomotion input, character frame (m/s): forward (negative = backwards), lateral (+ = left / +X). */
  setLocomotion(forwardSpeed: number, lateralSpeed = 0): void {
    this.speedTarget = forwardSpeed;
    this.latTarget = lateralSpeed;
  }

  /** `setLocomotion(a[i], a[i + 1])` (per-frame loops: a double argument is boxed, a typed-array read is not). */
  setLocomotionFrom(a: Float64Array, i: number): void {
    this.speedTarget = a[i] as number;
    this.latTarget = a[i + 1] as number;
  }

  /**
   * Per-direction speed limit (foot-slide option, lab `?loco=1`): clamps a locomotion input's magnitude to the natural speed
   * of the clips that carry its direction, weighted like the blend space's sectors (forward: run, sideways: the run strafe,
   * backwards: walk-back; a rig without strafes uses forward / backward). Above it the playback rate no longer matches the
   * ground speed and the feet slide. Writes [forward, lateral] into `out`.
   */
  clampToClips(forward: number, lateral: number, out: Float64Array | number[]): void {
    const a = Math.hypot(forward, lateral);
    const { walk, run, back, strafeL, strafeR } = this.loco;
    const th = a > 0.05 ? Math.atan2(lateral, forward) : 0;
    const ath = Math.abs(th);
    const deg = Math.PI / 180;
    const side = th >= 0 ? strafeL : strafeR;
    let wFwd = 1 - smoothBand(ath, 50 * deg, 70 * deg);
    let wBack = back ? smoothBand(ath, 110 * deg, 130 * deg) : 0;
    let wSide = side ? Math.max(0, 1 - wFwd - wBack) : 0;
    if (!side) {
      wFwd = ath <= 90 * deg ? 1 : 0;
      wBack = 1 - wFwd;
    }
    const sum = wFwd + wBack + wSide || 1;
    const runV = run?.naturalSpeed || this.tuning.runSpeed;
    const walkV = walk?.naturalSpeed || this.tuning.walkSpeed;
    const backV = back?.naturalSpeed || walkV;
    const sideV = side?.naturalSpeed || this.tuning.runSpeed;
    const limit = (wFwd * runV + wBack * backV + wSide * sideV) / sum;
    const k = a > limit ? limit / a : 1;
    out[0] = forward * k;
    out[1] = lateral * k;
  }

  /** Natural speeds (m/s) of the locomotion clips (tuning fallbacks when unmeasured); `side` = 0 without strafe clips. */
  clipSpeeds(): { walk: number; run: number; back: number; side: number } {
    const { walk, run, back, strafeL } = this.loco;
    const w = walk?.naturalSpeed || this.tuning.walkSpeed;
    return { walk: w, run: run?.naturalSpeed || this.tuning.runSpeed, back: back?.naturalSpeed || w, side: strafeL ? strafeL.naturalSpeed || this.tuning.runSpeed : 0 };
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
  event(name: string, params: EventParams = {}): boolean {
    if (!EVENTS.has(name)) {
      return false; // not a contract event (request-table keys included)
    }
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
    if (name === 'tool_end') {
      for (const e of this.layers.base) {
        if (e.name.startsWith('tool_') && e.outStart < 0) {
          this.fadeOut(e, e.def.fadeOut);
        }
      }
      return true;
    }
    if (name === 'stand') {
      // the getting-up clip of whatever posture the body holds (down or idle); nothing to do when standing
      const held = this.layers.base.find((e) => e.outStart < 0 && /^(sit_chair|sit_floor|lie)/.test(e.name));
      if (!held) {
        return false;
      }
      return this.start(held.name.startsWith('sit_chair') ? 'sit_chair_up' : held.name.startsWith('sit_floor') ? 'sit_floor_up' : 'lie_up', params);
    }
    if (name === 'attack') {
      return this.attack(params);
    }
    const key = requestKey(name, params);
    return key !== null && this.start(key, params);
  }

  /** Starts a request-table entry (an event's resolution, or a chained `next`); `role` overrides the entry's roles. */
  private start(key: string, params: EventParams, role?: string): boolean {
    const def = REQUESTS[key];
    if (!def) {
      return false;
    }
    let clip: ClipRef | null = role ? this.resolve(role) : null;
    if (!clip) {
      for (const r of def.roles) {
        clip = this.resolveRole(r);
        if (clip) {
          break;
        }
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
    layer.push({ name: key, def, clip, mask, time: 0, start: this.now, weight0: 0, outStart: -1, outWeight: 0, outDur: def.fadeOut, px: 0, pz: 0 });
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
          if (e.def.next) {
            this.start(e.def.next, NO_PARAMS); // appended to a layer: this loop reaches it (time advances from 0)
          }
        }
      }
    }
    this.prune();
    if (this.queuedSwing) {
      const cur = this.currentAttack();
      if (!cur) {
        this.queuedSwing = false;
      } else if (this.inCancelWindow(cur)) {
        this.startSwing((this.swing + 1) % this.swings().length, NO_PARAMS);
      }
    }
    this.locomotion(dt);
    if (this.stanceFrom && this.stanceT < STANCE_FADE) {
      // stance swap: cross-fade from the pose held at the switch (smoothstep), under the layers applied below
      this.stanceT += dt;
      const u = Math.min(1, this.stanceT / STANCE_FADE);
      const w = 1 - u * u * (3 - 2 * u);
      if (w > 0) {
        blendInto(this.pose, this.pose, this.stanceFrom, w, null);
      }
    }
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
    // critSpring (blend.ts) inlined, like the sector and rate maths below: this runs per near-tier character per frame, and
    // a double passed to or returned from a call that is not inlined is boxed (CLINT heap profile, 2026-11-08).
    const om = 2 * Math.PI * 1.6;
    const decay = Math.exp(-om * dt);
    {
      const e0 = this.speed - this.speedTarget;
      const c = this.speedVel + om * e0;
      this.speed = this.speedTarget + (e0 + c * dt) * decay;
      this.speedVel = (this.speedVel - om * c * dt) * decay;
    }
    {
      const e0 = this.lat - this.latTarget;
      const c = this.latVel + om * e0;
      this.lat = this.latTarget + (e0 + c * dt) * decay;
      this.latVel = (this.latVel - om * c * dt) * decay;
    }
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
    const tF = Math.min(1, Math.max(0, (ath - 50 * deg) / (20 * deg))); // smoothBand(ath, 50°, 70°)
    let wFwd = 1 - tF * tF * (3 - 2 * tF);
    const tB = Math.min(1, Math.max(0, (ath - 110 * deg) / (20 * deg))); // smoothBand(ath, 110°, 130°)
    let wBack = back ? tB * tB * (3 - 2 * tB) : 0;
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
      // cycleRate inlined (see above): rate = clamp(a / natural speed, 0.7, 1.4) / duration, 0 without a clip
      const ws = this.tuning.walkSpeed;
      const rs = this.tuning.runSpeed;
      const rWalk = walk ? Math.min(1.4, Math.max(0.7, a / (walk.naturalSpeed || ws))) / (walk.duration || 1) : 0;
      const rRun = run ? Math.min(1.4, Math.max(0.7, a / (run.naturalSpeed || rs))) / (run.duration || 1) : 0;
      const rBack = back ? Math.min(1.4, Math.max(0.7, a / (back.naturalSpeed || ws))) / (back.duration || 1) : 0;
      const rSide = side ? Math.min(1.4, Math.max(0.7, a / (side.naturalSpeed || rs))) / (side.duration || 1) : 0;
      const r = wFwd * (wWalk * rWalk + wRun * rRun) / Math.max(1e-6, wWalk + wRun) + wBack * rBack + wSide * rSide;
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

  /**
   * Root motion (moving one-shots with a published `displacement`, e.g. dodges): removes the clips' hips travel from the
   * pose (weighted, so the body stays over the root) and writes into `out` the travel since the last call, character frame
   * (x left, z forward). The host moves the character by it: no double motion, no snap back when the clip fades out.
   * Call after `update`; hosts that ignore root motion simply do not call it (the clip then travels and returns).
   */
  rootMotion(out: { dx: number; dz: number }): void {
    out.dx = this.rmPendingX;
    out.dz = this.rmPendingZ;
    this.rmPendingX = 0;
    this.rmPendingZ = 0;
    let wx = 0;
    let wz = 0;
    for (let li = 0; li < 3; li++) {
      const layer = this.layers[ALL_LAYERS[li] as LayerName];
      for (let ei = 0; ei < layer.length; ei++) {
        const e = layer[ei] as Entry;
        const d = e.clip.displacement;
        if (!d || d.length < 6) {
          continue;
        }
        const ph = Math.min(1, e.time / Math.max(1e-6, e.clip.duration));
        let x = d[d.length - 2] as number;
        let z = d[d.length - 1] as number;
        for (let i = 3; i < d.length; i += 3) {
          if ((d[i] as number) >= ph) {
            const p0 = d[i - 3] as number;
            const u = ((ph - p0) / Math.max(1e-6, (d[i] as number) - p0));
            x = (d[i - 2] as number) + ((d[i + 1] as number) - (d[i - 2] as number)) * u;
            z = (d[i - 1] as number) + ((d[i + 2] as number) - (d[i - 1] as number)) * u;
            break;
          }
        }
        out.dx += x - e.px;
        out.dz += z - e.pz;
        e.px = x;
        e.pz = z;
        const w = this.weightOf(e);
        wx += w * x;
        wz += w * z;
      }
    }
    if (wx === 0 && wz === 0) {
      return;
    }
    // into the hips' parent frame (the root joint: its rest model matrix, inverted once)
    const hips = this.joints.index.get('hips');
    if (hips === undefined) {
      return;
    }
    const inv = this.hipsParentInverse();
    const t = this.pose.t;
    t[hips * 3] = (t[hips * 3] as number) - (wx * (inv[0] as number) + wz * (inv[8] as number));
    t[hips * 3 + 1] = (t[hips * 3 + 1] as number) - (wx * (inv[1] as number) + wz * (inv[9] as number));
    t[hips * 3 + 2] = (t[hips * 3 + 2] as number) - (wx * (inv[2] as number) + wz * (inv[10] as number));
  }

  private rmPendingX = 0;
  private rmPendingZ = 0;
  private hipsInv: Float32Array | null = null;

  /** Inverse of the hips' parent's rest model matrix (row-vector convention, as worldMatrices); identity without a topology. */
  private hipsParentInverse(): Float32Array {
    if (this.hipsInv) {
      return this.hipsInv;
    }
    const inv = new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
    const t = this.topology;
    const hips = this.joints.index.get('hips');
    const parent = t && hips !== undefined ? (t.parents[hips] ?? -1) : -1;
    if (t && parent >= 0) {
      const world = new Float32Array(this.rest.count * 16);
      worldMatrices(t, this.rest, world);
      invert4(world, parent * 16, inv, 0);
    }
    this.hipsInv = inv;
    return inv;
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
          const d = e.clip.displacement;
          if (d && d.length >= 6 && e.time >= e.clip.duration - 1e-6) {
            // ended (not interrupted): the travel not yet handed over goes with the next rootMotion call
            this.rmPendingX += (d[d.length - 2] as number) - e.px;
            this.rmPendingZ += (d[d.length - 1] as number) - e.pz;
          }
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
