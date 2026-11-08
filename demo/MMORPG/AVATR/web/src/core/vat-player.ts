/**
 * The VAT tier's clip state (README §6.2, M3). Pure: it tells the renderer which baked frames to sample for clip A, the
 * fading-out clip B and, with option (b), the additive hit slot. No layers: mixing on this tier is a crossfade (option
 * (c)) or the additive hit slot (option (b), `additiveHits`).
 *
 * Locomotion picks idle / walk / run by speed (the same thresholds as the mixer's blend), phase-continuous across the
 * switch; `hit` plays once then returns to locomotion; `die` plays once and holds its last frame until `revive`.
 */

export interface VatClip {
  /** First atlas row of the clip's frames. */
  readonly base: number;
  readonly frames: number;
  readonly duration: number;
  readonly loop: boolean;
}

export interface VatSample {
  /** Clip A: the two atlas rows to blend and the blend factor; clip B (fading out) likewise, with its weight. */
  rowA0: number;
  rowA1: number;
  tA: number;
  rowB0: number;
  rowB1: number;
  tB: number;
  wB: number;
  /** Additive hit (option (b)): delta rows and blend factor, weight 0 = none. */
  rowH0: number;
  rowH1: number;
  tH: number;
  wH: number;
}

export const VAT_FADE = 0.25;

interface Track {
  clip: VatClip;
  time: number;
  /** Playback rate last applied (a fading-out track keeps it: a locomotion clip slowed to 0.7 kept fading at 1.0). */
  rate: number;
}

export class VatPlayer {
  private a: Track | null = null;
  private b: Track | null = null;
  private fade = 0;
  private oneShot: 'hit' | 'death' | null = null;
  /** Additive hit track (option (b)): time into the `hitAdd` clip, or < 0 when idle. */
  private hitTime = -1;

  constructor(
    private readonly clips: Readonly<Record<string, VatClip | undefined>>,
    private readonly walkSpeed: number,
    private readonly runSpeed: number,
    /** Option (b): hits play additively over the base clip (needs the baked `hitAdd`) instead of a full-body switch. */
    private readonly additiveHits = false,
  ) {}

  /** Starts in the locomotion clip for `speed` at normalised phase `phase` (promotion from the CPU path: no pop in phase). */
  start(speed: number, phase: number): void {
    const c = this.locoClip(speed);
    this.a = c ? { clip: c, time: phase * c.duration, rate: 1 } : null;
    this.b = null;
    this.fade = 0;
    this.oneShot = null;
  }

  /** Normalised phase of the current clip (demotion back to the CPU path seeds the mixer's locomotion phase with it). */
  get phase(): number {
    return this.a ? (this.a.clip.duration > 0 ? (this.a.time % this.a.clip.duration) / this.a.clip.duration : 0) : 0;
  }

  get dead(): boolean {
    return this.oneShot === 'death';
  }

  /** Contract events (README §4.3): `hit`, `die`, `revive`; others are ignored on this tier. */
  event(name: string): void {
    if (this.oneShot === 'death') {
      if (name === 'revive') {
        // back to locomotion (cross-faded); update() picks walk/run for the current speed
        const c = this.clips['idle'] ?? this.clips['walk'];
        if (c) {
          this.switchTo(c, 0);
        }
        this.oneShot = null;
      }
      return; // death holds until revive
    }
    if (name.startsWith('hit') && this.additiveHits && this.clips['hitAdd']) {
      this.hitTime = 0; // restart: a new hit replaces the running one (the envelope fades it in again)
      return;
    }
    if (name === 'die' || name.startsWith('hit')) {
      const c = this.clips[name === 'die' ? 'death' : 'hit'];
      if (c) {
        this.switchTo(c, 0);
        this.oneShot = name === 'die' ? 'death' : 'hit';
      }
    }
  }

  private readonly inputs = new Float64Array(2);

  update(dt: number, speed: number, out: VatSample): void {
    this.inputs[0] = dt;
    this.inputs[1] = speed;
    this.updateAt(this.inputs, 0, this.inputs, 1, out);
  }

