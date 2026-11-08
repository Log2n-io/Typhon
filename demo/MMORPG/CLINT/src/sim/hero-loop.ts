// The hero's game loop (design §5): ticks from the clock, input → predict → send, SELF → reconcile → smoother; render
// position = lerp(prev, state, alpha) + error offset. Transport-agnostic: any NetClient (the fake loopback until
// mmo-shard's client lands). Pure (no Babylon): the app passes the frame time and reads `render`.

import { defaultParams, MoveMode, type MotorParams, type MoverState, newState } from '@mmorpg/motor';
import type { NetClient } from '../net/net-client';
import type { SelfState } from '../net/offline';
import type { MotorRing } from '../world/motor-ring';
import { TickClock } from './clock';
import { Predictor, ReconcileKind } from './predictor';
import { ErrorSmoother } from './smoother';
import { SampleRing } from '../hud/hud';
import type { MoveInput } from '@mmorpg/motor';

/** Inputs left in the server queue after its consume: 1 absorbs one frame of jitter without repeats. */
const LEAD_TARGET = 1;
/** Largest clock correction per SELF (30 per second → up to 4.5 % rate change). */
const NUDGE_MS = 1.5;

const STATE_KEYS = ['x', 'y', 'z', 'vx', 'vy', 'vz', 'fx', 'fz', 'mode', 'flags'] as const;
const CORRECTIONS_KEPT = 32;

interface CorrectionRecord {
  seq: number;
  tick: number;
  repeats: number;
  queue: number;
  /** server − predicted per STATE_KEYS field. */
  diff: Float32Array;
}

export interface RenderPose {
  x: number;
  y: number;
  z: number;
  fx: number;
  fz: number;
  vx: number;
  vz: number;
  mode: number;
  /** StepFlags raised by ticks since the previous frame (edge triggers for AVATR), else 0. */
  flags: number;
}

export interface HeroStats {
  pausedTicks: number;
  corrections: SampleRing;
  correctionMaxMm: number;
  serverTick: number;
  queueDepth: number;
  repeats: number;
  visibleSnaps: number;
}

export class HeroLoop {
  readonly clock: TickClock;
  readonly predictor: Predictor;
  readonly smoother = new ErrorSmoother();
  readonly render: RenderPose = { x: 0, y: 0, z: 0, fx: 0, fz: -1, vx: 0, vz: 0, mode: 0, flags: 0 };
  readonly stats: HeroStats = { pausedTicks: 0, corrections: new SampleRing(512), correctionMaxMm: 0, serverTick: 0, queueDepth: 0, repeats: 0, visibleSnaps: 0 };
  private flagsSinceFrame = 0;
  private queueEma = LEAD_TARGET;
  private readonly scratch: MoverState = newState();
  /** Last CORRECTIONS_KEPT corrections (dev console: clint.game.loop.corrections()), preallocated ring: no allocation. */
  private readonly corr: CorrectionRecord[] = Array.from({ length: CORRECTIONS_KEPT }, () => ({ seq: 0, tick: 0, repeats: 0, queue: 0, diff: new Float32Array(10) }));
  private corrN = 0;
  private lastFrameMs = NaN;

  constructor(
    private readonly ring: MotorRing,
    private net: NetClient,
    spawn: MoverState,
    seq: number,
    private readonly sample: () => MoveInput,
    params: MotorParams = defaultParams(),
  ) {
    this.clock = new TickClock(params.dt * 1000);
    this.predictor = new Predictor(ring.world, params, spawn);
    this.predictor.reset(spawn, seq);
    net.onSelf((m) => this.onSelf(m));
  }

  /**
   * A new session (reconnect): the SDK's seq counter restarts, so the whole prediction history is void. Restart from the
   * new spawn at seq 0 on the new client; the clock restarts on the next frame (one tick ahead, as at login).
   */
  rebind(net: NetClient, spawn: MoverState): void {
    this.net = net;
    this.predictor.reset(spawn, 0);
    this.smoother.x = this.smoother.y = this.smoother.z = 0;
    this.lastFrameMs = NaN;
    this.queueEma = LEAD_TARGET;
    net.onSelf((m) => this.onSelf(m));
  }

