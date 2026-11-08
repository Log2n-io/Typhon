// Fixed-step clock (design §2, §5.1): the frame loop drains 0..maxPerFrame ticks of `dtMs`. `alpha` is the fraction of the
// next tick already elapsed, used to interpolate the hero between its last two predicted states. Pure: time is a parameter.

export class TickClock {
  /** Ticks consumed so far (the client tick = MoveCmd seq). */
  tick = 0;
  /** Fraction of the next tick elapsed, 0..1. */
  alpha = 0;
  /** Ticks dropped because a frame was too late (tab in background, debugger). */
  dropped = 0;
  private acc = 0;
  private last = NaN;

  constructor(readonly dtMs: number, private readonly maxPerFrame = 5) {}

  /** Starts counting from `tick` at `nowMs`. */
  reset(tick: number, nowMs: number): void {
    this.tick = tick;
    this.acc = 0;
    this.alpha = 0;
    this.last = nowMs;
  }

  /**
   * Time correction (lead adaptation, §5.1): positive runs ahead faster, negative holds back. Applied to the accumulator,
   * so it is spread over the next frames, never a jump of the tick counter.
   */
  nudge(ms: number): void {
    this.acc += ms;
  }

  /** Returns the number of ticks to run this frame and advances `tick` by it. */
  advance(nowMs: number): number {
    if (Number.isNaN(this.last)) this.last = nowMs;
    this.acc += nowMs - this.last;
    this.last = nowMs;
    let n = Math.max(0, Math.floor(this.acc / this.dtMs));
    if (n > this.maxPerFrame) {
      this.dropped += n - this.maxPerFrame;
      n = this.maxPerFrame;
      this.acc = this.dtMs * 0.5; // resynchronise instead of a burst on the next frames
    } else {
      this.acc -= n * this.dtMs;
    }
    this.tick += n;
    this.alpha = Math.min(1, Math.max(0, this.acc / this.dtMs));
    return n;
  }
}
