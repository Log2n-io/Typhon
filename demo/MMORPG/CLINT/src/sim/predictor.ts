// Client prediction and reconciliation (design §5.2–5.3, D8). Pure TS over MOTOR's TS twin: no Babylon, no network.
//
// Every client tick: store the input under its seq, step MOTOR, store the post-step state. On a server state for `ackSeq`:
// compare the 10 state fields BITWISE with the stored prediction. Equal is the expected case (same MOTOR bytes, same world).
// Different: adopt the server state and re-step the stored inputs after it; the visual jump goes to an ErrorSmoother.

import { type MotorParams, type MotorWorld, type MoveInput, type MoverState, newResult, step, type StepResult } from '@mmorpg/motor';

/** State fields in ring order; mode and flags travel as float32 too (small integers are exact). */
const FIELDS = 10;

export const ReconcileKind = { Match: 0, Corrected: 1, Snap: 2, Stale: 3 } as const;
export type ReconcileKind = (typeof ReconcileKind)[keyof typeof ReconcileKind];

export interface ReconcileResult {
  kind: ReconcileKind;
  /** Rendered-position jump the correction caused (old prediction − new prediction), metres. */
  dx: number;
  dy: number;
  dz: number;
  /** Inputs re-stepped. */
  replayed: number;
}

export interface PredictorStats {
  predicted: number;
  match: number;
  corrected: number;
  snap: number;
  stale: number;
  replayMax: number;
}

function write(s: MoverState, out: Float32Array, o: number): void {
  out[o] = s.x;
  out[o + 1] = s.y;
  out[o + 2] = s.z;
  out[o + 3] = s.vx;
  out[o + 4] = s.vy;
  out[o + 5] = s.vz;
  out[o + 6] = s.fx;
  out[o + 7] = s.fz;
  out[o + 8] = s.mode;
  out[o + 9] = s.flags;
}

function read(src: Float32Array, o: number, s: MoverState): void {
  s.x = src[o]!;
  s.y = src[o + 1]!;
  s.z = src[o + 2]!;
  s.vx = src[o + 3]!;
  s.vy = src[o + 4]!;
  s.vz = src[o + 5]!;
  s.fx = src[o + 6]!;
  s.fz = src[o + 7]!;
  s.mode = src[o + 8]!;
  s.flags = src[o + 9]!;
}

export class Predictor {
  /** The current predicted state (after the last predicted tick). */
  readonly state: MoverState;
  /** The state one tick earlier: render interpolation between `prev` and `state` (§4.2). */
  readonly prev: MoverState;
  /** Seq of the last predicted tick (0 = none). */
  seq = 0;
  /** Highest seq the server acknowledged. */
  ackSeq = 0;
  /** StepFlags of the last predicted step (edge triggers for AVATR: Jumped, Landed). */
  lastFlags = 0;
  readonly stats: PredictorStats = { predicted: 0, match: 0, corrected: 0, snap: 0, stale: 0, replayMax: 0 };

  private readonly states: Float32Array;
  private readonly inF: Int8Array;
  private readonly inS: Int8Array;
  private readonly inB: Uint8Array;
  private readonly inFacing: Float32Array;
  private readonly r: StepResult = newResult();
  private readonly input: MoveInput = { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 };
  private readonly a = new Float32Array(FIELDS);
  private readonly b = new Float32Array(FIELDS);
  private readonly ua = new Uint32Array(this.a.buffer);
  private readonly ub = new Uint32Array(this.b.buffer);
  private readonly res: ReconcileResult = { kind: ReconcileKind.Match, dx: 0, dy: 0, dz: 0, replayed: 0 };

  /**
   * @param capacity ring size in ticks (inputs kept until acknowledged); power of two.
   * @param maxReplay beyond this many unacknowledged inputs a correction adopts the server state without replay (snap).
   */
  constructor(
    private world: MotorWorld,
    private params: MotorParams,
    initial: MoverState,
    readonly capacity = 128,
    private readonly maxReplay = 64,
  ) {
    if ((capacity & (capacity - 1)) !== 0) throw new Error('Predictor capacity must be a power of two');
    this.states = new Float32Array(capacity * FIELDS);
    this.inF = new Int8Array(capacity);
    this.inS = new Int8Array(capacity);
    this.inB = new Uint8Array(capacity);
    this.inFacing = new Float32Array(capacity * 2);
    this.state = { ...initial };
    this.prev = { ...initial };
  }

  /** Restarts from an authoritative state at `seq` (login, teleport, world change). */
  reset(s: MoverState, seq: number, world: MotorWorld = this.world, params: MotorParams = this.params): void {
    this.world = world;
    this.params = params;
    Object.assign(this.state, s);
    Object.assign(this.prev, s);
    this.seq = seq;
    this.ackSeq = seq;
    write(s, this.states, (seq & (this.capacity - 1)) * FIELDS);
  }

