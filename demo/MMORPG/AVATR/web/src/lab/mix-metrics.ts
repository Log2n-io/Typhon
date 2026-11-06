/**
 * M2 mixing metrics (README §10), computed offline in the page at a fixed 60 Hz frame clock (correctness, not timing):
 *
 * - pop ratio: the largest per-update joint rotation change under the scenario, divided by the largest per-update
 *   change of the same character playing the scenario's continuous parts alone (locomotion + look/point-at) and each
 *   triggered clip alone. AC ≤ 1.5. An acceleration ratio (change of the per-update step) is reported alongside;
 * - additive return: after the scenario's last event + 1.5 s, the max joint angle between the mixed pose and a twin that
 *   received no events (same locomotion and aim). AC ≤ 1°;
 * - locomotion phase continuity: mixed vs twin locomotion phase (contacts ± 1 frame);
 * - point-at aim error: angle between the arm (shoulder → hand) and the shoulder → target direction, after settling;
 * - CPU: µs per character per update (mixer + procedural stage).
 *
 * `k` = update every k-th frame with dt × k (far-tier decimation); steps are measured per update.
 */
import { SCENARIOS, eventsBetween, lateralAt, loopTime, speedAt, type Scenario } from '../core/scenarios';
import { Pose } from '../core/pose';
import type { Mixer } from '../core/mixer';
import { Aim } from '../core/aim';
import { worldMatrices, type Topology } from '../core/skeleton';
import { vdot, vnorm, vpos, vsub, type V } from '../core/qmath';

export interface MixModel {
  readonly id: string;
  readonly joints: { readonly names: readonly string[] };
  readonly topology: Topology;
  readonly rest: Pose;
}

export interface MixMetricResult {
  scenario: string;
  characters: number;
  k: number;
  popRatio: number;
  popWorstJoint: string;
  accelRatio: number;
  maxMixedStepDeg: number;
  maxClipStepDeg: number;
  additiveReturnDeg: number;
  phaseMaxDiff: number;
  aimErrorDeg: number | null;
  usPerCharacter: number;
  ignoredEvents: number;
}

function angleDeg(a: Pose, b: Pose, j: number): number {
  const i = j * 4;
  const dot = Math.abs(
    (a.r[i] ?? 0) * (b.r[i] ?? 0) + (a.r[i + 1] ?? 0) * (b.r[i + 1] ?? 0) + (a.r[i + 2] ?? 0) * (b.r[i + 2] ?? 0) + (a.r[i + 3] ?? 1) * (b.r[i + 3] ?? 1),
  );
  return (2 * Math.acos(Math.min(1, dot)) * 180) / Math.PI;
}

const toV = (t: readonly number[]): V => [t[0] ?? 0, t[1] ?? 0, t[2] ?? 0];

/** Runs one mixer for `frames`, updating every k-th frame; calls `each` after every update with the pose. */
function drive(
  s: Scenario,
  m: Mixer,
  aim: Aim,
  frames: number,
  k: number,
  withEvents: boolean,
  only: string | null,
  each: (p: Pose, t: number, updateIndex: number) => void,
  onIgnored?: () => void,
): void {
  const dt = 1 / 60;
  let lastT = 0;
  let u = 0;
  for (let f = 0; f < frames; f++) {
    if (f % k !== 0) {
      continue;
    }
    const t1 = (f + 1) * dt;
    const step = t1 - lastT;
    const lt = loopTime(s, t1, 0);
    m.setLocomotion(only ? 0 : speedAt(s, t1, 0), only ? 0 : lateralAt(s, t1, 0));
    if (withEvents) {
      for (const e of eventsBetween(s, lastT, t1, 0)) {
        if (!m.event(e.name, e.params)) {
          onIgnored?.();
        }
      }
    } else if (only && f >= 30 && f - k < 30) { // the first update at or after frame 30, whatever k
      m.event(only, only === 'hit' ? { strength: 'light', push: [0, -1] } : {});
    }
    lastT = t1;
    const p = m.update(step);
    if (!only) {
      const look = s.lookAt?.(lt) ?? null;
      aim.lookAt(p, look ? toV(look) : null, step);
      const pa = s.pointAt?.(lt);
      if (pa) {
        aim.pointAt(p, toV(pa.target), pa.side);
      }
    }
    each(p, t1, u++);
  }
}

interface StepAcc {
  step: number;
  accel: number;
  joint: number;
}

function stepStats(prev: Pose, p: Pose, lastStep: Float32Array, first: boolean, out: StepAcc): void {
  for (let j = 0; j < p.count; j++) {
    const d = angleDeg(p, prev, j);
    if (d > out.step) {
      out.step = d;
      out.joint = j;
    }
    if (!first) {
      out.accel = Math.max(out.accel, Math.abs(d - (lastStep[j] ?? 0)));
    }
    lastStep[j] = d;
  }
}

