// Remote correction blending (design §4.3, Loïc's live verdict "micro-teleports"). Pure, tested.
//
// The shard sends a motion segment only when its extrapolation would err beyond the tolerance (0.5 m near, up to 4 m far),
// so each new segment shifts the evaluated position by up to that much in one frame. Snapping to it is the teleport the
// player sees. Instead, a discontinuity in the evaluated stream (the raw position moved differently from where its own
// velocity said it would) is carried into a per-remote offset that decays exponentially: the displayed body glides to
// the new path in ~3τ. A jump beyond SNAP_M is a real move (teleport, respawn) and is applied at once.

/** Raw jump below which the stream is considered continuous (sub-centimetre numerical noise, terrain height changes). */
const CONTINUOUS_M = 0.02;
/** A jump this large is a real move: no blending. */
const SNAP_M = 6;
/**
 * Glide speed of a correction: GLIDE_BASE + |offset| / GLIDE_S (m/s). A heartbeat correction of 0.15 m on a straight
 * walker moves ≤ 7 mm per frame; a far-band 5 m one ~0.1 m per frame. Linear, not exponential: no first-frame lurch.
 */
const GLIDE_BASE = 0.25;
const GLIDE_S = 0.8;

export class RemoteBlend {

  private cap = 0;
  private rawX = new Float64Array(0);
  private rawY = new Float64Array(0);
  private rawZ = new Float64Array(0);
  private offX = new Float64Array(0);
  private offY = new Float64Array(0);
  private offZ = new Float64Array(0);
  private seen = new Uint8Array(0);
  /** Corrections blended (HUD) and snapped. */
  blended = 0;
  snapped = 0;
  /** Output of the last apply(). */
  readonly out = { x: 0, y: 0, z: 0 };

  /** Makes room for index k (columns grow, values kept). */
  ensure(k: number): void {
    if (k < this.cap) return;
    let cap = Math.max(256, this.cap);
    while (cap <= k) cap *= 2;
    const grow = <T extends Float64Array | Uint8Array>(a: T, ctor: new (n: number) => T): T => {
      const b = new ctor(cap);
      b.set(a);
      return b;
    };
    this.rawX = grow(this.rawX, Float64Array);
    this.rawY = grow(this.rawY, Float64Array);
    this.rawZ = grow(this.rawZ, Float64Array);
    this.offX = grow(this.offX, Float64Array);
    this.offY = grow(this.offY, Float64Array);
    this.offZ = grow(this.offZ, Float64Array);
    this.seen = grow(this.seen, Uint8Array);
    this.cap = cap;
  }

  /** Index k now holds a different remote (enter, or swap-remove): forget its history. */
  reset(k: number): void {
    this.ensure(k);
    this.seen[k] = 0;
    this.offX[k] = this.offY[k] = this.offZ[k] = 0;
  }

  /** Moves index `from`'s state to `to` (swap-remove in the owner's dense columns). */
  move(from: number, to: number): void {
    this.ensure(Math.max(from, to));
    this.rawX[to] = this.rawX[from]!;
    this.rawY[to] = this.rawY[from]!;
    this.rawZ[to] = this.rawZ[from]!;
    this.offX[to] = this.offX[from]!;
    this.offY[to] = this.offY[from]!;
    this.offZ[to] = this.offZ[from]!;
    this.seen[to] = this.seen[from]!;
  }

  /**
   * One frame for remote k: raw evaluated position (x, y, z), its velocity (m/s, horizontal + vertical), frame time dtS.
   * Writes the displayed position to `out`.
   */
  apply(k: number, x: number, y: number, z: number, vx: number, vy: number, vz: number, dtS: number): typeof this.out {
    this.ensure(k);
    if (this.seen[k]) {
      // Where the raw stream would be if it had continued on its own velocity: the difference is the correction.
      const jx = this.rawX[k]! + vx * dtS - x;
      const jy = this.rawY[k]! + vy * dtS - y;
      const jz = this.rawZ[k]! + vz * dtS - z;
      const j = Math.sqrt(jx * jx + jz * jz); // not Math.hypot: it allocates its argument list (heap profile)
      if (j > SNAP_M) {
        this.offX[k] = this.offY[k] = this.offZ[k] = 0;
        this.snapped++;
      } else if (j > CONTINUOUS_M) {
        this.offX[k]! += jx;
        this.offY[k]! += jy;
        this.offZ[k]! += jz;
        this.blended++;
      }
      const ox = this.offX[k]!;
      const oy = this.offY[k]!;
      const oz = this.offZ[k]!;
      const m = Math.sqrt(ox * ox + oy * oy + oz * oz);
      if (m > 0) {
        const step = (GLIDE_BASE + m / GLIDE_S) * dtS;
        const d = step >= m ? 0 : (m - step) / m;
        this.offX[k]! *= d;
        this.offY[k]! *= d;
        this.offZ[k]! *= d;
      }
    }
    this.seen[k] = 1;
    this.rawX[k] = x;
    this.rawY[k] = y;
    this.rawZ[k] = z;
    const o = this.out;
    o.x = x + this.offX[k]!;
    o.y = y + this.offY[k]!;
    o.z = z + this.offZ[k]!;
    return o;
  }
}
