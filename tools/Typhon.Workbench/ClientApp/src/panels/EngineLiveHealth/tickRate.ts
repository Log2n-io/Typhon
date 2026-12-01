/** The slice of a tick summary the held-span exclusion needs. Numbers may arrive as numeric strings from the generated DTOs. */
export interface HeldSpanSource {
  startUs: number | string;
  heldBeforeUs?: number | string;
}

/**
 * Microseconds the engine was held (tick control, #1695) inside `[windowStartUs, windowEndUs]`.
 *
 * Each tick summary carries the hold that PRECEDED it, `heldBeforeUs`: the span `[startUs − heldBeforeUs, startUs]`. Only the part of that span inside
 * the window counts — a hold that began before the window and ended inside it is clipped, so a 60 s window never subtracts more than 60 s.
 */
export function heldUsInWindow(
  summaries: readonly HeldSpanSource[],
  windowStartUs: number,
  windowEndUs: number,
): number {
  let held = 0;
  for (const s of summaries) {
    const heldUs = Number(s.heldBeforeUs ?? 0);
    if (!(heldUs > 0)) continue;
    const end = Number(s.startUs);
    const start = end - heldUs;
    const overlap = Math.min(end, windowEndUs) - Math.max(start, windowStartUs);
    if (overlap > 0) held += overlap;
  }
  return held;
}

/**
 * Tick rate over a window, the time the engine was held excluded (design Runtime/17 §7.5, AC 3.7): `n / (span − Σ held)`.
 *
 * Without the exclusion a 30 s pause in a 60 s window halves the reported rate, which reads as an engine that slowed down when it was deliberately not
 * ticking. Returns 0 when nothing of the window was spent running.
 */
export function tickRateHz(tickCount: number, windowStartUs: number, windowEndUs: number, heldUs: number): number {
  const runningUs = Math.max(0, windowEndUs - windowStartUs) - Math.max(0, heldUs);
  return runningUs > 0 ? (tickCount * 1_000_000) / runningUs : 0;
}