export function measureScenario(name: string, models: readonly MixModel[], make: (model: MixModel) => Mixer, k = 1): MixMetricResult {
  const s = SCENARIOS[name];
  if (!s) {
    throw new Error(`unknown scenario ${name}`);
  }
  const frames = Math.round(s.period * 2 * 60);
  const lastEvent = s.events.length ? Math.max(...s.events.map((e) => e.at)) : 0;
  const quietAt = s.period + lastEvent + 1.5;
  const triggered = [...new Set(s.events.map((e) => e.name).filter((n) => n !== 'revive'))];
  let popRatio = 0;
  let popWorstJoint = '';
  let accelRatio = 0;
  let maxMixed = 0;
  let maxClip = 0;
  let ret = 0;
  let phase = 0;
  let aimErr: number | null = null;
  let ignored = 0;
  let ms = 0;
  let updates = 0;
  for (const model of models) {
    // baseline: continuous parts alone (locomotion + aim), then each triggered clip alone on an idle character
    const base: StepAcc = { step: 0, accel: 0, joint: 0 };
    for (const only of [null, ...triggered]) {
      const m = make(model);
      const prev = new Pose(m.pose.count);
      const last = new Float32Array(m.pose.count);
      drive(s, m, new Aim(model.topology, undefined, model.rest), only ? Math.min(frames, 360) : frames, k, false, only, (p, _t, u) => {
        if (u > 0) {
          stepStats(prev, p, last, u === 1, base);
        }
        prev.copyFrom(p);
      });
    }
    maxClip = Math.max(maxClip, base.step);
    // twin: same locomotion and aim, no events
    const twin = make(model);
    const twinPoses: Pose[] = [];
    const twinPhase: number[] = [];
    drive(s, twin, new Aim(model.topology, undefined, model.rest), frames, k, false, null, (p) => {
      const c = new Pose(p.count);
      c.copyFrom(p);
      twinPoses.push(c);
      twinPhase.push(twin.phase);
    });
    const mixed = make(model);
    const prev = new Pose(mixed.pose.count);
    const last = new Float32Array(mixed.pose.count);
    const mix: StepAcc = { step: 0, accel: 0, joint: 0 };
    const world = new Float32Array(model.joints.names.length * 16);
    const ia = model.topology.joints.index.get('upperarm.r') ?? -1;
    const ic = model.topology.joints.index.get('hand.r') ?? -1;
    let measuredReturn = false;
    const t0 = performance.now();
    drive(
      s,
      mixed,
      new Aim(model.topology, undefined, model.rest),
      frames,
      k,
      true,
      null,
      (p, t, u) => {
        if (u > 0) {
          stepStats(prev, p, last, u === 1, mix);
        }
        prev.copyFrom(p);
        if (name !== 'death') {
          phase = Math.max(phase, Math.abs(mixed.phase - (twinPhase[u] ?? 0)));
        }
        const q = twinPoses[u];
        if (!measuredReturn && t >= quietAt && q && s.events.length) {
          measuredReturn = true;
          for (let j = 0; j < p.count; j++) {
            ret = Math.max(ret, angleDeg(p, q, j));
          }
        }
        const pa = s.pointAt?.(loopTime(s, t, 0));
        if (pa && ia >= 0 && ic >= 0 && t > 1) {
          worldMatrices(model.topology, p, world);
          const A = vpos(world, ia);
          const arm = vnorm(vsub(vpos(world, ic), A));
          const want = vnorm(vsub(toV(pa.target), A));
          const err = (Math.acos(Math.max(-1, Math.min(1, vdot(arm, want)))) * 180) / Math.PI;
          aimErr = Math.max(aimErr ?? 0, err);
        }
      },
      () => ignored++,
    );
    ms += performance.now() - t0;
    updates += Math.ceil(frames / k);
    maxMixed = Math.max(maxMixed, mix.step);
    const ratio = base.step > 0 ? mix.step / base.step : 0;
    if (ratio > popRatio) {
      popRatio = ratio;
      popWorstJoint = `${model.id}:${model.joints.names[mix.joint] ?? mix.joint}`;
    }
    accelRatio = Math.max(accelRatio, base.accel > 0 ? mix.accel / base.accel : 0);
  }
  return {
    scenario: name,
    characters: models.length,
    k,
    popRatio: +popRatio.toFixed(3),
    popWorstJoint,
    accelRatio: +accelRatio.toFixed(3),
    maxMixedStepDeg: +maxMixed.toFixed(2),
    maxClipStepDeg: +maxClip.toFixed(2),
    additiveReturnDeg: +ret.toFixed(3),
    phaseMaxDiff: +phase.toFixed(6),
    aimErrorDeg: aimErr === null ? null : +(aimErr as number).toFixed(2),
    usPerCharacter: +((ms * 1000) / Math.max(1, updates)).toFixed(2),
    ignoredEvents: ignored,
  };
}

