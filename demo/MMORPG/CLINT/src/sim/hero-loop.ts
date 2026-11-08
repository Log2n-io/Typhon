// The hero's game loop (design §5): ticks from the clock, input → predict → send, SELF → reconcile → smoother; render
// position = lerp(prev, state, alpha) + error offset. Transport-agnostic: `link` is the offline loopback today and the
// NETWK client in M3. Pure (no Babylon): the app passes the frame time and reads `render`.

import { defaultParams, MoveMode, type MotorParams, type MoverState, newState } from '@mmorpg/motor';
import type { SelfState } from '../net/offline';
import type { MotorRing } from '../world/motor-ring';
import { TickClock } from './clock';
import { Predictor, ReconcileKind } from './predictor';
import { ErrorSmoother } from './smoother';
import { SampleRing } from '../hud/hud';
import type { MoveInput } from '@mmorpg/motor';

export interface HeroLink {
  send(seq: number, input: MoveInput): void;
  /** Advances the link by one tick (the offline shard steps; a network link does nothing). */
  tick(): void;
  receive(cb: (m: Readonly<SelfState>) => void): void;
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
  private lastFrameMs = NaN;

  constructor(
    private readonly ring: MotorRing,
    private readonly link: HeroLink,
    spawn: MoverState,
    seq: number,
    private readonly sample: () => MoveInput,
    params: MotorParams = defaultParams(),
  ) {
    this.clock = new TickClock(params.dt * 1000);
    this.predictor = new Predictor(ring.world, params, spawn);
    this.predictor.reset(spawn, seq);
  }

  frame(nowMs: number): void {
    if (Number.isNaN(this.lastFrameMs)) this.clock.reset(this.predictor.seq, nowMs);
    const n = this.clock.advance(nowMs);
    const pr = this.predictor;
    for (let i = 0; i < n; i++) {
      this.ring.update(pr.state.x, pr.state.z);
      const input = this.sample();
      if (this.ring.ready(pr.state.x, pr.state.z) && pr.canPredict) {
        const seq = pr.predict(input);
        this.flagsSinceFrame |= pr.lastFlags;
        this.link.send(seq, input);
      } else {
        this.stats.pausedTicks++;
      }
      this.link.tick();
      this.link.receive((m) => this.onSelf(m));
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

  private onSelf(m: Readonly<SelfState>): void {
    this.stats.serverTick = m.serverTick;
    this.stats.queueDepth = m.queueDepth;
    this.stats.repeats = m.repeats;
    const res = this.predictor.reconcile(m.ackSeq, m.state);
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
