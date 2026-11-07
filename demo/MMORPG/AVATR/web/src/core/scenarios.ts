/**
 * The M2 mixing scenarios (README §10) as data: a loop of timed events plus a locomotion speed curve. Pure. Every
 * character plays the scenario with its own phase offset, so 50 characters are not 50 synchronised copies.
 */
export interface ScenarioEvent {
  readonly at: number;
  readonly name: string;
  readonly params?: { readonly strength?: 'light' | 'heavy'; readonly push?: readonly [number, number]; readonly kind?: string };
}

export interface Scenario {
  readonly name: string;
  readonly period: number;
  /** Forward speed (m/s) at loop time t. */
  speed(t: number): number;
  /** Lateral speed (m/s, + = left) at loop time t; absent = 0. */
  lateral?(t: number): number;
  readonly events: readonly ScenarioEvent[];
  /** Look-at target (character frame) at loop time t, or null. */
  lookAt?(t: number): readonly [number, number, number] | null;
  /** Point-at target and arm at loop time t, or null. */
  pointAt?(t: number): { readonly target: readonly [number, number, number]; readonly side: 'l' | 'r' } | null;
}

const hit = (at: number, push: [number, number], strength: 'light' | 'heavy' = 'light'): ScenarioEvent => ({ at, name: 'hit', params: { strength, push } });

export const SCENARIOS: Readonly<Record<string, Scenario>> = {
  /** (1) walk / run + hits from 4 directions. */
  'walk-hit-4': {
    name: 'walk-hit-4',
    period: 8,
    speed: (t) => (t < 4 ? 1.4 : 3.8),
    events: [hit(0.8, [0, -1]), hit(1.8, [1, 0]), hit(2.8, [0, 1]), hit(3.6, [-1, 0]), hit(4.8, [0, -1]), hit(5.8, [1, 0]), hit(6.8, [0, 1]), hit(7.6, [-1, 0])],
  },
  /** (2) run + upper-body attack + a hit during the attack. */
  'run-attack-hit': {
    name: 'run-attack-hit',
    period: 4,
    speed: () => 3.8,
    events: [{ at: 0.5, name: 'attack' }, hit(0.9, [1, 0]), { at: 2.3, name: 'attack' }, hit(2.6, [-1, 0])],
  },
  /** (3) attack interrupted by a heavy hit. */
  'attack-heavy': {
    name: 'attack-heavy',
    period: 3,
    speed: () => 0,
    events: [{ at: 0.3, name: 'attack' }, hit(0.7, [0, 1], 'heavy')],
  },
  /** (4) rapid hit spam: 10 hits/s for 3 s, then 2 s quiet (accumulation and return-to-base check). */
  'hit-spam': {
    name: 'hit-spam',
    period: 5,
    speed: () => 1.4,
    events: Array.from({ length: 30 }, (_, k) => hit(k * 0.1, [Math.cos(k), Math.sin(k)])),
  },
  /** (5) cast while STRAFING + look-at: the velocity circles forward → left → back → right; casts and the look keep going. */
  'cast-move': {
    name: 'cast-move',
    period: 8,
    speed: (t) => 2.6 * Math.cos((t / 8) * 2 * Math.PI),
    lateral: (t) => 2.6 * Math.sin((t / 8) * 2 * Math.PI),
    events: [{ at: 0.4, name: 'cast' }, { at: 2.2, name: 'cast' }, { at: 4.4, name: 'cast' }, { at: 6.2, name: 'cast' }],
    lookAt: (t) => [4 * Math.sin((t / 4) * 2 * Math.PI), 1.8, 3],
  },
  /** (7) point-at while walking: the right arm tracks a target circling in front. */
  'point-walk': {
    name: 'point-walk',
    period: 6,
    speed: () => 1.4,
    events: [],
    lookAt: (t) => [-2 + 4 * Math.sin((t / 6) * 2 * Math.PI), 1.6, 2.5],
    pointAt: (t) => ({ target: [-2 + 4 * Math.sin((t / 6) * 2 * Math.PI), 1.6, 2.5], side: 'r' }),
  },
  /** (6) death interrupting everything (attack + hit in flight), revive after. */
  'death': {
    name: 'death',
    period: 6,
    speed: (t) => (t < 2 ? 2.5 : 0),
    events: [{ at: 0.6, name: 'attack' }, hit(0.8, [0, -1]), { at: 1.0, name: 'die' }, { at: 1.2, name: 'attack' }, { at: 4.5, name: 'revive' }],
  },
};

/** Events of `s` whose loop time falls in (t0, t1], for a character whose clock is offset by `offset`. */
const NO_EVENTS: readonly ScenarioEvent[] = Object.freeze([]);

/** Events in (t0, t1]; the shared empty array on the (common) frame without one: no per-character allocation. */
export function eventsBetween(s: Scenario, t0: number, t1: number, offset: number): readonly ScenarioEvent[] {
  let out: ScenarioEvent[] | null = null;
  const a = t0 + offset;
  const b = t1 + offset;
  const k0 = Math.floor(a / s.period);
  const k1 = Math.floor(b / s.period);
  for (let k = k0; k <= k1; k++) {
    for (const e of s.events) {
      const at = k * s.period + e.at;
      if (at > a && at <= b) {
        (out ??= []).push(e);
      }
    }
  }
  return out ?? NO_EVENTS;
}

export function loopTime(s: Scenario, t: number, offset: number): number {
  const x = (t + offset) % s.period;
  return x < 0 ? x + s.period : x;
}

export function lateralAt(s: Scenario, t: number, offset: number): number {
  return s.lateral ? s.lateral(loopTime(s, t, offset)) : 0;
}

export function speedAt(s: Scenario, t: number, offset: number): number {
  const x = (t + offset) % s.period;
  return s.speed(x < 0 ? x + s.period : x);
}
