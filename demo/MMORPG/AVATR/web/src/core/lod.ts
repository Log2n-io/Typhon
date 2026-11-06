/**
 * Per-instance mesh LOD selection (README §6.3). Pure: the host gives each instance its LOD distance (metres, or the
 * equivalent distance of an orthographic view) and the level switch distances from ASSET's `error_m`
 * (`d_k = error_m(k) × f / t`, reader `lodSwitchDistances`, t = the per-hardware-class pixel threshold, D23).
 *
 * Hysteresis: an instance moves to a coarser level k only beyond `d_k × (1 + h/2)` and back to a finer one only inside
 * `d_k × (1 − h/2)` (h = 0.15: a 15 % band centred on the switch distance), so a character walking along a switch
 * distance does not flicker between levels.
 */

/** The level for an instance at `distance`, given its current level. `switches[0]` (lod0) is ignored. */
export function selectLod(switches: readonly number[], distance: number, current: number, hysteresis = 0.15): number {
  const n = switches.length;
  if (n <= 1) {
    return 0;
  }
  let k = Math.min(Math.max(0, current), n - 1);
  // coarser while beyond the next level's upper edge
  while (k + 1 < n && distance >= (switches[k + 1] ?? Infinity) * (1 + hysteresis / 2)) {
    k++;
  }
  // finer while inside the current level's lower edge
  while (k > 0 && distance < (switches[k] ?? 0) * (1 - hysteresis / 2)) {
    k--;
  }
  return k;
}

/** Pixels per metre at 1 m for a vertical FOV and a render height (1080 p at 60° ≈ 935). */
export function pixelsPerMetreAtOneMetre(verticalFovRad: number, renderHeightPx: number): number {
  return renderHeightPx / 2 / Math.tan(verticalFovRad / 2);
}

/**
 * Equivalent LOD distance of an orthographic view: the perspective distance at which a metre covers the same pixels
 * (`factor / pixelsPerMetre`), so the same switch distances serve both cameras.
 */
export function orthographicLodDistance(factor: number, pixelsPerMetre: number): number {
  return factor / Math.max(1e-6, pixelsPerMetre);
}
