// Visual error offset (design §5.3): a correction must not make the rendered hero jump. The jump is added to an offset that
// decays exponentially; above `snapM` the offset is dropped (a visible snap, counted by the caller).

export class ErrorSmoother {
  x = 0;
  y = 0;
  z = 0;

  constructor(private readonly tauS = 0.1, readonly snapM = 2) {}

  /** Adds a correction jump; returns false (and clears the offset) when the total exceeds `snapM`. */
  add(dx: number, dy: number, dz: number): boolean {
    const x = this.x + dx;
    const y = this.y + dy;
    const z = this.z + dz;
    if (x * x + y * y + z * z > this.snapM * this.snapM) {
      this.x = this.y = this.z = 0;
      return false;
    }
    this.x = x;
    this.y = y;
    this.z = z;
    return true;
  }

  /** Decays by `dtS` seconds (frame time, R9). */
  decay(dtS: number): void {
    const k = Math.exp(-dtS / this.tauS);
    this.x *= k;
    this.y *= k;
    this.z *= k;
    if (Math.abs(this.x) + Math.abs(this.y) + Math.abs(this.z) < 1e-5) this.x = this.y = this.z = 0;
  }
}
