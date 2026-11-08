/**
 * Character-layer driving maths (pure): replicated MOTOR state → mixer input. World frame per D12 (right-handed, +Y up).
 * The model's own forward is +Z and its left +X (glTF), so the heading that turns +Z onto the facing (fx, fz) is the
 * angle θ with (sin θ, cos θ) = (fx, fz) — MOTOR's "model yaw = facing yaw + π" in its North-zero convention.
 */

/** MOTOR MoveMode (types.ts twin). */
export const MODE_GROUND = 0;
export const MODE_AIR = 1;
export const MODE_SWIM = 2;
/** MOTOR StepFlags bits used here. */
export const FLAG_LANDED = 32;
export const FLAG_LEFT_GROUND = 64;
export const FLAG_JUMPED = 128;

/** Jump event to send this frame: none, takeoff (jump start), airborne without a jump (fall), landing. */
export const JUMP_NONE = 0;
export const JUMP_START = 1;
export const JUMP_AIR = 2;
export const JUMP_LAND = 3;

/** Writes [cos θ, sin θ] of the model heading for facing (fx, fz); a zero facing keeps `out`. */
export function headingOf(fx: number, fz: number, out: Float64Array | number[]): void {
  const n = Math.sqrt(fx * fx + fz * fz); // not Math.hypot: allocates per call (per character per frame)
  if (n < 1e-6) {
    return;
  }
  out[0] = fz / n;
  out[1] = fx / n;
}

/** `headingOf` on facing (k[i], k[i + 1]): array form for per-frame loops (a double argument is boxed, a typed-array read is not). */
export function headingAt(k: Float64Array, i: number, out: Float64Array | number[]): void {
  const fx = k[i] as number;
  const fz = k[i + 1] as number;
  const n = Math.sqrt(fx * fx + fz * fz);
  if (n < 1e-6) {
    return;
  }
  out[0] = fz / n;
  out[1] = fx / n;
}

/** `locomotionOf` on velocity (k[iv], k[iv + 1]) and facing (k[ifc], k[ifc + 1]): array form, see `headingAt`. */
export function locomotionAt(k: Float64Array, iv: number, ifc: number, out: Float64Array | number[]): void {
  const vx = k[iv] as number;
  const vz = k[iv + 1] as number;
  const fx = k[ifc] as number;
  const fz = k[ifc + 1] as number;
  const n = Math.sqrt(fx * fx + fz * fz);
  if (n < 1e-6) {
    out[0] = Math.sqrt(vx * vx + vz * vz);
    out[1] = 0;
    return;
  }
  out[0] = (vx * fx + vz * fz) / n;
  out[1] = (vx * fz - vz * fx) / n;
}

/**
 * Writes [forward, lateral] (m/s, character frame; lateral + = left, the mixer's convention) of world velocity (vx, vz)
 * for facing (fx, fz). Left of the facing in a right-handed +Y-up frame is (fz, −fx).
 */
export function locomotionOf(vx: number, vz: number, fx: number, fz: number, out: Float64Array | number[]): void {
  const n = Math.sqrt(fx * fx + fz * fz); // not Math.hypot: allocates per call (per character per frame)
  if (n < 1e-6) {
    out[0] = Math.sqrt(vx * vx + vz * vz);
    out[1] = 0;
    return;
  }
  out[0] = (vx * fx + vz * fz) / n;
  out[1] = (vx * fz - vz * fx) / n;
}

/**
 * The jump event of a frame. `flags` are the hero's StepFlags edges (0 for remotes, which have none); without a flag the
 * mode transition decides (a remote's lost edge, or a hero frame whose flags were dropped): ground/swim → air = airborne,
 * air → anything else = landing. A takeoff flag wins over the transition it causes.
 */
export function jumpEvent(prevMode: number, mode: number, flags: number): number {
  if (flags & FLAG_JUMPED) {
    return JUMP_START;
  }
  if (flags & FLAG_LANDED) {
    return JUMP_LAND;
  }
  if (flags & FLAG_LEFT_GROUND) {
    return JUMP_AIR;
  }
  if (mode === MODE_AIR && prevMode !== MODE_AIR) {
    return JUMP_AIR;
  }
  if (mode !== MODE_AIR && prevMode === MODE_AIR) {
    return JUMP_LAND;
  }
  return JUMP_NONE;
}

/** Deterministic hash of an integer seed to [0, 1) (same series as the lab's `phase`). */
export function hash01(i: number): number {
  let h = Math.imul(i + 1, 0x9e3779b1);
  h ^= h >>> 16;
  h = Math.imul(h, 0x85ebca6b);
  h ^= h >>> 13;
  return (h >>> 0) / 2 ** 32;
}

/**
 * Appearance of a seed: a model index into `count` models and 12 region colours (skin, hair, shirt, pants: linear RGB,
 * packed 4 × 3, the instance layout's format), the lab's customisation ramps. Same seed and count → same result in every
 * session.
 */
export function appearanceOf(seed: number, count: number, colours: Float32Array): number {
  const h = (k: number): number => hash01(Math.imul(seed, 7) + k);
  const lin = (c: number): number => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
  const hue = (t: number, s: number, l: number, o: number): void => {
    for (let c = 0; c < 3; c++) {
      const k = (((c === 0 ? 0 : c === 1 ? 8 : 4) + t * 12) % 12);
      colours[o + c] = lin(l - s * Math.min(l, 1 - l) * Math.max(-1, Math.min(k - 3, 9 - k, 1)));
    }
  };
  const st = h(5);
  colours[0] = lin(0.98 - 0.55 * st);
  colours[1] = lin(0.8 - 0.5 * st);
  colours[2] = lin(0.66 - 0.45 * st);
  hue(h(6), 0.5, 0.35, 3);
  hue(h(7), 0.65, 0.5, 6);
  hue(h(8), 0.45, 0.4, 9);
  return count > 0 ? Math.floor(h(9) * count) % count : 0;
}
