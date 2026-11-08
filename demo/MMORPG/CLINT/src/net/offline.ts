// Offline loopback "shard" (design §10, `?offline=1`): a dev harness that applies the server's input rules (§6) with the
// same MOTOR step, so prediction, reconciliation, the camera and the HUD work before SHARD exists. Never a second server:
// no entities, no interest, no persistence. Latency and starvation are injectable to exercise corrections (AC 3.2).

import { defaultParams, InputQueue, type MotorParams, type MotorWorld, type MoveInput, type MoverState, newResult, step } from '@mmorpg/motor';

interface Queued {
  seq: number;
  input: MoveInput;
  /** Server tick at which it has arrived. */
  at: number;
}

export interface SelfState {
  ackSeq: number;
  serverTick: number;
  queueDepth: number;
  repeats: number;
  state: MoverState;
}

export class OfflineShard {
  serverTick = 0;
  repeats = 0;
  dropped = 0;
  private readonly queue: Queued[] = [];
  private readonly r = newResult();
  private readonly iq = new InputQueue();
  /** Seqs of the inputs inside iq, in the same order. */
  private readonly seqs: number[] = [];
  private lastSeq: number;
  private lastAt = 0;
  private readonly self: SelfState;
  /** The authoritative state; never the message object (a delayed message must not rewind the server). */
  private readonly auth: MoverState;
  /** SELF messages in flight back to the client: [deliverAtTick, ackSeq, state copy]. */
  private readonly outbox: { at: number; ack: number; q: number; s: MoverState }[] = [];

  /**
   * @param lagTicks one-way latency in ticks (each direction)
   * @param lossPct percentage of inputs delivered one extra tick late (TCP: late, never lost)
   */
  constructor(
    private readonly world: MotorWorld,
    spawn: MoverState,
    seq: number,
    private readonly lagTicks = 0,
    private readonly lossPct = 0,
    private readonly params: MotorParams = defaultParams(),
    private readonly random: () => number = Math.random,
  ) {
    this.lastSeq = seq;
    this.self = { ackSeq: seq, serverTick: 0, queueDepth: 0, repeats: 0, state: { ...spawn } };
    this.auth = { ...spawn };
  }

  /** Client → server MoveCmd. */
  send(seq: number, input: MoveInput): void {
    const late = this.random() * 100 < this.lossPct ? 1 : 0;
    // TCP is in order: a late input holds back every later one (head-of-line), never overtaken.
    const at = Math.max(this.serverTick + this.lagTicks + late, this.lastAt);
    this.lastAt = at;
    this.queue.push({ seq, input: { ...input }, at });
  }

  /**
   * One server tick (§6 rules 1–5), through MOTOR's InputQueue (the golden-pinned twin of SHARD's rule): arrived inputs are
   * pushed in order, then stepsThisTick() pops (0 before the first input, 2 on a backlog > 2, else 1; empty = repeat).
   */
  tick(): void {
    this.serverTick++;
    while (this.queue.length > 0 && this.queue[0]!.at <= this.serverTick) {
      const q = this.queue.shift()!;
      this.seqs.push(q.seq);
      if (this.iq.push(q.input)) {
        this.seqs.shift(); // rule 4: the oldest was dropped
        this.dropped++;
      }
    }
    const s = this.auth;
    for (let n = this.iq.stepsThisTick(); n > 0; n--) {
      const { cmd, repeated } = this.iq.pop();
      if (!cmd) break;
      if (repeated) this.repeats++;
      else this.lastSeq = this.seqs.shift()!;
      step(this.world, this.params, s, cmd, this.r);
    }
    this.outbox.push({ at: this.serverTick + this.lagTicks, ack: this.lastSeq, q: this.iq.depth, s: { ...s } });
  }

  /** The SELF messages that reached the client by now (oldest first), or none. */
  receive(cb: (m: Readonly<SelfState>) => void): void {
    while (this.outbox.length > 0 && this.outbox[0]!.at <= this.serverTick) {
      const o = this.outbox.shift()!;
      const m = this.self;
      m.ackSeq = o.ack;
      m.serverTick = o.at;
      m.queueDepth = o.q;
      m.repeats = this.repeats;
      Object.assign(m.state, o.s);
      cb(m);
    }
  }
}
