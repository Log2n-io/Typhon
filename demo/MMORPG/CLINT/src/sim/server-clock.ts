// Server tick estimate for rendering remotes (design §4.3). Pure, tested.
//
// Messages arrive with network jitter, so "newest tick + time since it arrived" jumps by up to a tick at every arrival:
// remotes evaluated at that clock speed up and slow down (stutter). This keeps a linear model tick(now) = base +
// (now − baseMs) / period that advances smoothly at the local clock's rate, and slews it gently toward each arrival:
// the model follows the earliest arrivals (low-latency envelope) because late ones are jitter, not the server moving.
// The output never goes backwards; an error beyond SNAP_TICKS (pause, reconnect) re-anchors at once.

const SNAP_TICKS = 4;
/** Fraction of a positive error (we are late) taken per arrival. */
const GAIN_UP = 0.1;
/** Late arrivals pull the model back much more slowly (they are mostly jitter). */
const GAIN_DOWN = 0.01;

export class ServerClock {
  private base = NaN;
  private baseMs = 0;
  private lastOut = -Infinity;
  /** Re-anchors (HUD). */
  snaps = 0;

  constructor(private readonly periodMs: number) {}

  /** A message stamped with server tick `tick` arrived at local time `nowMs`. */
  onTick(tick: number, nowMs: number): void {
    if (Number.isNaN(this.base)) {
      this.anchor(tick, nowMs);
      return;
    }
    const err = tick - this.model(nowMs); // > 0: the server is ahead of our model
    if (Math.abs(err) > SNAP_TICKS) {
      this.anchor(tick, nowMs);
      this.snaps++;
      return;
    }
    this.base += err * (err > 0 ? GAIN_UP : GAIN_DOWN);
  }

  /** Smooth, monotonic server tick (fractional) at `nowMs`; NaN before the first message. */
  at(nowMs: number): number {
    if (Number.isNaN(this.base)) return NaN;
    const t = Math.max(this.model(nowMs), this.lastOut);
    this.lastOut = t;
    return t;
  }

  private model(nowMs: number): number {
    return this.base + (nowMs - this.baseMs) / this.periodMs;
  }

  private anchor(tick: number, nowMs: number): void {
    this.base = tick;
    this.baseMs = nowMs;
    this.lastOut = -Infinity;
  }
}
