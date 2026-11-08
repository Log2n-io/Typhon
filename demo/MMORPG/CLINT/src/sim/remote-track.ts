// One remote's replicated motion (design §4.3, #1616): a ring of motion segments (start tick, position, velocity) sent
// when the server's extrapolation error would exceed its tolerance, plus heading updates. Evaluated in the PAST
// (render tick = server tick − delay) between known segments. Pure: no Babylon, no transport.
//
// Height: a segment with `grounded` carries no y. The body is on the terrain itself, so y = heightAt(x, z) at the
// evaluated position (the terrain is single-valued, D7). Any other segment carries its real y.

import type { HeightAt, RemoteSample } from '../net/net-client';

const CAP = 16;

export class RemoteTrack {
  private readonly t0 = new Float64Array(CAP);
  private readonly p = new Float64Array(CAP * 6); // x y z vx vy vz
  private readonly grounded = new Uint8Array(CAP);
  private n = 0;
  private head = 0; // index of the newest
  private readonly hTick = new Float64Array(4);
  private readonly hVal = new Float64Array(4);
  private hn = 0;
  private hHead = 0;
  mode = 0;
  mounted = false;

  constructor(private readonly dt: number) {}

  /**
   * A new segment from the server: position at `tick`, velocity per second. Segments arrive in tick order. Returns the
   * horizontal jump it causes against the previous segment's extrapolation at `tick` (m, 0 for the first): the visible
   * correction the tolerance check (#1615) is about.
   */
  pushSegment(tick: number, x: number, y: number, z: number, vx: number, vy: number, vz: number, grounded: boolean): number {
    let jump = 0;
    if (this.n > 0) {
      const o0 = this.head * 6;
      const s = Math.max(0, tick - this.t0[this.head]!) * this.dt;
      jump = Math.hypot(this.p[o0]! + this.p[o0 + 3]! * s - x, this.p[o0 + 2]! + this.p[o0 + 5]! * s - z);
    }
    this.head = (this.head + 1) % CAP;
    const o = this.head * 6;
    this.t0[this.head] = tick;
    this.p[o] = x;
    this.p[o + 1] = y;
    this.p[o + 2] = z;
    this.p[o + 3] = vx;
    this.p[o + 4] = vy;
    this.p[o + 5] = vz;
    this.grounded[this.head] = grounded ? 1 : 0;
    if (this.n < CAP) this.n++;
    return jump;
  }

  pushHeading(tick: number, psi: number): void {
    this.hHead = (this.hHead + 1) % 4;
    this.hTick[this.hHead] = tick;
    this.hVal[this.hHead] = psi;
    if (this.hn < 4) this.hn++;
  }

  get segments(): number {
    return this.n;
  }

  /** Position of the segment in force at `tick`, evaluated at `tick` (the newest one starting at or before it). */
  sample(tick: number, heightAt: HeightAt, out: RemoteSample): boolean {
    if (this.n === 0) return false;
    let k = this.head;
    for (let i = 0; i < this.n - 1 && this.t0[k]! > tick; i++) k = (k - 1 + CAP) % CAP;
    const o = k * 6;
    const s = Math.max(0, tick - this.t0[k]!) * this.dt; // before the oldest segment: hold its start
    out.x = this.p[o]! + this.p[o + 3]! * s;
    out.z = this.p[o + 2]! + this.p[o + 5]! * s;
    out.vx = this.p[o + 3]!;
    out.vz = this.p[o + 5]!;
    if (this.grounded[k]) {
      const h = heightAt(out.x, out.z);
      out.y = Number.isNaN(h) ? this.p[o + 1]! : h;
    } else {
      out.y = this.p[o + 1]! + this.p[o + 4]! * s;
    }
    out.heading = this.headingAt(tick);
    out.mode = this.mode;
    out.mounted = this.mounted;
    return true;
  }

  /** Heading lerped along the shortest arc between the two updates around `tick`. */
  headingAt(tick: number): number {
    if (this.hn === 0) return 0;
    const a = this.hHead;
    if (this.hn === 1 || tick >= this.hTick[a]!) return this.hVal[a]!;
    const b = (a - 1 + 4) % 4;
    const ta = this.hTick[a]!;
    const tb = this.hTick[b]!;
    if (tick <= tb) return this.hVal[b]!;
    let d = this.hVal[a]! - this.hVal[b]!;
    d -= Math.round(d / (2 * Math.PI)) * 2 * Math.PI;
    return this.hVal[b]! + d * ((tick - tb) / (ta - tb));
  }
}