  /** `update` with dt at d[id] and the speed at s[is] (per-frame loops: a double argument is boxed, a typed-array read is not). */
  updateAt(d: Float64Array, id: number, s: Float64Array, is: number, out: VatSample): void {
    const dt = d[id] as number;
    const speed = s[is] as number;
    if (this.oneShot === 'hit' && this.a && this.a.time >= this.a.clip.duration) {
      const c = this.locoClip(speed);
      if (c) {
        this.switchTo(c, 0);
      }
      this.oneShot = null;
    } else if (!this.oneShot) {
      const c = this.locoClip(speed);
      if (c && this.a && c !== this.a.clip) {
        // phase-continuous locomotion switch (walk ↔ run): feet keep their cycle position
        this.switchTo(c, (this.phase || 0) * c.duration);
      }
    }
    // rate: locomotion clips play at speed / natural (clamped as the mixer does), one-shots at 1
    if (this.a) {
      this.a.rate = this.oneShot ? 1 : this.locoRate(speed);
      this.a.time += dt * this.a.rate;
    }
    if (this.b) {
      this.b.time += dt * this.b.rate;
      this.fade = Math.max(0, this.fade - dt / VAT_FADE);
      if (this.fade <= 0) {
        this.b = null;
      }
    }
    sampleTrack(this.a, out, 'A');
    sampleTrack(this.b, out, 'B');
    out.wB = this.b ? smooth(this.fade) : 0;
    // additive hit: 0.05 s fade-in, 0.15 s fade-out at the end of the clip
    const h = this.clips['hitAdd'];
    out.wH = 0;
    out.rowH0 = out.rowH1 = -1;
    out.tH = 0;
    if (h && this.hitTime >= 0) {
      this.hitTime += dt;
      if (this.hitTime >= h.duration) {
        this.hitTime = -1;
      } else {
        const n = h.frames;
        const x = Math.min((this.hitTime / h.duration) * (n - 1), n - 1);
        const i = Math.floor(x);
        out.rowH0 = h.base + i;
        out.rowH1 = h.base + Math.min(i + 1, n - 1);
        out.tH = x - i;
        out.wH = smooth(Math.min(1, this.hitTime / 0.05, (h.duration - this.hitTime) / 0.15));
      }
    }
  }

  private switchTo(c: VatClip, time: number): void {
    this.b = this.a;
    this.fade = this.b ? 1 : 0;
    this.a = { clip: c, time, rate: 1 };
  }

  private locoClip(speed: number): VatClip | undefined {
    const s = Math.abs(speed);
    if (s < 0.2) {
      return this.clips['idle'];
    }
    return s < (this.walkSpeed + this.runSpeed) / 2 ? this.clips['walk'] : (this.clips['run'] ?? this.clips['walk']);
  }

  private locoRate(speed: number): number {
    const s = Math.abs(speed);
    if (s < 0.2) {
      return 1;
    }
    const natural = s < (this.walkSpeed + this.runSpeed) / 2 ? this.walkSpeed : this.runSpeed;
    return Math.min(1.4, Math.max(0.7, s / Math.max(1e-3, natural)));
  }
}

function smooth(x: number): number {
  return x * x * (3 - 2 * x);
}

/** Frame rows for a track at its time: loops wrap (last → first), one-shots clamp on the last frame. */
function sampleTrack(t: Track | null, out: VatSample, which: 'A' | 'B'): void {
  let r0 = -1;
  let r1 = -1;
  let f = 0;
  if (t) {
    const c = t.clip;
    const n = c.frames;
    let x = c.duration > 0 ? (t.time / c.duration) * n : 0;
    if (c.loop) {
      x = ((x % n) + n) % n;
      const i = Math.floor(x);
      r0 = c.base + i;
      r1 = c.base + ((i + 1) % n);
      f = x - i;
    } else {
      // one-shots are baked with frame n − 1 AT the end (vat.ts): index over n − 1 intervals (n made them play n/(n−1)
      // fast and reach the last frame early)
      x = c.duration > 0 ? Math.min(Math.max(0, (t.time / c.duration) * (n - 1)), n - 1) : 0;
      const i = Math.floor(x);
      r0 = c.base + i;
      r1 = c.base + Math.min(i + 1, n - 1);
      f = x - i;
    }
  }
  if (which === 'A') {
    out.rowA0 = r0;
    out.rowA1 = r1;
    out.tA = f;
  } else {
    out.rowB0 = r0;
    out.rowB1 = r1;
    out.tB = f;
  }
}