export interface FootSlideRow {
  /** Speed as a fraction of the model's run speed (the mixer's tuning: walk 1.5, run 4.0 m/s × height / 2.3). */
  speed: number;
  /** Direction from forward, degrees (+ = left / +X). */
  dirDeg: number;
  contacts: number;
  /** Largest horizontal drift of a planted foot during one contact, mm (AC ≤ 20). */
  maxSlideMm: number;
  p95SlideMm: number;
  worst: string;
  /** Diagnostic: commanded speed and the planted foot's mean horizontal speed relative to the body (m/s): equal when
   * the clip's natural speed and the playback rate match the movement. */
  speedMs: number;
  footSpeedMs: number;
}

/**
 * Foot slide (README §10 M2 AC): each model moves at a constant velocity (speed × direction, character frame) for 5 s;
 * the root advances by v·t and feet are placed by FK on top. A foot is planted while its height is within 2 cm of its
 * lowest point over the run; slide = the largest horizontal distance from where the contact started, per contact.
 * The first 1.5 s are skipped (input spring settle).
 */
export function measureFootSlide(
  models: readonly (MixModel & { readonly height: number })[],
  make: (model: MixModel) => Mixer,
  speeds: readonly number[],
  dirsDeg: readonly number[],
): FootSlideRow[] {
  const rows: FootSlideRow[] = [];
  const dt = 1 / 60;
  const frames = 5 * 60;
  const skip = 90;
  for (const sp of speeds) {
    for (const dd of dirsDeg) {
      const slides: number[] = [];
      let worst = '';
      let max = 0;
      let vSum = 0;
      let fSum = 0;
      let fN = 0;
      for (const model of models) {
        const runSpeed = 4.0 * (model.height / 2.3);
        const v = sp * runSpeed;
        const th = (dd * Math.PI) / 180;
        const fwd = v * Math.cos(th);
        const lat = v * Math.sin(th);
        vSum += v;
        const m = make(model);
        const world = new Float32Array(model.joints.names.length * 16);
        const feet = ['foot.l', 'foot.r'].map((n) => model.topology.joints.index.get(n) ?? -1).filter((j) => j >= 0);
        const track: V[][] = feet.map(() => []);
        for (let f = 0; f < frames; f++) {
          m.setLocomotion(fwd, lat);
          const p = m.update(dt);
          if (f < skip) {
            continue;
          }
          worldMatrices(model.topology, p, world);
          const t = (f + 1) * dt;
          feet.forEach((j, k) => {
            const q = vpos(world, j);
            track[k]?.push([q[0] + lat * t, q[1], q[2] + fwd * t]); // character faces +Z, lateral + = +X
          });
        }
        track.forEach((tr, k) => {
          const minY = Math.min(...tr.map((q) => q[1]));
          let start: V | null = null;
          let drift = 0;
          const close = (): void => {
            if (start) {
              slides.push(drift);
              if (drift > max) {
                max = drift;
                worst = `${model.id}:${k === 0 ? 'foot.l' : 'foot.r'}`;
              }
            }
            start = null;
            drift = 0;
          };
          for (let i = 0; i < tr.length; i++) {
            const q = tr[i] as V;
            if (q[1] <= minY + 0.02) {
              const pq = tr[i - 1];
              if (start && pq) {
                // body-relative foot speed: world displacement minus the root's
                fSum += Math.hypot(q[0] - pq[0] - lat * dt, q[2] - pq[2] - fwd * dt) / dt;
                fN++;
              }
              if (!start) {
                start = q;
              }
              drift = Math.max(drift, Math.hypot(q[0] - start[0], q[2] - start[2]));
            } else {
              close();
            }
          }
          close();
        });
      }
      slides.sort((a, b) => a - b);
      rows.push({
        speed: sp,
        dirDeg: dd,
        contacts: slides.length,
        maxSlideMm: +(max * 1000).toFixed(1),
        p95SlideMm: +((slides[Math.floor(slides.length * 0.95)] ?? 0) * 1000).toFixed(1),
        worst,
        speedMs: +(vSum / models.length).toFixed(2),
        footSpeedMs: +(fSum / Math.max(1, fN)).toFixed(2),
      });
    }
  }
  return rows;
}
