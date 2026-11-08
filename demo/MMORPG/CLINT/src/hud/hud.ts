// Debug HUD (design §9): numbers only, DOM text refreshed at 4 Hz from counters the loop fills. No per-frame allocation:
// the frame timings go into a fixed ring, sorted only on refresh.

/** Fixed ring of samples with percentiles computed on demand (refresh rate, not frame rate). */
export class SampleRing {
  private readonly buf: Float64Array;
  private readonly scratch: Float64Array;
  private n = 0;
  private i = 0;

  constructor(capacity: number) {
    this.buf = new Float64Array(capacity);
    this.scratch = new Float64Array(capacity);
  }

  push(v: number): void {
    this.buf[this.i] = v;
    this.i = (this.i + 1) % this.buf.length;
    if (this.n < this.buf.length) this.n++;
  }

  /** p in [0, 1]; NaN when empty. */
  percentile(p: number): number {
    if (this.n === 0) return NaN;
    const s = this.scratch.subarray(0, this.n);
    s.set(this.buf.subarray(0, this.n));
    s.sort();
    return s[Math.min(this.n - 1, Math.floor(p * this.n))]!;
  }

  get count(): number {
    return this.n;
  }
}

export type HudLine = () => string;

export class Hud {
  private last = 0;
  private visible = true;
  private readonly groups: { title: string; line: HudLine }[] = [];

  constructor(private readonly el: HTMLElement, private readonly periodMs = 250) {}

  add(title: string, line: HudLine): void {
    this.groups.push({ title, line });
  }

  toggle(): void {
    this.visible = !this.visible;
    this.el.style.display = this.visible ? '' : 'none';
  }

  /** Called every frame; rebuilds the text only every `periodMs`. */
  update(nowMs: number): void {
    if (!this.visible || nowMs - this.last < this.periodMs) return;
    this.last = nowMs;
    let s = '';
    for (const g of this.groups) s += `${g.title.padEnd(7)}${g.line()}\n`;
    this.el.textContent = s;
  }
}

export function f(v: number, digits = 1): string {
  return Number.isFinite(v) ? v.toFixed(digits) : '–';
}