  /** Unacknowledged inputs. */
  get pending(): number {
    return this.seq - this.ackSeq;
  }

  /** Room for one more input without overwriting an unacknowledged one. */
  get canPredict(): boolean {
    return this.pending < this.capacity - 1;
  }

  /** Predicts one tick with `input` (its values already float32: Math.fround). Returns the input's seq. */
  predict(input: MoveInput): number {
    const seq = this.seq + 1;
    const i = seq & (this.capacity - 1);
    this.inF[i] = input.forward;
    this.inS[i] = input.strafe;
    this.inB[i] = input.buttons;
    this.inFacing[i * 2] = input.fx;
    this.inFacing[i * 2 + 1] = input.fz;
    Object.assign(this.prev, this.state);
    step(this.world, this.params, this.state, input, this.r);
    this.lastFlags = this.r.flags;
    write(this.state, this.states, i * FIELDS);
    this.seq = seq;
    this.stats.predicted++;
    return seq;
  }

  /** Server state after it applied input `ackSeq` (§5.3). The returned object is reused. */
  reconcile(ackSeq: number, server: MoverState): Readonly<ReconcileResult> {
    const r = this.res;
    r.dx = r.dy = r.dz = 0;
    r.replayed = 0;
    if (ackSeq <= this.ackSeq || ackSeq > this.seq) {
      // Older than an ack already handled, or ahead of what we predicted (we paused): not comparable. A server repeat (rule 2:
      // starved tick) arrives with the SAME ackSeq and a moved state: it is Stale here by design, and corrected by the next
      // real ack (whose state includes the repeat), so a correction waits at most one input.
      if (ackSeq > this.seq) {
        this.adopt(ackSeq, server, r);
        return r;
      }
      r.kind = ReconcileKind.Stale;
      this.stats.stale++;
      return r;
    }
    this.ackSeq = ackSeq;
    write(server, this.a, 0);
    this.b.set(this.states.subarray((ackSeq & (this.capacity - 1)) * FIELDS, ((ackSeq & (this.capacity - 1)) + 1) * FIELDS));
    let equal = true;
    for (let k = 0; k < FIELDS; k++) {
      if (this.ua[k] !== this.ub[k]) {
        equal = false;
        break;
      }
    }
    if (equal) {
      r.kind = ReconcileKind.Match;
      this.stats.match++;
      return r;
    }
    const ox = this.state.x;
    const oy = this.state.y;
    const oz = this.state.z;
    const replay = this.seq - ackSeq;
    if (replay > this.maxReplay) {
      this.adopt(ackSeq, server, r);
      return r;
    }
    // Re-step the stored inputs after ackSeq from the server state, rewriting the ring.
    const s = this.state;
    Object.assign(s, server);
    write(s, this.states, (ackSeq & (this.capacity - 1)) * FIELDS);
    const inp = this.input;
    for (let q = ackSeq + 1; q <= this.seq; q++) {
      const i = q & (this.capacity - 1);
      inp.forward = this.inF[i]!;
      inp.strafe = this.inS[i]!;
      inp.buttons = this.inB[i]!;
      inp.fx = this.inFacing[i * 2]!;
      inp.fz = this.inFacing[i * 2 + 1]!;
      if (q === this.seq) Object.assign(this.prev, s);
      step(this.world, this.params, s, inp, this.r);
      write(s, this.states, i * FIELDS);
    }
    if (replay === 0) Object.assign(this.prev, s);
    // lastFlags is deliberately not updated by the replay: Jumped/Landed edges of re-simulated ticks were already shown when
    // first predicted, re-raising them would play the jump twice.
    r.kind = ReconcileKind.Corrected;
    r.dx = ox - s.x;
    r.dy = oy - s.y;
    r.dz = oz - s.z;
    r.replayed = replay;
    this.stats.corrected++;
    if (replay > this.stats.replayMax) this.stats.replayMax = replay;
    return r;
  }

  /** Too far behind or ahead to replay: take the server state as is (a visible snap). */
  private adopt(ackSeq: number, server: MoverState, r: ReconcileResult): void {
    r.dx = this.state.x - server.x;
    r.dy = this.state.y - server.y;
    r.dz = this.state.z - server.z;
    this.reset(server, ackSeq);
    r.kind = ReconcileKind.Snap;
    this.stats.snap++;
  }

  /** Copies the stored predicted state of `seq` into `out` (tests, HUD). False when no longer in the ring. */
  predictedAt(seq: number, out: MoverState): boolean {
    if (seq > this.seq || this.seq - seq >= this.capacity) return false;
    read(this.states, (seq & (this.capacity - 1)) * FIELDS, out);
    return true;
  }
}
