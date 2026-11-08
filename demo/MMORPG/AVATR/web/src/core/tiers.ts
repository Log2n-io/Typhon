/**
 * Animation LOD tiers (README §6.2). Pure: the host gives each character its LOD distance; the tier decides how often the
 * pose is updated and what the update includes. Every threshold and `k` is a runtime parameter.
 *
 * | tier | default range | update | procedural (look-at, point-at) |
 * |---|---|---|---|
 * | near | < 15 m | every frame | yes |
 * | mid | 15–40 m | every frame | yes |
 * | far | 40–80 m | every k-th frame (dt × k), staggered | no |
 * | farthest | > 80 m | every k2-th frame (the VAT tier replaces it in M3) | no |
 *
 * A character not updated this frame keeps its bone row from the last update: no mixer, no FK, no row write.
 */

export interface TierConfig {
  /** Upper bound of each tier but the last, metres (near, mid, far). */
  readonly bounds: readonly [number, number, number];
  /** Update interval in frames per tier (near, mid, far, farthest). */
  readonly k: readonly [number, number, number, number];
  /** Hysteresis band, fraction of the bound (as the mesh LOD). */
  readonly hysteresis: number;
}

export const DEFAULT_TIERS: TierConfig = { bounds: [15, 40, 80], k: [1, 1, 3, 6], hysteresis: 0.15 };

/** The tier at `distance`, given the current one (same hysteresis rule as `selectLod`). */
export function selectTier(cfg: TierConfig, distance: number, current: number): number {
  const b = cfg.bounds;
  let t = Math.min(Math.max(0, current), 3);
  while (t < 3 && distance >= (b[t] ?? Infinity) * (1 + cfg.hysteresis / 2)) {
    t++;
  }
  while (t > 0 && distance < (b[t - 1] ?? 0) * (1 - cfg.hysteresis / 2)) {
    t--;
  }
  return t;
}

/** `selectTier` with the distance at a[i]: array form for per-frame loops (a double argument is boxed, a typed-array read is not). */
export function selectTierAt(cfg: TierConfig, a: Float64Array, i: number, current: number): number {
  const distance = a[i] as number;
  const b = cfg.bounds;
  let t = Math.min(Math.max(0, current), 3);
  while (t < 3 && distance >= (b[t] ?? Infinity) * (1 + cfg.hysteresis / 2)) {
    t++;
  }
  while (t > 0 && distance < (b[t - 1] ?? 0) * (1 - cfg.hysteresis / 2)) {
    t--;
  }
  return t;
}

/** Whether a character in `tier` updates on frame `frame`; `stagger` spreads the decimated updates over the k frames. */
export function updatesThisFrame(cfg: TierConfig, tier: number, frame: number, stagger: number): boolean {
  const k = Math.max(1, cfg.k[tier] ?? 1);
  return (frame + stagger) % k === 0;
}

/** Procedural post stage (look-at, point-at) runs on the near and mid tiers only. */
export function tierHasProcedural(tier: number): boolean {
  return tier <= 1;
}

/** Parses `?tiers=15,40,80:1,1,3,6` (bounds : k); anything malformed falls back to the defaults. */
export function parseTiers(spec: string | null): TierConfig {
  if (!spec) {
    return DEFAULT_TIERS;
  }
  const [b, k] = spec.split(':');
  const bounds = (b ?? '').split(',').map(Number);
  const ks = (k ?? '').split(',').map(Number);
  const okB = bounds.length === 3 && bounds.every((x) => Number.isFinite(x) && x > 0) && bounds[0]! < bounds[1]! && bounds[1]! < bounds[2]!;
  const okK = ks.length === 4 && ks.every((x) => Number.isInteger(x) && x >= 1);
  return {
    bounds: okB ? [bounds[0]!, bounds[1]!, bounds[2]!] : DEFAULT_TIERS.bounds,
    k: okK ? [ks[0]!, ks[1]!, ks[2]!, ks[3]!] : DEFAULT_TIERS.k,
    hysteresis: DEFAULT_TIERS.hysteresis,
  };
}