  frame(nowMs: number): void {
    if (Number.isNaN(this.lastFrameMs)) {
      this.clock.reset(this.predictor.seq, nowMs);
      // Start LEAD_TARGET ticks ahead: the server's queue holds an input from the first tick on, so the session does not
      // open with rule-2 repeats while the lead control converges.
      this.clock.nudge(LEAD_TARGET * this.clock.dtMs);
    }
    const n = this.clock.advance(nowMs);
    const pr = this.predictor;
    for (let i = 0; i < n; i++) {
      this.ring.update(pr.state.x, pr.state.z);
      const input = this.sample();
      // Send first, predict only what was sent (review M4 #4, #6): a refused or disconnected tick is neither on the wire nor
      // in the history, so the two never disagree and the hero does not walk on alone while the link is down.
      if (this.ring.ready(pr.state.x, pr.state.z) && pr.canPredict && this.net.sendMove(pr.seq + 1, input)) {
        pr.predict(input);
        this.flagsSinceFrame |= pr.lastFlags;
      } else {
        this.stats.pausedTicks++;
      }
      this.net.pump();
    }
    const dtS = Number.isNaN(this.lastFrameMs) ? 0 : (nowMs - this.lastFrameMs) / 1000;
    this.lastFrameMs = nowMs;
    this.smoother.decay(dtS);
    const a = this.clock.alpha;
    const p = pr.prev;
    const s = pr.state;
    const r = this.render;
    r.x = p.x + (s.x - p.x) * a + this.smoother.x;
    r.y = p.y + (s.y - p.y) * a + this.smoother.y;
    r.z = p.z + (s.z - p.z) * a + this.smoother.z;
    r.fx = s.fx;
    r.fz = s.fz;
    r.vx = s.vx;
    r.vz = s.vz;
    r.mode = s.mode;
    r.flags = this.flagsSinceFrame;
    this.flagsSinceFrame = 0;
  }

  /** Dev console: the recent corrections, oldest first, with the non-zero field differences named. */
  corrections(): { seq: number; tick: number; repeats: number; queue: number; diff: Record<string, number> }[] {
    const out = [];
    const n = Math.min(this.corrN, CORRECTIONS_KEPT);
    for (let i = this.corrN - n; i < this.corrN; i++) {
      const c = this.corr[i % CORRECTIONS_KEPT]!;
      const diff: Record<string, number> = {};
      for (let k = 0; k < STATE_KEYS.length; k++) if (c.diff[k] !== 0) diff[STATE_KEYS[k]!] = c.diff[k]!;
      out.push({ seq: c.seq, tick: c.tick, repeats: c.repeats, queue: c.queue, diff });
    }
    return out;
  }

  private onSelf(m: Readonly<SelfState>): void {
    this.stats.serverTick = m.serverTick;
    this.stats.queueDepth = m.queueDepth;
    // Input lead (§5.1): keep the server's queue near LEAD_TARGET inputs after its consume. Starving (0) makes the server
    // repeat an input we never predicted (a correction); a long queue is added latency. Steer the client clock gently:
    // the error is smoothed, and each SELF nudges the tick accumulator by at most NUDGE_MS.
    this.queueEma += (m.queueDepth - this.queueEma) * 0.1;
    const err = LEAD_TARGET - this.queueEma;
    this.clock.nudge(Math.max(-NUDGE_MS, Math.min(NUDGE_MS, err * NUDGE_MS)));
    this.stats.repeats = m.repeats;
    const before = this.predictor.predictedAt(m.ackSeq, this.scratch) ? this.scratch : null;
    const res = this.predictor.reconcile(m.ackSeq, m.state);
    if (res.kind === ReconcileKind.Corrected && before) {
      // Diagnostics: which fields diverged, by how much (server − predicted), into the preallocated ring.
      const d = this.corr[this.corrN++ % CORRECTIONS_KEPT]!;
      d.seq = m.ackSeq;
      d.tick = m.serverTick;
      d.repeats = m.repeats;
      d.queue = m.queueDepth;
      for (let k = 0; k < STATE_KEYS.length; k++) d.diff[k] = m.state[STATE_KEYS[k]!] - before[STATE_KEYS[k]!];
    }
    if (res.kind === ReconcileKind.Corrected || res.kind === ReconcileKind.Snap) {
      const mm = Math.hypot(res.dx, res.dy, res.dz) * 1000;
      this.stats.corrections.push(mm);
      if (mm > this.stats.correctionMaxMm) this.stats.correctionMaxMm = mm;
      // A correction too large to smooth is a visible snap (counted with the predictor's own snaps).
      if (res.kind === ReconcileKind.Corrected && !this.smoother.add(res.dx, res.dy, res.dz)) this.stats.visibleSnaps++;
    }
  }
}

/** Spawn state at (x, z): dropped from 1 m above the ground (both sides do the same in offline mode). */
export function spawnAt(x: number, z: number, groundY: number): MoverState {
  const s = newState();
  s.x = Math.fround(x);
  s.z = Math.fround(z);
  s.y = Math.fround(groundY + 1);
  s.mode = MoveMode.Air;
  return s;
}
