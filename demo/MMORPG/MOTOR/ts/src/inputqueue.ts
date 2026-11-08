// Twin of Mmorpg.Motor.Ecs/InputQueues.cs: the server's input rule (SHARD README §3.2), pinned by golden/input-rule.json.
// CLINT uses it to know what the server will do with its inputs (it never predicts a step it did not send; rule 2's repeats
// are corrected by the next SELF). One queue per instance.
import type { MoveInput } from './types';

export const INPUT_CAPACITY = 8;
export const CATCH_UP_THRESHOLD = 2;

export class InputQueue {
  private readonly buf: (MoveInput | null)[] = new Array<MoveInput | null>(INPUT_CAPACITY).fill(null);
  private head = 0;
  private count = 0;
  private last: MoveInput | null = null;
  private started = false;

  /** Appends; at capacity the oldest is dropped. Returns true when something was dropped (rule 4). */
  push(cmd: MoveInput): boolean {
    let dropped = false;
    if (this.count === INPUT_CAPACITY) {
      this.head = (this.head + 1) % INPUT_CAPACITY;
      this.count--;
      dropped = true;
    }
    this.started = true;
    this.buf[(this.head + this.count) % INPUT_CAPACITY] = cmd;
    this.count++;
    return dropped;
  }

  /** 0 before the first input ever (rule 5), 2 when the backlog exceeds the threshold (rule 3), else 1. */
  stepsThisTick(): number {
    return !this.started ? 0 : this.count > CATCH_UP_THRESHOLD ? 2 : 1;
  }

  /** Oldest queued input, or the last one again when empty (rule 2, `repeated`). */
  pop(): { cmd: MoveInput | null; repeated: boolean } {
    if (this.count === 0) return { cmd: this.last, repeated: true };
    const cmd = this.buf[this.head]!;
    this.head = (this.head + 1) % INPUT_CAPACITY;
    this.count--;
    this.last = cmd;
    return { cmd, repeated: false };
  }

  get depth(): number {
    return this.count;
  }

  /** Session gone or reset: empty, standing still, rule 5 re-armed. */
  reset(): void {
    this.head = 0;
    this.count = 0;
    this.last = null;
    this.started = false;
  }
}
